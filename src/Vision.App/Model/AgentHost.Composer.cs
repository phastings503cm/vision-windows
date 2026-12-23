using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The composer's side of the host (Vision for macOS 0.22/0.23)
//
//  * Unsent drafts are kept on disk (drafts\<chat id>.txt beside the conversations), written in order off the UI thread by
//    the same writer that keeps the messages a running turn hasn't read (AgentHost.SteeringKept.cs), and drained at quit.
//  * A prompt's record keeps the badges its message carried, and a prompt recalled into the box (Ctrl+Up, Up in an empty
//    box, Edit and Resend) writes the pictures and files it carried back as lines with their kept paths.
//  * A message sent while the agent works shows what it carried, kept with the chat off the UI thread.
//  * A turn that ended in an error can be tried again — with the pictures the first try carried.

/// <summary>The prompt a failed turn can send again, and the message that carried it (for its pictures and files).</summary>
public sealed record RetryPrompt(string Text, MessageEntryVM? Message);

public sealed partial class AgentHost
{
    private DraftStore? _composerDrafts;
    private DateTimeOffset _draftFailureReported = DateTimeOffset.MinValue;

    /// <summary>Each chat's unsent prompt on disk (drafts\&lt;chat id&gt;.txt), read into memory off the UI thread when first asked for.</summary>
    public DraftStore ComposerDrafts
    {
        get
        {
            if (_composerDrafts is { } drafts) return drafts;
            drafts = new DraftStore(Path.Combine(DataFolder, DraftStore.FolderName));
            drafts.SaveFailed += reason => _dispatcher.BeginInvoke(() => ReportDraftSaveFailure(reason));
            drafts.Preload();
            return _composerDrafts = drafts;
        }
    }

    /// <summary>Raised first thing when the app closes, so the composer saves what it holds before the drafts are drained.</summary>
    public event Action? ShuttingDown;

    /// <summary>A draft that couldn't be written: said in the banner (at most every two minutes), as the Mac does.</summary>
    private void ReportDraftSaveFailure(string reason)
    {
        var now = DateTimeOffset.Now;
        if (now - _draftFailureReported < TimeSpan.FromMinutes(2)) return;
        _draftFailureReported = now;
        Banner = $"Vision couldn't save your unsent draft: {reason} Check that the disk has room and that {DataFolder} can be written to — " +
                 "until then, new work may not survive a restart.";
    }

    /// <summary>Chats deleted in this run: the composer, saving the box of the chat it is leaving, saves nothing for them.</summary>
    private readonly HashSet<string> _deletedDrafts = new(StringComparer.Ordinal);

    /// <summary>Whether a draft may be saved for <paramref name="chatId"/> (false once the chat has been deleted: the composer leaves
    /// it after the delete, and would otherwise write its box back).</summary>
    public bool KeepsDraftFor(string chatId) => !_deletedDrafts.Contains(chatId);

    /// <summary>A deleted chat's unsent draft goes with it — and, once the writer is through what was asked of it before, its
    /// attachments folder once more: a copy of what waited in its turn, queued before the chat went, keeps its pictures and files
    /// there as it lands.</summary>
    private void ForgetComposerDraft(string chatId)
    {
        _deletedDrafts.Add(chatId);
        // Its prompt box goes too; a new chat's shared one waits for the next (AgentHost.NewChats.cs).
        ForgetNewChatState(chatId);
        ComposerDrafts.Clear(chatId);
        var store = AttachmentStoreFor(chatId);
        ComposerDrafts.Enqueue(store.RemoveAll);
    }

    // MARK: What a prompt carried, written back as lines

    /// <summary>The prompt record keeps what its message carried, as the message's badges show it (where each is kept).</summary>
    private void KeepPromptAttachments(SessionVM vm, IReadOnlyList<AttachmentBadge> badges)
    {
        if (vm.CurrentPrompt is not { } record || badges.Count == 0) return;
        record.Attachments = badges.ToList();
        SavePrompts(vm);
    }

    /// <summary>Where each badge's copy is kept in chat <paramref name="chatId"/> (a picture's or a file's); null for one that
    /// isn't. Looks at no disk.</summary>
    public IEnumerable<PromptPaths.KeptAttachment> KeptAttachments(string chatId, IEnumerable<AttachmentBadge> badges)
    {
        var store = AttachmentStoreFor(chatId);
        return badges.Select(b => new PromptPaths.KeptAttachment(b, KeptPathOf(store, b))).ToList();
    }

    /// <summary>Where a badge's copy is kept in <paramref name="store"/>, whether or not it is still there.</summary>
    internal static string? KeptPathOf(AttachmentStore store, AttachmentBadge badge) =>
        badge.HasPreview ? store.ImagePathUnchecked(badge.Preview!)
        : badge.Kept is { } kept ? store.KeptPathUnchecked(kept)
        : null;

    /// <summary>A prompt as it comes back into chat <paramref name="chatId"/>'s box: its words, and a line for each picture and file
    /// it carried that is kept ("Attached image: C:\…", "@C:\…").</summary>
    public string RecallText(string chatId, string text, IEnumerable<AttachmentBadge> badges) =>
        PromptPaths.RecallText(text, KeptAttachments(chatId, badges));

    /// <summary>A record as the history keys bring it back: its words with what it carried.</summary>
    private string RecallTextOf(PromptRecord record, SessionVM? sameChat) => PromptPaths.RecallText(record.Text, WhatItCarried(record, sameChat));

    /// <summary>What "Add to composer" (the Prompts timeline) drops in: the prompt quoted, with how it ended, and a line for each
    /// picture and file it carried that is kept — so they show as cards, and go along as a recalled prompt's do.</summary>
    public string QuoteForComposer(PromptRecord record) => PromptTimeline.Quote(record, kept: WhatItCarried(record, Session(record.ChatId)));

    /// <summary>What a record's prompt carried, with where each is kept: the record's own badges, or (an older record of this chat)
    /// those of the message that sent it.</summary>
    private IEnumerable<PromptPaths.KeptAttachment> WhatItCarried(PromptRecord record, SessionVM? sameChat)
    {
        IEnumerable<AttachmentBadge> badges = record.Attachments;
        if (record.Attachments.Count == 0 && sameChat is not null)
            badges = sameChat.Entries.OfType<MessageEntryVM>().LastOrDefault(m => m is { IsUser: true, Steering: null } && m.Text == record.Text)?.Attachments ?? [];
        var chat = record.ChatId.Length > 0 ? record.ChatId : sameChat?.Id;
        return chat is null ? [] : KeptAttachments(chat, badges);
    }

    // MARK: Messages sent while the agent works

    /// <summary>A message sent into a running turn shows what it carried: each picture and file is kept with the chat off the UI
    /// thread, then its badge goes under the bubble (added, never replacing: a late copy still lands) — and on its log row once
    /// the agent has read it.</summary>
    private void ShowSteeringAttachments(SessionVM vm, string messageId, string text, IReadOnlyList<MessageAttachment>? attachments)
    {
        if (attachments is not { Count: > 0 }) return;
        var store = AttachmentStoreFor(vm.Id);
        var items = attachments.ToList();
        var chatId = vm.Id;
        _ = Task.Run(() => items.Select(a => KeepForBubble(store, a)).ToList()).ContinueWith(kept =>
        {
            if (!kept.IsCompletedSuccessfully) return;
            _dispatcher.BeginInvoke(() =>
            {
                if (Session(chatId) is not { } chat) return;
                chat.AddAttachments(messageId, kept.Result);
                // Read (and logged) before its copies were kept: its log row gets them now.
                if (chat.Entries.FirstOrDefault(e => e.Id == messageId) is MessageEntryVM { Steering: "read" } bubble)
                    Log.UpdateLast(chatId, "user", row => row.Steered && row.Text == text ? row with { Attachments = bubble.Attachments } : row);
            });
        }, TaskScheduler.Default);
    }

    /// <summary>The badges under a message sent into a running turn, for its log row; null when it has none (yet).</summary>
    private IReadOnlyList<AttachmentBadge>? SteeringBadges(string chatId, string messageId) =>
        Session(chatId)?.Entries.FirstOrDefault(e => e.Id == messageId) is MessageEntryVM { Attachments.Count: > 0 } bubble ? bubble.Attachments : null;

    /// <summary>An attachment kept with its chat, as its badge says: a picture's copy (for the thumbnail), a file's (to name it
    /// again). A paste is its text, nothing to keep. Writes files: off the UI thread.</summary>
    internal static AttachmentBadge KeepForBubble(AttachmentStore store, MessageAttachment attachment)
    {
        var badge = AttachmentBadge.Of(attachment);
        try
        {
            if (attachment.Kind == AttachmentKind.Image) return badge with { Preview = store.SaveImage(attachment) };
            if (attachment.Digest?.Format != DigestFormat.Pasted) return badge with { Kept = store.SaveFile(attachment) };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // It still went; the bubble just names it.
        }
        return badge;
    }

    // MARK: Try Again and Edit and Resend

    /// <summary>The prompt a failed turn can send again: when the chat isn't running, its last entry is an error and its last
    /// prompt — the one that failed — was typed (not a goal or a task) and isn't empty. Its message is the user's row, or — when
    /// the model never received it — the notice that row became ("Not delivered to the model: …"), which keeps what it carried.</summary>
    public RetryPrompt? RetryPromptOf(SessionVM vm)
    {
        if (vm.Running || vm.Entries.LastOrDefault() is not MessageEntryVM { Role: MessageRole.Error }) return null;
        if (PromptsOf(vm).LastOrDefault() is not { Source: PromptSource.Typed, Outcome: PromptOutcome.Failed } record || record.Text.Trim().Length == 0) return null;
        var message = vm.Entries.OfType<MessageEntryVM>().LastOrDefault(m => (m is { IsUser: true, Steering: null } && m.Text == record.Text)
                                                                             || (m is { Role: MessageRole.Notice } && m.Text == UndeliveredPrefix + record.Text));
        return new RetryPrompt(record.Text, message);
    }

    /// <summary>What a failed prompt carried, to go again: what its lines name (<see cref="NamedAttachments.In"/>), then the pictures
    /// its message carried that are kept with the chat (or, when none was kept, <paramref name="remembered"/> — what the composer
    /// sent, if it sent this).</summary>
    public async Task<ReferencedPictures.Loaded> RetryPicturesAsync(SessionVM vm, RetryPrompt retry, IReadOnlyList<MessageAttachment>? remembered = null)
    {
        var lines = NamedAttachments.In(retry.Text);
        var links = lines.ToList();
        var store = AttachmentStoreFor(vm.Id);
        var kept = (retry.Message?.Attachments ?? []).Where(b => b.HasPreview).ToList();
        foreach (var badge in kept)
        {
            if (KeptPathOf(store, badge) is { } path && !lines.Any(l => PromptPaths.Covers(l, badge, path))) links.Add(LinkedPath.Image(path));
        }
        var loaded = await ReferencedPictures.LoadAsync(links);
        // Only a line can have "gone as plain text": a kept copy that is gone just doesn't go again.
        loaded = loaded with { Skipped = loaded.Skipped.Where(s => lines.Contains(s.Link)).ToList() };
        if (kept.Count > 0 || remembered is null) return loaded;
        var pictures = remembered.Where(a => a.Kind == AttachmentKind.Image).ToList();
        return loaded with { Attachments = ReferencedPictures.Merge(loaded.Attachments, pictures) };
    }

    /// <summary>Try Again: send the failed prompt again with the pictures it carried (read off the UI thread). False when there is
    /// nothing to try again, or the chat got busy meanwhile.</summary>
    public async Task<bool> TryAgainAsync(string sessionId, IReadOnlyList<MessageAttachment>? remembered = null)
    {
        if (Session(sessionId) is not { } vm || RetryPromptOf(vm) is not { } retry) return false;
        var loaded = await RetryPicturesAsync(vm, retry, remembered);
        if (!Sessions.Contains(vm) || vm.Running || _runs.ContainsKey(vm.Id)) return false;
        Send(retry.Text, sessionId, loaded.Attachments);
        foreach (var note in NamedAttachments.SkippedNotes(loaded.Skipped)) vm.Note(note);
        return true;
    }
}
