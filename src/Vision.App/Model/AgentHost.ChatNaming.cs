using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Chat names that keep up with the chat
//
// A new chat shows the first line of its first message at once. After a turn finishes, the chat's own model names it from its
// first reply and — keeping up — looks at the name again after a turn that changed files or finished a /goal or its step list,
// or every three turns and ten minutes, answering KEEP or a new 3-6 word title (the rules are the core's ChatNaming). Only a
// title the harness gave is ever changed: Rename… makes a title the user's, and an automation's, a task list's or another
// app's chat keeps its own. Where each title came from is kept with the chat, so that survives a restart.
//
// The naming request is tiny (no tools, no thinking, 24 tokens), goes to the chat's own route as it is set up now through
// the same sensitive-data shield as its turns, and never runs beside the chat's own work: one per chat, it waits until the
// chat has been idle for a few seconds (woken when a run ends, never polling), and is cut off when the chat starts working
// again — after which the chat isn't asked again for a while. A failure changes nothing. The same behaviour and the same words
// as Vision for macOS (AppTransport.swift).

public sealed partial class AgentHost
{
    /// <summary>A first name wants a reply that says something ("Hi!" names nothing): longer than this. A later turn tries again.</summary>
    public const int FirstNameMinReply = 40;

    /// <summary>The naming request waiting or under way for each chat (one at a time per chat), with a token so a finished
    /// request only clears its own entry.</summary>
    private readonly Dictionary<string, (Guid Token, CancellationTokenSource Cts)> _namingTasks = new(StringComparer.Ordinal);
    /// <summary>Chats whose naming request has gone to the model (past waiting for the chat to be idle): the chat starting work
    /// stops it. Keyed to the request's token, so a cancelled request finishing late can't clear the flag of the one that
    /// replaced it.</summary>
    private readonly Dictionary<string, Guid> _namingAsking = new(StringComparer.Ordinal);
    /// <summary>Per chat: no new naming request before this time (see <see cref="NamingCancelBackoff"/>).</summary>
    private readonly Dictionary<string, DateTimeOffset> _namingBackoffUntil = new(StringComparer.Ordinal);
    /// <summary>Naming requests waiting for their chat to go idle, woken when one of its runs ends.</summary>
    private readonly IdleWaiters _namingIdleWaiters = new();

    /// <summary>How often a title that only drifts is looked at again (tests shorten it).</summary>
    public ChatNamingRule NamingRule { get; set; } = ChatNamingRule.Standard;
    /// <summary>How long a chat must stay idle before its naming request goes to the model (tests shorten it). A chat that carries
    /// on at once (the user's next message, a goal round, an automatic continuation) would otherwise cut the request off.</summary>
    public TimeSpan NamingIdleDelay { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>After a naming request was cut off by the chat's own next work, how long before another is scheduled (tests
    /// shorten it). What the chat does meanwhile still counts, so the first turn after this asks.</summary>
    public TimeSpan NamingCancelBackoff { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>The longest a waiting naming request sleeps before looking at its chat again: only a safety net for a run whose
    /// end went unannounced.</summary>
    public TimeSpan NamingIdleSafety { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>The clock naming decides by (when a title was last looked at, the back-off): tests move it forward.</summary>
    public TimeProvider NamingClock { get; set; } = TimeProvider.System;

    private DateTimeOffset NamingNow => NamingClock.GetLocalNow();

    /// <summary>Tests: a naming request is waiting or under way for the chat.</summary>
    internal bool NamingPending(string id) => _namingTasks.ContainsKey(id);

    /// <summary>Tests: the chat's naming request is at the model.</summary>
    internal bool NamingAsking(string id) => _namingAsking.ContainsKey(id);

    // MARK: Where a title came from

    /// <summary>Where a chat's title came from. A chat stored before that was kept has it worked out now, from its title and its
    /// first message (<see cref="ChatNaming.InferredSource"/>, in the safe direction), and kept.</summary>
    public TitleSource TitleSourceOf(SessionVM vm)
    {
        if (vm.TitleSource is { } known) return known;
        // The stored rows, not the timeline: working it out doesn't load a chat nobody opened.
        var first = (Log.ReadRows(vm.Id) ?? []).FirstOrDefault(r => r.Kind == "user")?.Text
                    ?? vm.Entries.OfType<MessageEntryVM>().FirstOrDefault(m => m.Role == MessageRole.User)?.Text;
        var inferred = ChatNaming.InferredSource(vm.Title, first, vm.IsAgent);
        vm.TitleSource = inferred;
        Log.SetTitleSource(vm.Id, inferred.Raw());
        return inferred;
    }

    /// <summary>Rename a chat, noting where the title came from (kept with the chat). Only an <see cref="TitleSource.Auto"/> title
    /// is ever changed by the harness afterwards; a user's or a <see cref="TitleSource.Fixed"/> one stays.</summary>
    public void RenameSession(string id, string title, TitleSource source)
    {
        if (Session(id) is not { } vm) return;
        vm.Title = title;
        vm.TitleSource = source;
        Log.SetTitle(id, title, source.Raw());
    }

    /// <summary>A new chat's title ("New chat", then its first line) is the harness's.</summary>
    private void NoteNewChatTitle(SessionVM vm)
    {
        vm.TitleSource = TitleSource.Auto;
        Log.SetTitleSource(vm.Id, TitleSource.Auto.Raw());
    }

    // MARK: After a turn

    /// <summary>What a turn starts from, to tell afterwards whether it changed files or finished its step list.</summary>
    private readonly record struct NamingTurnStart(HashSet<string> FilesBefore, bool PlanDoneBefore);

    private static NamingTurnStart NamingTurnStarted(SessionVM vm) =>
        new(vm.TurnFiles.ToHashSet(StringComparer.OrdinalIgnoreCase), StepListDone(vm.Todos));

    /// <summary>A step list with every step done.</summary>
    internal static bool StepListDone(IReadOnlyList<TodoItem> todos) => todos.Count > 0 && todos.All(t => t.Status == TodoStatus.Completed);

    /// <summary>A chat's turn finished (it ended by itself — a goal that needs the user included): note what it did, and ask the
    /// model about the title if it is time (see <see cref="ChatNaming.Decide"/>). A task list's goal tasks don't come here: their
    /// chats keep the names they have.</summary>
    private void ChatTurnFinished(SessionVM vm, NamingTurnStart start, string? goal, bool goalCompleted)
    {
        try
        {
            NoteTurnForNaming(vm, start, goal, goalCompleted);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Best effort: the chat's name never costs it a turn that worked.
        }
    }

    private void NoteTurnForNaming(SessionVM vm, NamingTurnStart start, string? goal, bool goalCompleted)
    {
        if (_queueSessions.ContainsKey(vm.Id)) return;
        // What the turn did still counts below; only the asking waits out a recent cut-off request.
        var backingOff = _namingBackoffUntil.TryGetValue(vm.Id, out var until) && NamingNow < until;
        var activity = vm.NamingActivity;
        activity.Turns++;
        // The files this turn's tools changed (a turn the harness started itself may still list the turn before's).
        activity.AddFiles(vm.TurnFiles.Where(f => !start.FilesBefore.Contains(f)).Select(Path.GetFileName));
        if (goalCompleted) activity.GoalCompleted = true;
        if (!start.PlanDoneBefore && StepListDone(vm.Todos)) activity.PlanCompleted = true;
        if (goal is not null) activity.Goal = goal;
        switch (ChatNaming.Decide(Config.ChatNamingMode, TitleSourceOf(vm), vm.TitleCheckedAt, activity, NamingNow, NamingRule))
        {
            case ChatNamingDecision.None:
                return;
            case ChatNamingDecision.Name when LatestReply(vm).Length <= FirstNameMinReply:
                // A first name wants a reply that says something; a later turn tries again.
                return;
        }
        if (backingOff) return;
        _namingBackoffUntil.Remove(vm.Id);
        ScheduleNaming(vm, manual: false);
    }

    // MARK: Rename with AI

    /// <summary>Rename with AI (the sidebar): name the chat from what it is about now, whoever named it before and whatever Name
    /// chats says. The new title is the harness's, so it keeps up with the chat from then on.</summary>
    public void RenameWithAI(string id)
    {
        if (Session(id) is not { } vm) return;
        CancelNaming(id);
        ScheduleNaming(vm, manual: true);
    }

    // MARK: The request

    /// <summary>Start a chat's naming request unless one is already waiting or under way. It waits for the chat to be idle first,
    /// and goes when the chat is deleted.</summary>
    private void ScheduleNaming(SessionVM vm, bool manual)
    {
        var id = vm.Id;
        if (_namingTasks.ContainsKey(id)) return;
        var token = Guid.NewGuid();
        var cts = new CancellationTokenSource();
        _namingTasks[id] = (token, cts);
        _ = RunNamingGuardedAsync(vm, manual, token, cts);
    }

    private async Task RunNamingGuardedAsync(SessionVM vm, bool manual, Guid token, CancellationTokenSource cts)
    {
        var id = vm.Id;
        // The chat starting work stops a request at the model (a naming request never runs beside the chat's own turn,
        // /compact, /skill new or task); a run ending wakes a request waiting for the chat to be idle.
        void OnChatChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SessionVM.Running)) return;
            if (vm.Running) CancelNaming(id, onlyIfAsking: true);
            // The run's own clean-up (releasing it) follows its Running flag: look once that is done.
            else _dispatcher.BeginInvoke(DispatcherPriority.Background, () => WakeNamingWaiters());
        }
        vm.PropertyChanged += OnChatChanged;
        try
        {
            await RunNamingAsync(id, manual, token, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled: nothing to do.
        }
        catch (Exception)
        {
            // Best effort: a naming request that goes wrong leaves the title as it is.
        }
        finally
        {
            vm.PropertyChanged -= OnChatChanged;
            if (_namingTasks.TryGetValue(id, out var current) && current.Token == token) _namingTasks.Remove(id);
            if (_namingAsking.TryGetValue(id, out var asking) && asking == token) _namingAsking.Remove(id);
            cts.Dispose();
        }
    }

    /// <summary>Stop a chat's naming request (the chat went, or it started working while the model was being asked). What the chat
    /// did since the last look is kept, so the next turn that finishes asks again.</summary>
    /// <param name="onlyIfAsking">Only a request already at the model: one still waiting for the chat to be idle stays, and goes
    /// once the work ends. A request cut off this way isn't followed by another for <see cref="NamingCancelBackoff"/>.</param>
    private void CancelNaming(string id, bool onlyIfAsking = false)
    {
        if (onlyIfAsking && !_namingAsking.ContainsKey(id)) return;
        // Cut off by the chat's own work: a chat this busy isn't asked again for a while, so it doesn't spend a request (and a
        // connection) per turn that never gets answered.
        if (onlyIfAsking) _namingBackoffUntil[id] = NamingNow + NamingCancelBackoff;
        if (_namingTasks.Remove(id, out var task)) task.Cts.Cancel();
        _namingAsking.Remove(id);
    }

    /// <summary>Stop All, or the app closing: every naming request goes.</summary>
    private void CancelAllNaming()
    {
        foreach (var id in _namingTasks.Keys.ToList()) CancelNaming(id);
    }

    /// <summary>A deleted chat's naming state goes with it.</summary>
    private void ForgetNaming(string id)
    {
        CancelNaming(id);
        _namingBackoffUntil.Remove(id);
    }

    /// <summary>One naming request: wait until the chat is idle, ask the chat's own model (through the same shield its turns go
    /// through), and apply the answer if the title is still the harness's. Best effort: a failure leaves the title as it is.</summary>
    private async Task RunNamingAsync(string id, bool manual, Guid token, CancellationToken ct)
    {
        SessionVM vm;
        ProviderProfile? profile;
        while (true)
        {
            if (await WaitUntilSettledAsync(id, ct) is not { } settled) return;
            vm = settled;
            if (!manual)
            {
                // The setting may have changed while it waited: Off names nothing, From the first reply names once.
                var mode = Config.ChatNamingMode;
                if (mode == ChatNamingMode.Off || TitleSourceOf(vm) != TitleSource.Auto) return;
                if (mode == ChatNamingMode.FirstReply && vm.TitleCheckedAt is not null) return;
            }
            // The chat's model server is switching models and answers nothing now: the next turn that finishes asks again.
            if (ChatServerSwitching(vm))
            {
                if (manual) Banner = $"Couldn't name “{vm.Title}”: its model server is switching models. Try again once it's ready.";
                return;
            }
            profile = await NamingRouteAsync(vm);
            if (ct.IsCancellationRequested || !Sessions.Contains(vm)) return;
            // The chat started working while its model was looked up: wait for that to end.
            if (!IsBusy(vm)) break;
        }
        if (profile is null)
        {
            if (manual) Banner = $"Couldn't name “{vm.Title}”: it has no model to ask.";
            return;
        }
        // A Sensitive chat's text goes only where its turns may go.
        if (ConversationRefusal(vm, profile) is { } refused)
        {
            if (manual) Banner = $"Couldn't name “{vm.Title}”: {refused}";
            return;
        }
        Hydrate(vm);
        var canKeep = !manual && vm.TitleCheckedAt is not null;
        var context = new ChatNamingContext(vm.Title, RecentPrompts(vm), LatestReply(vm), [.. vm.NamingActivity.Files],
            vm.NamingActivity.Goal ?? vm.LastGoal);
        var request = ChatNaming.Request(context, canKeep, profile.Model);
        // What the title was when the model was asked: if anything renames the chat meanwhile (the user's Rename…, Rename with
        // AI included), that title stands.
        var askedTitle = vm.Title;
        var askedSource = TitleSourceOf(vm);
        _namingAsking[id] = token;
        var answer = new StringBuilder();
        var failed = false;
        try
        {
            // The same client a turn gets for this route (and so the same shield), without the chat's backups: a name isn't worth
            // sending the conversation to another model. No session id: nothing about the request shows in the chat.
            await foreach (var streamed in MakeClient(profile).StreamAsync(request, ct))
            {
                if (streamed is LlmStreamEvent.Text text) answer.Append(text.Delta);
            }
        }
        catch (Exception)
        {
            failed = true;
        }
        if (_namingAsking.TryGetValue(id, out var asking) && asking == token) _namingAsking.Remove(id);
        if (ct.IsCancellationRequested || !Sessions.Contains(vm)) return;
        // Renamed while the model was thinking (by the user, or by what took the chat over): that title stands.
        if (vm.Title != askedTitle || TitleSourceOf(vm) != askedSource) return;
        if (!manual && TitleSourceOf(vm) != TitleSource.Auto) return;
        // Asked and answered (or failed): the counting starts again, so a model that can't name the chat isn't asked after every
        // turn.
        vm.TitleCheckedAt = NamingNow;
        vm.NamingActivity = new ChatNamingActivity();
        Log.SetTitleCheckedAt(id, vm.TitleCheckedAt);
        switch (failed ? new ChatNamingAnswer.Unusable() : ChatNaming.Read(answer.ToString(), vm.Title))
        {
            case ChatNamingAnswer.Title named:
                RenameSession(id, named.Text, TitleSource.Auto);
                break;
            case ChatNamingAnswer.Keep:
                // Rename with AI on a title someone else gave: the same words, handed back to the harness.
                if (manual && vm.TitleSource != TitleSource.Auto) RenameSession(id, vm.Title, TitleSource.Auto);
                break;
            case ChatNamingAnswer.Unusable:
                if (manual) Banner = $"Couldn't name “{vm.Title}”: the model didn't answer with a title.";
                break;
        }
    }

    /// <summary>The model a chat's naming request goes to: the route its turns use, as it is set up now — <see cref="ChatRoute(SessionVM?)"/>
    /// reads the settings every time (the route's privacy, and so whether the shield masks, and its key), so a route made masked
    /// since the last turn is masked here too, and a chat whose route has gone falls back to the primary, where its next turn
    /// would go. Never the copy the chat's engine was built with (_engineKeys): that would bring back a route's old privacy.
    /// None for a chat another app pinned to a route that has gone, or on a Guardian model while signed out.</summary>
    private async Task<ProviderProfile?> NamingRouteAsync(SessionVM vm)
    {
        try
        {
            return await ResolveRouteAsync(vm);
        }
        catch (Exception)
        {
            // The server didn't say what it serves: ask the route as it is configured (a failure then counts as one).
            return ChatRoute(vm) is { } route ? Effective(route) : null;
        }
    }

    /// <summary>Wait until the chat has been idle for <see cref="NamingIdleDelay"/> (no turn, no run about to start), and return it;
    /// null when the wait was cancelled or the chat went. A busy chat's wait sleeps until a run ends rather than looking every
    /// fraction of a second; the long timeout is only a safety net.</summary>
    private async Task<SessionVM?> WaitUntilSettledAsync(string id, CancellationToken ct)
    {
        while (true)
        {
            if (ct.IsCancellationRequested || Session(id) is not { } current) return null;
            if (IsBusy(current))
            {
                // A run whose Running flag is already down is still releasing itself (that follows on the dispatcher): look again
                // once it has. Otherwise the run's end wakes the wait (see RunNamingGuardedAsync).
                if (!current.Running) _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () => WakeNamingWaiters());
                await _namingIdleWaiters.WaitAsync(id, NamingIdleSafety, ct);
                continue;
            }
            if (NamingIdleDelay <= TimeSpan.Zero) return current;
            try
            {
                await Task.Delay(NamingIdleDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            // Busy again (or gone) meanwhile: wait for that run to end, then for the chat to settle again.
            if (ct.IsCancellationRequested || Session(id) is not { } again || IsBusy(again)) continue;
            return again;
        }
    }

    /// <summary>A run ended somewhere: wake the waits for chats that are idle now (or gone).</summary>
    private void WakeNamingWaiters()
    {
        foreach (var id in _namingIdleWaiters.WaitingIds)
        {
            if (Session(id) is { } vm && IsBusy(vm)) continue;
            _namingIdleWaiters.ResumeAll(id);
        }
    }

    // MARK: What the model is told

    /// <summary>The last few things the user asked in a chat, oldest first (messages sent into a running turn and goal rounds'
    /// "keep going" lines left out).</summary>
    internal static IReadOnlyList<string> RecentPrompts(SessionVM vm, int limit = 3)
    {
        var prompts = new List<string>();
        for (var i = vm.Entries.Count - 1; i >= 0 && prompts.Count < limit; i--)
        {
            if (vm.Entries[i] is MessageEntryVM { Role: MessageRole.User, Steering: null } message
                && !message.Text.StartsWith("↻ round", StringComparison.Ordinal))
                prompts.Add(message.Text);
        }
        prompts.Reverse();
        return prompts;
    }

    /// <summary>The chat's latest reply ("" when it has none).</summary>
    internal static string LatestReply(SessionVM vm)
    {
        for (var i = vm.Entries.Count - 1; i >= 0; i--)
        {
            if (vm.Entries[i] is MessageEntryVM { Role: MessageRole.Assistant } reply && !string.IsNullOrWhiteSpace(reply.Text)) return reply.Text;
        }
        return "";
    }
}
