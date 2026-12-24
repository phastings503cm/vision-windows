using System.IO;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Messages sent into a turn that the agent never read
//
// What the person sends while the agent works waits in the chat's steering inbox until the agent's next step. A run can end
// before that step (it finished, was stopped, failed), and the app can quit meanwhile. Nothing is lost either way, as on the Mac:
//  * a run that ended by itself sends what was left as the next turn; one that was stopped (or failed) puts it back in the box
//  * in a worktree chat with Auto-merge on, what the run finished is merged before that next turn, which may end badly; until then
//    the messages stay in the inbox (and on disk)
//  * until the agent reads it, a copy is kept on disk (drafts\<chat id>.steer.txt beside the conversations), and the next
//    launch puts it back in the chat's box
//  * words that went back to a box stay in that file too until the composer has them, so a chat nobody opened before the next
//    quit still gets them back
// The words reach the composer through TakeReturnedDraft / ReturnedDraftChanged.

/// <summary>Words (and the files and pictures that went with them) handed back to a chat's composer.</summary>
public sealed record ReturnedDraft(string Text, IReadOnlyList<MessageAttachment> Attachments);

public sealed partial class AgentHost
{
    public const string NotSentNotice = "Not sent — the agent stopped before reading it. It is back in the box.";

    /// <summary>Chat id → what went back to its box and the composer hasn't taken yet.</summary>
    private readonly Dictionary<string, ReturnedDraft> _returnedDrafts = new(StringComparer.Ordinal);

    /// <summary>Raised (with the chat's id) when something goes back to a chat's box.</summary>
    public event Action<string>? ReturnedDraftChanged;

    /// <summary>What went back to the chat's box, taken (the composer puts it in front of whatever it holds); null when nothing did.</summary>
    public ReturnedDraft? TakeReturnedDraft(string chatId)
    {
        if (!_returnedDrafts.Remove(chatId, out var draft)) return null;
        // The composer has it now: the copy on disk keeps only what still waits in a turn.
        KeepWaitingSteers(chatId);
        return draft;
    }

    /// <summary>Put words (and attachments) back in the chat's box, in front of anything already waiting to go back.</summary>
    private void ReturnToBox(SessionVM vm, string text, IReadOnlyList<MessageAttachment>? attachments = null)
    {
        attachments ??= [];
        if (text.Trim().Length == 0 && attachments.Count == 0) return;
        if (_returnedDrafts.TryGetValue(vm.Id, out var earlier))
        {
            text = earlier.Text.Length == 0 ? text : text.Length == 0 ? earlier.Text : text + "\n\n" + earlier.Text;
            attachments = [.. attachments, .. earlier.Attachments];
        }
        _returnedDrafts[vm.Id] = new ReturnedDraft(text, attachments);
        // Kept on disk until the composer takes it: the chat may not be opened before the app quits.
        KeepWaitingSteers(vm.Id);
        ReturnedDraftChanged?.Invoke(vm.Id);
    }

    /// <summary>The run is over and messages sent into it never reached the model (they came after its last step, or it was
    /// stopped). After a run that ended by itself they go as the next turn; after Stop, Force Stop or an error they go back to the
    /// box, with a line saying so.</summary>
    private void SettleLeftoverSteering(SessionVM vm, bool sendNow)
    {
        if (TakeLeftover(vm) is not var (text, attachments)) return;
        // Once the run has let go of the chat (its own clean-up is still on the way out).
        if (sendNow) _dispatcher.BeginInvoke(DispatcherPriority.Background, () => SendLeftover(vm, text, attachments));
        else ReturnLeftover(vm, text, attachments);
    }

    /// <summary>The messages the chat's last run never read, taken out of its inbox and its transcript, as one prompt (null when it
    /// read them all).</summary>
    private (string Text, IReadOnlyList<MessageAttachment> Attachments)? TakeLeftover(SessionVM vm)
    {
        IReadOnlyList<SteerMessage> leftovers;
        lock (_steering) leftovers = _steering.TryGetValue(vm.Id, out var inbox) ? inbox.TakeRemaining() : [];
        if (leftovers.Count == 0) return null;
        // Nothing waits in the turn any more (what goes back to the box is kept again by ReturnToBox).
        KeepWaitingSteers(vm.Id);
        // Their bubbles go: the words come back as the next prompt, or in the box.
        var ids = leftovers.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var bubble in vm.Entries.Where(e => ids.Contains(e.Id)).ToList()) vm.Entries.Remove(bubble);
        // (The user's own words: a note a status reply added for the agent doesn't come back with them.)
        var text = string.Join("\n\n", leftovers.Select(m => StatusReply.WithoutRelayNote(m.Text)).Where(t => t.Length > 0));
        return (text, leftovers.SelectMany(m => m.Attachments).ToList());
    }

    /// <summary>Send what the last run never read as the chat's next turn — or, when the chat is busy again (or its model server
    /// is switching models), put it back in the box.</summary>
    private void SendLeftover(SessionVM vm, string text, IReadOnlyList<MessageAttachment> attachments)
    {
        if (!Sessions.Contains(vm)) return;
        if (!vm.Running && !_runs.ContainsKey(vm.Id) && !ChatServerSwitching(vm))
        {
            _refusedWhileSwitching.Remove(vm.Id);
            Dispatch(vm, text, attachments);
            if (!_refusedWhileSwitching.Remove(vm.Id)) return;
        }
        ReturnLeftover(vm, text, attachments);
    }

    private void ReturnLeftover(SessionVM vm, string text, IReadOnlyList<MessageAttachment> attachments)
    {
        ReturnToBox(vm, text, attachments);
        vm.Note(NotSentNotice);
        Log.RecordItem(vm.Id, "notice", NotSentNotice);
    }

    /// <summary>A run that ended by itself sends what was left next; one that was stopped (or failed) puts it back.</summary>
    private void SettleLeftoverSteering(SessionVM vm, PromptOutcome outcome)
    {
        var sendNow = outcome is not (PromptOutcome.Stopped or PromptOutcome.Failed);
        // The run's finished work is merged first: the next turn would take that merge over, and leave the work unmerged if it ends
        // badly. (A merge that waits for background agents doesn't hold the user's words back as well.)
        if (sendNow && HasWaitingSteers(vm.Id) && MergePending(vm) && !BackgroundAgentsWorking(vm))
        {
            _leftoverAfterMerge.Add(vm.Id);
            // (Once the run has let go of the chat, as above.)
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = SendLeftoverAfterMergeAsync(vm));
        }
        else SettleLeftoverSteering(vm, sendNow);
    }

    /// <summary>Chats whose last run left messages it never read, which go as the next turn once its work is merged. The chat is
    /// about to carry on: its task list waits, and its worktree isn't finished or removed meanwhile.</summary>
    private readonly HashSet<string> _leftoverAfterMerge = new(StringComparer.Ordinal);

    /// <summary>Do the merge the chat's last run left, then send what that run never read. Whatever keeps the merge from being done
    /// (Auto-merge switched off, a prompt the user sent meanwhile) doesn't hold the messages back.</summary>
    private async Task SendLeftoverAfterMergeAsync(SessionVM vm)
    {
        try
        {
            while (_merging.Contains(vm.Id) || ReadyToAutoMerge(vm))
            {
                await MergeDueWorkAsync(vm.Id);
                // (The merge of the run before may still be under way: it does this one after it.)
                if (_merging.Contains(vm.Id)) await Task.Delay(QueueBusyPoll);
            }
        }
        finally
        {
            _leftoverAfterMerge.Remove(vm.Id);
            // Quitting: the copy on disk goes back in the box at the next launch.
            if (!_shuttingDown && Sessions.Contains(vm) && TakeLeftover(vm) is var (text, attachments))
            {
                // (Stop All came meanwhile: nothing more starts by itself.)
                if (_stoppedChats.Contains(vm.Id)) ReturnLeftover(vm, text, attachments);
                else SendLeftover(vm, text, attachments);
            }
        }
    }

    // MARK: Kept on disk until read

    private const string SteerSuffix = ".steer.txt";

    /// <summary>Where the messages sent into a chat's running turn and not read yet are kept.</summary>
    private string SteersFile(string chatId) => Path.Combine(DataFolder, DraftStore.FolderName, chatId + SteerSuffix);

    /// <summary>The disk writes, one after another (a delete asked for after a write lands after it), off the UI thread — on the
    /// drafts folder's one writer, in order with the composer's unsent drafts (AgentHost.Composer.cs). One that fails is best
    /// effort: the messages are still in memory, and read at the agent's next step.</summary>
    private void QueueSteerWrite(Action write) => ComposerDrafts.Enqueue(write);

    /// <summary>Wait (a bounded while) for the steering copies and the unsent drafts on their way to disk: at quit, and in tests.</summary>
    internal void WaitForSteerWrites(TimeSpan? timeout = null) => ComposerDrafts.Flush(timeout ?? TimeSpan.FromSeconds(2));

    /// <summary>Keep what the chat's box is owed on disk: what was sent into its running turn and not read yet (until the agent
    /// reads it, it is nowhere but in memory, and a turn can sit in one tool call for many minutes), after anything that went back
    /// to the box and the composer hasn't taken. Called whenever either changes; nothing owed forgets the file.</summary>
    private void KeepWaitingSteers(string chatId)
    {
        if (Session(chatId) is null) return;
        IReadOnlyList<SteerMessage> waiting;
        lock (_steering) waiting = _steering.TryGetValue(chatId, out var inbox) ? inbox.WaitingMessages : [];
        var parts = new List<(string Text, IReadOnlyList<MessageAttachment> Attachments)>();
        if (_returnedDrafts.TryGetValue(chatId, out var back)) parts.Add((back.Text, back.Attachments));
        parts.AddRange(waiting.Select(m => (m.Text, m.Attachments)));
        if (parts.All(p => p.Text.Length == 0 && p.Attachments.Count == 0))
        {
            ForgetWaitingSteers(chatId);
            return;
        }
        var path = SteersFile(chatId);
        var store = AttachmentStoreFor(chatId);
        QueueSteerWrite(() =>
        {
            // (On the writer: keeping the pictures and files writes them.)
            var text = string.Join("\n\n", parts.Select(p => SteerText(p.Text, p.Attachments, store)).Where(t => t.Length > 0));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text, TextUtil.Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        });
    }

    /// <summary>Words as the box gets them back after a quit: the words, then each picture and file that went with them kept with
    /// the chat and written as a line with its kept path ("Attached image: C:\…", "@C:\…", as a recalled prompt writes them, so the
    /// box shows them as cards and sends the pictures again); one that can't be kept (a paste) is named.</summary>
    private static string SteerText(string text, IReadOnlyList<MessageAttachment> attachments, AttachmentStore store)
    {
        var kept = attachments.Select(a => KeepForBubble(store, a)).ToList();
        // (A status question's relay note isn't part of what the user wrote.)
        var lines = PromptPaths.RecallText(StatusReply.WithoutRelayNote(text), kept.Select(b => new PromptPaths.KeptAttachment(b, KeptPathOf(store, b))));
        var unkept = kept.Where(b => b.Preview is null && b.Kept is null).Select(b => $"[attached: {b.Name}]");
        return string.Join("\n", new[] { lines }.Concat(unkept).Where(t => t.Length > 0));
    }

    /// <summary>Nothing is waiting in this chat's turn any more (read, sent, back in the box, the chat deleted).</summary>
    private void ForgetWaitingSteers(string chatId)
    {
        var path = SteersFile(chatId);
        QueueSteerWrite(() => File.Delete(path));
    }

    /// <summary>At launch: messages sent into a turn that the agent hadn't read when the app quit (and words that had gone back to a
    /// box the composer never took) go back into their chats' boxes. A file stays until the composer takes its words; one for a
    /// chat that is gone, or with nothing in it, goes. Returns the chats that got one back.</summary>
    private IReadOnlySet<string> RestoreWaitingSteers()
    {
        var restored = new HashSet<string>(StringComparer.Ordinal);
        var folder = Path.Combine(DataFolder, "drafts");
        string[] files;
        try
        {
            if (!Directory.Exists(folder)) return restored;
            files = Directory.GetFiles(folder, "*" + SteerSuffix);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return restored;
        }
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var id = name[..^SteerSuffix.Length];
            try
            {
                if (Session(id) is { } vm && File.ReadAllText(file).Trim() is { Length: > 0 } text)
                {
                    ReturnToBox(vm, text);
                    restored.Add(id);
                }
                else File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left for the next launch.
            }
        }
        return restored;
    }
}
