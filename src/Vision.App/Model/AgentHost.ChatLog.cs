using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Chat timelines in memory: loaded on demand (a long one off the UI thread), and let go of when nothing needs them
//
// A chat's timeline is read when it is opened. One whose file (with the output kept beside it) is 192 KB or more is read,
// decoded and replayed on the thread pool, and arrives in one change; a smaller one loads in the same frame as the click.
// Chats opened long ago let their displayed timeline go (the 8 most recently opened keep theirs) — the model's transcript
// stays, so the agent still has exactly what it read when the user clicks back. A finished automation run, a task list that
// ran dry, and memory running low let an idle chat's transcript and engine go too. (Vision for macOS 0.22/0.23.)

public sealed partial class AgentHost
{
    /// <summary>A chat file at least this big (with the output kept beside it) is read off the UI thread; a smaller one is read
    /// at once (a few milliseconds), so the transcript is there in the same frame as the click.</summary>
    public const long BackgroundReadThreshold = 192 * 1024;

    /// <summary>How many opened chats keep their timelines in memory. Clicking through fifty long chats used to keep all fifty —
    /// every tool output twice (the transcript and the log) — for the life of the app.</summary>
    public const int OpenedChatsKept = 8;

    /// <summary>Chats being read in the background right now, and the reads (see <see cref="HydrateAsync"/>).</summary>
    private readonly Dictionary<string, Task> _hydrating = new(StringComparer.Ordinal);

    /// <summary>Chats the user opened, most recent first, whose timelines are in memory because of it.</summary>
    private readonly List<string> _recentlyOpened = [];

    /// <summary>Whether a background read of the chat is under way (tests, the chat view's "Loading…").</summary>
    public bool IsLoadingInBackground(string chatId) => _hydrating.ContainsKey(chatId);

    /// <summary><see cref="Hydrate"/>, for a chat the user just opened: a long chat's file is read, decoded and replayed off the UI
    /// thread, and its timeline arrives in one change when ready, so the click (and the other chats streaming) never waits on
    /// it. Anything that needs the timeline at once and can wait for it — a turn, a task, compaction — awaits
    /// <see cref="HydrateAwaitedAsync"/>; the rest still call <see cref="Hydrate"/>, and a background read that finds the chat
    /// already loaded just steps aside.</summary>
    public void HydrateAsync(SessionVM vm)
    {
        if (vm.Loaded || _hydrating.ContainsKey(vm.Id))
        {
            if (vm.Loaded) Hydrate(vm);
            return;
        }
        var id = vm.Id;
        if (Log.ItemsInMemory(id) is not null || Log.StoredSize(id) < BackgroundReadThreshold)
        {
            Hydrate(vm);
            return;
        }
        // (The checkpoint store the replay reads "Files changed" rows from is made here, on the UI thread.)
        _ = Checkpoints;
        _hydrating[id] = LoadInBackgroundAsync(vm, Log.StoredPath(id));
    }

    /// <summary><see cref="Hydrate"/> for a caller that can wait: a long chat is read off the UI thread the way
    /// <see cref="HydrateAsync"/> does it (joining a read already under way), so the other chats keep streaming while a chat
    /// that was let go comes back. When it returns the chat is loaded, as after <see cref="Hydrate"/>.</summary>
    public async Task HydrateAwaitedAsync(SessionVM vm)
    {
        if (!vm.Loaded)
        {
            HydrateAsync(vm);
            if (_hydrating.TryGetValue(vm.Id, out var read)) await read;
        }
        // Loaded by now, or the background read stepped aside (unreadable, deleted): this finishes either way, and rebuilds the
        // model's transcript when it is missing.
        if (Sessions.Contains(vm)) Hydrate(vm);
    }

    private sealed record BackgroundRead(IReadOnlyList<LogItemRow> Rows, List<ChatEntryVM> Entries, List<LlmMessage> Transcript);

    private async Task LoadInBackgroundAsync(SessionVM vm, string path)
    {
        var id = vm.Id;
        BackgroundRead? read;
        try
        {
            read = await Task.Run(() =>
            {
                if (ConversationLog.ReadRows(path, id) is not { } rows) return null;
                var entries = ReplayEntries(rows, id);
                return new BackgroundRead(rows, entries, ReplayMessages(entries));
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Whatever went wrong here, the read still lands: the ordinary way (on the UI thread) sorts the chat out, rather than
            // leaving it "Loading…" for good with every turn in it waiting on a read that never ends.
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"chat {id} couldn't be read in the background: {error.Message}");
            read = null;
        }
        try
        {
            await _dispatcher.InvokeAsync(() => Land(vm, read));
        }
        catch (OperationCanceledException)
        {
            // The app is closing (its UI thread no longer takes work): nothing to land.
        }
    }

    /// <summary>A background read is back (on the UI thread): its timeline goes in place in one change — unless the chat was
    /// loaded meanwhile or deleted. Unreadable here, or rows recorded while it was read: the ordinary way sorts it out.</summary>
    private void Land(SessionVM vm, BackgroundRead? read)
    {
        _hydrating.Remove(vm.Id);
        if (vm.Loaded || !Sessions.Contains(vm)) return;
        if (read is null || Log.ItemsInMemory(vm.Id) is not null)
        {
            Hydrate(vm);
            return;
        }
        Log.AdoptRead(vm.Id, read.Rows);
        FinishLoading(vm, read.Entries, vm.Entries.Count == 0 ? read.Transcript : null);
    }

    /// <summary>Put a replayed timeline in place: as one change, then anything shown while the chat was unloaded (a notice) after
    /// it — except what was also recorded in the log, which the replay already has. Then what a loaded chat has: its files,
    /// a goal that paused for an answer, the Prompts timeline and the model's transcript.</summary>
    private void FinishLoading(SessionVM vm, List<ChatEntryVM> replayed, List<LlmMessage>? transcript = null)
    {
        // Replaying history isn't activity: an old (or imported) chat keeps its place in the list when it is opened.
        var updated = vm.UpdatedAt;
        var added = vm.Entries.ToList();
        if (replayed.Count > 0) vm.ReplaceEntries(added.Count == 0 ? replayed : replayed.Concat(NotReplayed(added, replayed, vm.UnloadedAt)));
        vm.UpdatedAt = updated;
        RebuildFileEdits(vm);
        // The plan as it was left: still the latest turn's when nothing was asked after it (AgentHost.Plan.cs).
        RestorePlanOnLoad(vm);
        // A goal that paused for an answer before the app closed is still waiting for it.
        if (vm.BlockedGoal is null && PausedGoalIn(vm.Entries) is { } paused) vm.BlockedGoal = paused;
        // An unfinished goal is offered again (the Resume Goal bar, the plan panel: AgentHost.GoalResume.cs).
        RefreshResumableGoal(vm);
        // The Prompts timeline: read from its file, or backfilled from what was just replayed.
        LoadPromptHistory(vm);
        // A hydrated session has no live engine; rebuild the model transcript so a follow-up turn keeps the conversation
        // rather than starting over. (A chat whose timeline was let go kept its own.)
        if (!_transcripts.ContainsKey(vm.Id)) _transcripts[vm.Id] = added.Count == 0 && transcript is not null ? transcript : ReplayMessages(vm.Entries);
        vm.Loaded = true;
        vm.NotifyContentChanged();
    }

    /// <summary>Of the entries shown while the chat was unloaded, the ones the replay doesn't already have: a notice that was
    /// both shown and recorded after <paramref name="since"/> is in the replay once.</summary>
    private static IEnumerable<ChatEntryVM> NotReplayed(List<ChatEntryVM> added, List<ChatEntryVM> replayed, DateTimeOffset since)
    {
        var from = since > DateTimeOffset.MinValue.AddSeconds(1) ? since.AddSeconds(-1) : since;
        var late = replayed.OfType<MessageEntryVM>().Where(e => e.At >= from).ToList();
        foreach (var entry in added)
        {
            if (entry is MessageEntryVM message && late.FirstOrDefault(l => l.Role == message.Role && l.Text == message.Text) is { } same)
            {
                late.Remove(same);
                continue;
            }
            yield return entry;
        }
    }

    /// <summary>A loaded chat without a model transcript (let go when it was idle, or never built) has it rebuilt from its
    /// timeline; one that has its own keeps it.</summary>
    private void KeepTranscript(SessionVM vm)
    {
        if (!_transcripts.ContainsKey(vm.Id)) _transcripts[vm.Id] = ReplayMessages(vm.Entries);
    }

    // MARK: Letting go

    /// <summary>The user opened <paramref name="vm"/>: it stays in memory, and the timeline of a chat opened long ago that nothing
    /// needs any more is let go (it is read back from disk if opened again).</summary>
    public void RememberOpened(SessionVM vm)
    {
        _recentlyOpened.Remove(vm.Id);
        _recentlyOpened.Insert(0, vm.Id);
        if (_recentlyOpened.Count <= OpenedChatsKept) return;
        var kept = _recentlyOpened.Take(OpenedChatsKept).ToList();
        foreach (var id in _recentlyOpened.Skip(OpenedChatsKept))
        {
            if (Session(id) is not { } old) continue;
            // Nothing in memory (and none on its way): nothing to let go, and nothing to keep track of.
            if (!old.Loaded && !_hydrating.ContainsKey(id)) continue;
            // One that can't go yet (working, waiting on the user) is tried again next time.
            if (!ReleaseTimeline(old)) kept.Add(id);
        }
        _recentlyOpened.Clear();
        _recentlyOpened.AddRange(kept);
    }

    /// <summary>Let a chat's displayed timeline go, if nothing needs it: not open, not working, not waiting on anyone, and no
    /// message still waiting for the agent to read it. Its engine goes with it (the next turn builds it again as it was). The
    /// model's transcript stays: rebuilt from the timeline it would keep only a line per tool call and none of the pictures,
    /// and with a dozen chats open the user clicks past one and back all day — the agent mustn't forget what it read each
    /// time. (It is bounded by the context window; memory pressure, a task list running dry and an automation run's end let it
    /// go too, see <see cref="EvictIdle"/>.) Pictures a tool captured are let go (they are previews; a chat read back from disk
    /// never had them either); the shield's line under an answer is in the log, so it comes back. Returns whether it went.</summary>
    public bool ReleaseTimeline(SessionVM vm)
    {
        if (!vm.Loaded || vm.Id == SelectedId || !IsIdleForEviction(vm)
            || vm.Entries.Any(e => e is MessageEntryVM { Steering: "sent" })) return false;
        Log.Release(vm.Id);
        vm.ReplaceEntries([]);
        vm.Loaded = false;
        RebuildFileEdits(vm);
        DropEngine(vm.Id);
        return true;
    }

    /// <summary>Let an idle chat's memory go: persist its (possibly compacted) timeline, drop the model transcript, the engine
    /// and its system prompt — the next turn rebuilds them from the timeline — and, unless the user is looking at it, the
    /// displayed timeline too (read back from disk when opened). A finished automation run, a task list that ran dry and memory
    /// pressure come here. Does nothing to a chat that is working or waiting on someone. Returns whether it let anything go.
    /// <paramref name="persistTimeline"/> false skips rewriting the chat's file from its timeline: memory pressure passes it (an
    /// interactive chat's file already has every row as it happened, and re-encoding twenty whole chats is the last thing to do
    /// while memory is tight).</summary>
    public bool EvictIdle(string chatId, bool persistTimeline = true)
    {
        if (Session(chatId) is not { } vm || !IsIdleForEviction(vm)) return false;
        // Only a fully loaded timeline may replace what's on disk.
        if (persistTimeline && vm.Loaded) Log.Resync(chatId, LogRows(vm.Entries, chatId));
        DropModelState(chatId);
        DiagnosticLog.Info(DiagnosticCategory.Session, $"chat {chatId}: idle, transcript and engine let go");
        if (SelectedId != chatId && vm.Loaded && ReleaseTimeline(vm)) vm.ContextUsed = null;
        return true;
    }

    /// <summary>Memory is getting tight: every idle chat but the one on screen (and <paramref name="keepChatId"/>) lets its
    /// timeline, transcript and engine go, without rewriting its file. Nothing that is working or waiting on the user is
    /// touched. Returns how many chats let something go.</summary>
    public int ReleaseIdleTimelines(string? keepChatId = null)
    {
        var evicted = 0;
        foreach (var vm in Sessions.ToList())
        {
            if (vm.Id == SelectedId || vm.Id == keepChatId) continue;
            if (!vm.Loaded && !_transcripts.ContainsKey(vm.Id) && !_engines.ContainsKey(vm.Id)) continue;
            if (EvictIdle(vm.Id, persistTimeline: false)) evicted++;
        }
        return evicted;
    }

    /// <summary>Nothing is using the chat: no turn, no run, no task list working it, no question for the user, no background
    /// agent, nothing streaming, no first message waiting on its worktree.</summary>
    private bool IsIdleForEviction(SessionVM vm) =>
        !vm.Running && !_runs.ContainsKey(vm.Id) && !_queueSessions.ContainsKey(vm.Id) && !IsQueueRunning(vm.Id)
        && vm.PendingGates.Count == 0 && vm.RunningBackgroundJobs.Count == 0 && vm.StreamingId is null
        && vm.WorktreeSetup is null;

    /// <summary>The model-facing state of a chat, which the next turn rebuilds from its timeline.</summary>
    private void DropModelState(string chatId)
    {
        _transcripts.Remove(chatId);
        DropEngine(chatId);
    }

    /// <summary>The chat's engine and what it was built from; the next turn builds them again exactly as they were.</summary>
    private void DropEngine(string chatId)
    {
        _engines.Remove(chatId);
        _engineKeys.Remove(chatId);
        _systemPrompts.Remove(chatId);
    }

    /// <summary>Whether the model transcript is held for a chat (tests).</summary>
    internal bool HoldsTranscript(string chatId) => _transcripts.ContainsKey(chatId);

    /// <summary>The model transcript held for a chat (tests).</summary>
    internal IReadOnlyList<LlmMessage>? TranscriptOf(string chatId) => _transcripts.GetValueOrDefault(chatId);

    /// <summary>Whether an engine is held for a chat (tests).</summary>
    internal bool HoldsEngine(string chatId) => _engines.ContainsKey(chatId);

    /// <summary>A deleted chat: nothing of its timeline is kept track of.</summary>
    private void ForgetOpened(string chatId)
    {
        _recentlyOpened.Remove(chatId);
        _hydrating.Remove(chatId);
    }

    /// <summary>A task list ran dry in a chat the user isn't looking at: its memory goes (it reads back from disk when opened).
    /// Blocked or stopped lists keep everything, so the work resumes with full context.</summary>
    private void AfterTaskListRanDry(string chatId)
    {
        if (_shuttingDown || chatId == SelectedId || Queue.Stats(chatId) is not { Finished: true }) return;
        EvictIdle(chatId);
    }
}
