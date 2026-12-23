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
    /// <summary>A run that is taking the picture the user asked for: what it has captured so far (AgentHost.WorkPictures.cs).</summary>
    private sealed class ShotRun(int generation, bool lent) : CapturingRun(generation)
    {
        /// <summary>Screen access was lent to the chat for this run.</summary>
        public bool Lent { get; } = lent;
        public DateTimeOffset Start { get; } = DateTimeOffset.UtcNow;
    }

    /// <summary>A goal the model called finished, or a turn that ended (<paramref name="IsGoal"/> false), for when what it left to look
    /// at comes later.</summary>
    private sealed record FinishedGoal(string Goal, DateTimeOffset Start, int Generation, bool IsGoal = true);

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
        return new GoalScreenshot.Means(screen: Config.ComputerToolsEnabled, browser: BrowserOn, device: false);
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
    /// carrying on by itself, with what its background agents found, is no reason to drop it.) <paramref name="isGoal"/> false: a turn
    /// finished (Vision for macOS 0.26). That happens all the time, so it takes a change that can be seen (VisualWork.ChangeOf), and
    /// nothing it only looked at or talked about.</summary>
    internal void OfferGoalScreenshot(SessionVM vm, string goal, DateTimeOffset since, int generation, bool isGoal = true)
    {
        var finished = new FinishedGoal(goal, since, generation, isGoal);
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
        var means = CaptureMeans(vm);
        if (Config.WorkPictures == WorkPictures.Off || !means.Any) return;
        var (goal, start, generation) = (finished.Goal, finished.Start, finished.Generation);
        // The chat has shown the work since: only what was changed after that is left to see.
        var shown = LastShotsAt(vm, start);
        var trace = WorkTraceOf(vm, goal, shown ?? start);
        if (shown is null) trace = trace with { Start = start };
        if (searchSince is { } date && (finished.IsGoal || VisualWork.MayLeaveFiles(trace.Tools)))
        {
            trace.SearchingSince = shown is { } seen && seen > date ? seen : date;
            foreach (var other in Sessions.Where(s => !ReferenceEquals(s, vm)))
            {
                var folder = other.WorkingFolder;
                for (var i = other.EditRecords.Count - 1; i >= 0 && other.EditRecords[i].At >= trace.SearchingSince; i--)
                    trace.Others.Add(Resolve(other.EditRecords[i].Edit.Path, folder));
            }
        }
        var mustHaveChanged = shown is not null || !finished.IsGoal;
        _ = OfferWhenThereIsSomethingAsync();

        async Task OfferWhenThereIsSomethingAsync()
        {
            ScreenshotOffer? offer;
            try
            {
                offer = await Task.Run(() => OfferOfAsync(trace, mustHaveChanged));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return; // only an offer: nothing is lost without it
            }
            // Back on the UI thread. Dropped if the user has asked the chat for something else meanwhile.
            if (offer is null || !IsLive(vm.Id) || !IsLastAskedRun(vm, generation) || !_plainGoals.Remove(vm.Id)) return;
            vm.ScreenshotOffer = offer with { Moves = offer.Moves && means.Records };
        }
    }

    /// <summary>The offer for a stretch of work, or null when it left nothing to look at. A goal is finished work, and is offered too when
    /// it only looked at something or was about something visible; anything else must have changed it. Reads the disk.</summary>
    internal static async Task<ScreenshotOffer?> OfferOfAsync(WorkTrace work, bool mustHaveChanged)
    {
        if (mustHaveChanged)
        {
            if (await WorkDoneOfAsync(work) is not { } done) return null;
            return new ScreenshotOffer(work.Request, done.Change.Reason, done.Change.Moves);
        }
        var files = await ResultsOfAsync(work);
        if (VisualWork.ReasonFor(work.Request, files, work.Tools, work.Roots, StartOfFile) is not { } reason) return null;
        var moves = VisualWork.MovementMatters(work.Request, files, work.Roots, StartOfFile);
        return new ScreenshotOffer(work.Request, reason, moves);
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

    /// <summary>Take Screenshot (or Record Video): a turn in which the agent shows and captures the work, then the card in the chat. The
    /// work it started; null when it didn't start.</summary>
    public Task? TakeGoalScreenshot(SessionVM vm)
    {
        if (vm.ScreenshotOffer is not { } offer || vm.Running || _runs.ContainsKey(vm.Id)) return null;
        // (What the chat's background agents report goes to the run at work. This one is to change nothing, so the chat would never go on
        // with it.)
        if (vm.RunningBackgroundJobs.Count > 0)
        {
            vm.Note($"Background agents are still working in this chat. **{offer.Button}** is there again once they are done.");
            return null;
        }
        if (ChatServerSwitching(vm))
        {
            vm.Note($"The main model's server is switching models right now. Click **{offer.Button}** once the chat says the model is ready.");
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
        var profile = ChatRoute(vm);
        var sees = profile is null || VisionOn(profile);
        var request = GoalScreenshot.Request(offer.Goal, means, offer.Moves, MayAct(vm), sees);
        vm.ScreenshotOffer = null; // taken up (it comes back if nothing is captured)
        UserSpoke(vm.Id);
        return StartRun(vm, async ct =>
        {
            await RunTurnAsync(vm, GoalScreenshot.Bubble(offer.Moves), [], goal: null, modelText: request, ct, recall: false);
            await FinishShotRunAsync(run, offer, vm, stopped: ct.IsCancellationRequested);
        });
    }

    /// <summary>Keep what the capturing run's tools captured, as it is (Apply hands every tool's pictures here, with the address of the
    /// page each shows when the browser said).</summary>
    private void CollectShots(SessionVM vm, string toolId, IEnumerable<byte[]?> images, IReadOnlyList<string?>? pages = null)
    {
        if (Capturing(vm) is not { } run) return;
        if (vm.Entries.LastOrDefault(e => e.Id == toolId) is not ToolEntryVM tool) return;
        var all = images.ToList();
        var pictures = all.Select((data, i) => (Data: data, Page: pages is not null && i < pages.Count ? pages[i] : null))
            .Where(p => p.Data is { Length: > 0 }).Select(p => (Data: p.Data!, p.Page)).ToList();
        // A page is told from another by its address: the one the browser gave with the picture, else the one it was last sent to.
        var target = (tool.Name.StartsWith("browser_", StringComparison.Ordinal) ? PageOpened(vm) : null) ?? tool.Preview;
        if (tool.Name == "browser_batch")
        {
            // Several steps in one call: each picture is a view of its own.
            for (var i = 0; i < pictures.Count; i++)
                run.Captures.Add(new GoalScreenshot.Capture(tool.Name, $"{pictures[i].Page ?? target}#{i}", Picture(pictures[i].Data)));
        }
        else if (pictures.Count > 0)
        {
            // (Watching the screen gives several frames: the last is how it ended up.)
            run.Captures.Add(new GoalScreenshot.Capture(tool.Name, pictures[^1].Page ?? target, Picture(pictures[^1].Data)));
        }
        // Full-size pictures: what an earlier try showed isn't held on to.
        run.Captures = GoalScreenshot.Newest(run.Captures, 3 * GoalScreenshot.Limit).ToList();
    }

    /// <summary>The page the browser was last sent to in this chat: its address. Which page going back or forward leads to, or another
    /// tab, isn't known here: each time counts as another one. (Loading a page again stays on it.) Null: it was sent nowhere.</summary>
    private static string? PageOpened(SessionVM vm)
    {
        for (var i = vm.Entries.Count - 1; i >= 0; i--)
        {
            if (vm.Entries[i] is not ToolEntryVM tool) continue;
            var place = tool.Preview;
            switch (tool.Name)
            {
                case BrowserCatalog.Navigate or BrowserCatalog.Batch:
                    if (place is "back" or "forward") return $"{place}#{tool.Id}";
                    if (place != "reload" && (tool.Name == BrowserCatalog.Navigate || IsAddress(place))) return place;
                    break;
                case BrowserCatalog.Tabs:
                    if (place != "list") return IsAddress(place) ? place : $"tab#{tool.Id}";
                    break;
            }
        }
        return null;
    }

    private static bool IsAddress(string text) => text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || text.Any(c => c is ':' or '.' or '/');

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
        var taken = stopped ? [] : run.Captures.ToList();
        // What the user wrote meanwhile may have changed the work: a picture from before that doesn't show it any more.
        DateTimeOffset? wrote = null;
        for (var i = vm.Entries.Count - 1; i >= 0 && vm.Entries[i].At >= run.Start; i--)
        {
            if (vm.Entries[i] is MessageEntryVM { Steering: "read" } steered) wrote = steered.At;
        }
        if (wrote is { } since && taken.Count > 0)
        {
            var trace = WorkTraceOf(vm, offer.Goal, since);
            if (await Task.Run(() => WorkDoneOfAsync(trace)) is { } changed) taken.RemoveAll(c => c.At < changed.At);
        }
        var captures = GoalScreenshot.Kept(taken);
        var kept = await ReferencesAsync(captures, vm, asCaptured: true);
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
                var note = $"No {(offer.Moves ? "video" : "picture")} was taken. **{offer.Button}** tries again.";
                vm.Note(note);
                Log.RecordItem(vm.Id, "notice", note);
            }
            return;
        }
        AddShots(kept, captures, offer.Goal, vm);
    }

    /// <summary>Where a chat's kept pictures and clips are on this PC (no disk is touched: safe off the UI thread).</summary>
    internal Func<string, string?> ShotResolver(string chatId)
    {
        var store = AttachmentStoreFor(chatId);
        var files = WorkFiles;
        return path => path.StartsWith(WorkFiles.ClipsName + "/", StringComparison.Ordinal) ? files.ClipPath(chatId, path) : store.ImagePathUnchecked(path);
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
        ForgetWorkPictures(id);
    }
}
