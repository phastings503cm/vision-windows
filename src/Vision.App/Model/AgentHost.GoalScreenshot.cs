using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A picture of a finished goal
//
// A goal (or a task-list task) that finishes with something to look at (VisualWork) leaves an offer above the prompt box: Take
// Screenshot. Taking it is one more turn in the chat, in which the agent brings the result up and captures it (GoalScreenshot),
// because only the agent knows how: start the server, open the page, run the game. What it captured is then shown in the chat as
// one card, kept on disk at full size, and a click enlarges it. If a background agent makes the page only after the goal is
// done, or the chat carries on with what its agents found, the offer comes then.
//
// The click is the user's yes to looking at the screen, so that run doesn't ask for it again. The yes is lent: once the run
// ends, the chat asks as it did before. Anything else the run does (a command, the mouse) follows the chat's permissions as
// always, and git sync waits for the user's next message. The same as Vision for macOS (AppTransport+GoalScreenshot.swift, 0.25).

public sealed partial class AgentHost
{
    /// <summary>A run that is taking a picture of a finished goal: what it has captured so far.</summary>
    private sealed class ShotRun(int generation, bool lent)
    {
        /// <summary>The run's own token (<see cref="SessionVM.RunGeneration"/>): captures of any other run aren't its.</summary>
        public int Generation { get; } = generation;
        /// <summary>Screen access was lent to the chat for this run.</summary>
        public bool Lent { get; } = lent;
        public List<GoalScreenshot.Capture> Captures { get; set; } = [];
    }

    /// <summary>A goal the model called finished, for when what it left to look at comes later.</summary>
    private sealed record FinishedGoal(string Goal, DateTimeOffset Start, int Generation);

    /// <summary>The runs taking a picture of a finished goal, by chat.</summary>
    private readonly Dictionary<string, ShotRun> _shotRuns = new(StringComparer.Ordinal);
    /// <summary>Finished goals with nothing to look at so far, by chat (see <see cref="ReconsiderGoalScreenshot"/>).</summary>
    private readonly Dictionary<string, FinishedGoal> _plainGoals = new(StringComparer.Ordinal);
    /// <summary>Per chat: the token of the last run somebody asked for (see <see cref="IsLastAskedRun"/>).</summary>
    private readonly Dictionary<string, int> _askedRuns = new(StringComparer.Ordinal);

    /// <summary>The chat is taking a picture of a finished goal right now.</summary>
    public bool IsTakingScreenshot(string sessionId) => _shotRuns.ContainsKey(sessionId);

    /// <summary>Whether the chat may look at the screen now without asking: the user said so, or Take Screenshot lent it for the
    /// run that is taking the picture.</summary>
    internal bool MayObserve(string sessionId) => _grants.TryGetValue(sessionId, out var grants) && grants.Has(ComputerAccess.Observe);

    /// <summary>Which ways of taking a picture this chat's agent has. A chat on Claude Code runs its own tools, none of which
    /// capture this PC.</summary>
    public GoalScreenshot.Means CaptureMeans(SessionVM vm)
    {
        if (ClaudeCodeRoutes.IsClaudeCode(ChatRoute(vm))) return GoalScreenshot.Means.None;
        return new GoalScreenshot.Means(Screen: Config.ComputerToolsEnabled, Browser: BrowserOn, Device: false);
    }

    // MARK: Who asked for the last run

    /// <summary>Somebody asked for this run (a message, a task, Take Screenshot — not the chat carrying on by itself): an offer to
    /// picture an earlier goal's result has passed.</summary>
    private void NoteAskedRun(SessionVM vm, int generation)
    {
        if (!IsLive(vm.Id)) return;
        _askedRuns[vm.Id] = generation;
        vm.ScreenshotOffer = null;
    }

    /// <summary>The user wrote into the running turn: they are here, as when they send a prompt. An earlier goal's offer has passed
    /// (not that of the goal this was sent into, which is made when it is done).</summary>
    private void NoteSteered(SessionVM vm)
    {
        _autoContinuations[vm.Id] = 0;
        _askedRuns[vm.Id] = vm.RunGeneration;
        vm.ScreenshotOffer = null;
    }

    /// <summary>Whether the run that got <paramref name="generation"/> is the last one somebody asked for: since then the chat has at
    /// most carried on by itself.</summary>
    internal bool IsLastAskedRun(SessionVM vm, int generation) => _askedRuns.TryGetValue(vm.Id, out var asked) && asked == generation;

    // MARK: The offer

    /// <summary>A goal finished: offer a picture of the result when there is something to look at. What it changed is read from
    /// disk off the UI thread, and the offer is dropped if the user has asked the chat for something else by then. (The chat
    /// carrying on by itself, with what its background agents found, is no reason to drop it.)</summary>
    internal void OfferGoalScreenshot(SessionVM vm, string goal, DateTimeOffset since, int generation)
    {
        var finished = new FinishedGoal(goal, since, generation);
        _plainGoals[vm.Id] = finished;
        OfferPicture(finished, vm, since);
    }

    /// <summary>Something was added to a goal's work after the model had called it finished, by one of its background agents or by
    /// the chat carrying on with what they found: there may be something to look at now. (Once an offer has been made, that was
    /// it: Not Now stays an answer.) The project folder is only searched for what was made since <paramref name="since"/>: other
    /// chats may have been working in it meanwhile.</summary>
    internal void ReconsiderGoalScreenshot(SessionVM vm, DateTimeOffset? since)
    {
        if (!_plainGoals.TryGetValue(vm.Id, out var last)) return;
        if (!IsLastAskedRun(vm, last.Generation))
        {
            _plainGoals.Remove(vm.Id);
            return;
        }
        OfferPicture(last, vm, since);
    }

    private void OfferPicture(FinishedGoal finished, SessionVM vm, DateTimeOffset? searchSince)
    {
        if (!Config.OffersGoalScreenshots || !CaptureMeans(vm).Any) return;
        var (goal, start, generation) = (finished.Goal, finished.Start, finished.Generation);
        var folder = vm.WorkingFolder;
        // The files it changed last, each once. (From the newest back, and only as far as the goal goes: a long chat isn't walked
        // whole.) What was done to a file last is what counts: one it made and then deleted is nothing to look at.
        var changed = new List<string>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = vm.EditRecords.Count - 1; i >= 0 && vm.EditRecords[i].At >= start; i--)
        {
            if (changed.Count == 300) break;
            var record = vm.EditRecords[i];
            var path = Resolve(record.Edit.Path, folder);
            if (!known.Add(path) || record.Edit.Operation == FileEditOperation.Deleted) continue;
            changed.Add(path);
        }
        changed.Reverse();
        var calls = new List<ToolEntryVM>();
        for (var i = vm.Entries.Count - 1; i >= 0 && vm.Entries[i].At >= start; i--)
        {
            if (vm.Entries[i] is ToolEntryVM tool) calls.Add(tool);
        }
        calls.Reverse();
        var tools = calls.Select(c => c.Name).ToList();
        var viewed = calls.Where(c => c.Name == "view_image" && c.IsOk == true).Select(c => Resolve(c.Preview, folder)).ToList();
        var roots = new List<string> { folder };
        roots.AddRange(vm.ExtraFolders);
        _ = OfferWhenThereIsSomethingAsync();

        async Task OfferWhenThereIsSomethingAsync()
        {
            VisualWork.Reason? reason;
            try
            {
                reason = await Task.Run(() =>
                {
                    var made = searchSince is { } date ? VisualWork.Made(date, folder) : [];
                    var files = GoalResults(changed, viewed, made, start);
                    return VisualWork.ReasonFor(goal, files, tools, roots, StartOfFile);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return; // only an offer: nothing is lost without it
            }
            // Back on the UI thread. Dropped if the user has asked the chat for something else meanwhile.
            if (reason is null || !IsLive(vm.Id) || !IsLastAskedRun(vm, generation) || !_plainGoals.Remove(vm.Id)) return;
            vm.ScreenshotOffer = new ScreenshotOffer(goal, reason);
        }
    }

    /// <summary>What a goal left on disk to look at: the files its tools edited, then the pictures it opened that are its own work
    /// (written since <paramref name="start"/>, not a mock-up it was given), then the files its commands made. Each once, and only
    /// what still exists. The offer names the first one, so what the agent wrote itself comes before what a script put out.</summary>
    internal static IReadOnlyList<string> GoalResults(IReadOnlyList<string> edited, IReadOnlyList<string> viewed, IReadOnlyList<string> made,
                                                      DateTimeOffset start)
    {
        var drawn = viewed.Where(path =>
        {
            try
            {
                return File.Exists(path) && new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) >= start;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        });
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return edited.Concat(drawn).Concat(made).Where(path => known.Add(path) && File.Exists(path)).ToList();
    }

    /// <summary>The first 64 KB of a file as text: enough for its imports.</summary>
    internal static string? StartOfFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[65_536];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>A path as a call gave it, in full: relative ones mean the chat's working folder.</summary>
    private static string Resolve(string path, string folder)
    {
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(folder, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>Not Now.</summary>
    public void DismissScreenshotOffer(SessionVM vm) => vm.ScreenshotOffer = null;

    // MARK: Taking it

    /// <summary>Take Screenshot: a turn in which the agent shows and captures the finished work, then the pictures in the chat. The
    /// work it started; null when it didn't start.</summary>
    public Task? TakeGoalScreenshot(SessionVM vm)
    {
        if (vm.ScreenshotOffer is not { } offer || vm.Running || _runs.ContainsKey(vm.Id)) return null;
        if (ChatServerSwitching(vm))
        {
            vm.Note("The main model's server is switching models right now. Take the screenshot once the chat says the model is ready.");
            return null;
        }
        var means = CaptureMeans(vm);
        if (!means.Any)
        {
            vm.ScreenshotOffer = null;
            vm.Note("The agent has no way to take a picture in this chat any more.");
            return null;
        }
        if (!_grants.TryGetValue(vm.Id, out var grants)) _grants[vm.Id] = grants = new ComputerGrants();
        var lent = !grants.Has(ComputerAccess.Observe);
        if (lent) grants.Grant(ComputerAccess.Observe);
        var run = new ShotRun(vm.RunGeneration + 1, lent);
        _shotRuns[vm.Id] = run;
        var request = GoalScreenshot.Request(offer.Goal, means);
        vm.ScreenshotOffer = null; // taken up (it comes back if nothing is captured)
        UserSpoke(vm.Id);
        return StartRun(vm, async ct =>
        {
            await RunTurnAsync(vm, GoalScreenshot.Prompt, [], goal: null, modelText: request, ct, recall: false);
            await FinishShotRunAsync(run, offer, vm, stopped: ct.IsCancellationRequested);
        });
    }

    /// <summary>Keep what the capturing run's tools captured, at full size (Apply hands every tool's pictures here).</summary>
    private void CollectShots(SessionVM vm, string toolId, IEnumerable<byte[]?> images)
    {
        if (!_shotRuns.TryGetValue(vm.Id, out var run) || run.Generation != vm.RunGeneration) return;
        if (vm.Entries.LastOrDefault(e => e.Id == toolId) is not ToolEntryVM tool) return;
        var pictures = images.OfType<byte[]>().Where(data => data.Length > 0).ToList();
        var target = tool.Preview;
        if (tool.Name.StartsWith("browser_", StringComparison.Ordinal))
        {
            // A page is told from another by its address: the last one the browser was sent to. (Loading a page again stays on it;
            // which page going back or forward leads to isn't known here, so each time counts as another one.)
            if (vm.Entries.LastOrDefault(e => e is ToolEntryVM { Name: BrowserCatalog.Navigate } t && t.Preview != "reload") is ToolEntryVM opened)
                target = opened.Preview is "back" or "forward" ? $"{opened.Preview}#{opened.Id}" : opened.Preview;
        }
        if (tool.Name == "browser_batch")
        {
            // Several steps in one call: each picture is a view of its own.
            for (var i = 0; i < pictures.Count; i++)
                run.Captures.Add(new GoalScreenshot.Capture(tool.Name, $"{target}#{i}", Picture(pictures[i])));
        }
        else if (pictures.Count > 0)
        {
            // (Watching the screen gives several frames: the last is how it ended up.)
            run.Captures.Add(new GoalScreenshot.Capture(tool.Name, target, Picture(pictures[^1])));
        }
        // Full-size pictures: what an earlier try showed isn't held on to.
        run.Captures = GoalScreenshot.Newest(run.Captures, 3 * GoalScreenshot.Limit).ToList();
    }

    /// <summary>A capture as an attachment, named for what it is ("finished-work.png").</summary>
    private static MessageAttachment Picture(byte[] data)
    {
        var extension = data switch
        {
            [0xFF, 0xD8, ..] => "jpg",
            [0x47, 0x49, 0x46, ..] => "gif",
            [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "webp",
            [0x42, 0x4D, ..] => "bmp",
            _ => "png",
        };
        return new MessageAttachment(AttachmentKind.Image, "finished-work." + extension, data);
    }

    /// <summary>The chat has begun another run while a capturing one was still on its books (Force Stop let it go): take back what
    /// was lent for it.</summary>
    private void DropStaleShotRun(SessionVM vm)
    {
        if (_shotRuns.TryGetValue(vm.Id, out var run) && run.Generation != vm.RunGeneration) EndShotRun(run, vm.Id);
    }

    private void EndShotRun(ShotRun run, string chatId)
    {
        if (!_shotRuns.TryGetValue(chatId, out var current) || !ReferenceEquals(current, run)) return;
        _shotRuns.Remove(chatId);
        if (run.Lent && _grants.TryGetValue(chatId, out var grants)) grants.Revoke(ComputerAccess.Observe);
    }

    /// <summary>The capturing run ended: show what it captured, or offer again when it captured nothing.</summary>
    private async Task FinishShotRunAsync(ShotRun run, ScreenshotOffer offer, SessionVM vm, bool stopped)
    {
        EndShotRun(run, vm.Id);
        if (!IsLive(vm.Id)) return;
        // Stopped by the user: what it had so far may be a blank window, and they didn't want to wait for the rest.
        var pictures = stopped ? [] : GoalScreenshot.Keep(run.Captures);
        var store = AttachmentStoreFor(vm.Id);
        var kept = pictures.Count == 0 ? [] : await Task.Run(() => pictures.Select(picture =>
        {
            try
            {
                return new ShotPicture(picture.Name, store.SaveImage(picture));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }).OfType<ShotPicture>().ToList());
        if (!IsLive(vm.Id)) return;
        if (kept.Count == 0)
        {
            // Not over whatever the user has asked for since (after a Force Stop this can come much later). The chat may be carrying
            // on by itself: the offer shows once it is done.
            if (!IsLastAskedRun(vm, run.Generation)) return;
            vm.ScreenshotOffer = offer;
            // (After an error or a Stop the chat already says what happened.)
            if (!stopped && !vm.Running && vm.Entries.LastOrDefault() is MessageEntryVM { Role: MessageRole.Assistant })
            {
                const string note = "No picture was taken. **Take Screenshot** tries again.";
                vm.Note(note);
                Log.RecordItem(vm.Id, "notice", note);
            }
            return;
        }
        var shots = new WorkShots(offer.Goal, kept);
        if (vm.Loaded) vm.AppendShots(shots, ShotResolver(vm.Id));
        Log.RecordItem(vm.Id, "shots", shots.Goal, output: shots.Stored);
    }

    /// <summary>Where a chat's kept pictures are on this PC (no disk is touched: safe off the UI thread).</summary>
    internal Func<string, string?> ShotResolver(string chatId)
    {
        var store = AttachmentStoreFor(chatId);
        return store.ImagePathUnchecked;
    }

    // MARK: Around the chat

    /// <summary>Files a background agent changed, known once it ended: the chat's own changes, and maybe something for a finished
    /// goal to show.</summary>
    private void BackgroundAgentChangedFiles(SessionVM vm, IReadOnlyList<FileChange> files)
    {
        vm.RecordFileChanges(files);
        vm.AddFileEdits(files);
        if (vm.Running) PhasesFilesChanged(vm, files);
        OnFilesChanged?.Invoke(files);
        ReconsiderGoalScreenshot(vm, null);
    }

    /// <summary>When a goal's work began, for what counts as its result: its kickoff in the chat (also for a goal brought back
    /// with /goal-resume, whose earlier rounds count too), else <paramref name="fallback"/>.</summary>
    private static DateTimeOffset GoalBegan(SessionVM vm, string goal, bool auto, DateTimeOffset fallback)
    {
        var kickoff = auto ? TaskKickoffDisplay(goal, false) : GoalRecall.KickoffPrefix + goal;
        for (var i = vm.Entries.Count - 1; i >= 0; i--)
        {
            if (vm.Entries[i] is MessageEntryVM { Role: MessageRole.User } message && message.Text == kickoff)
                return message.At < fallback ? message.At : fallback;
        }
        return fallback;
    }

    /// <summary>A deleted chat leaves none of this behind.</summary>
    private void ForgetGoalScreenshotState(string id)
    {
        _shotRuns.Remove(id);
        _plainGoals.Remove(id);
        _askedRuns.Remove(id);
    }
}
