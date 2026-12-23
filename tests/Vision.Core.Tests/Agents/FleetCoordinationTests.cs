namespace Vision.Core.Tests;

/// <summary>Which servers take subagents at all, how a server that says "slow down" is eased off and back in, and how the chats
/// share the slots (Vision for macOS 0.26: FleetCoordinationTests.swift). The clock and the cool-down are the test's own, so
/// nothing here waits for real minutes; the fleet's timer looks at the clock every few milliseconds.</summary>
public sealed class FleetCoordinationTests
{
    private readonly ManualClock _clock = new();
    private readonly RouteCooldown _cooldown = new();

    private AgentFleet MakeFleet(params FleetServer[] servers)
    {
        var fleet = new AgentFleet(_clock, _cooldown) { Nap = TimeSpan.FromMilliseconds(5) };
        fleet.Configure(servers);
        return fleet;
    }

    private static FleetServer Server(string id, bool primary = false, int max = 2, bool isPrivate = true, bool interactiveOnly = false,
                                      bool takes = true, string? key = null, Func<Task<FleetTarget>>? resolve = null) => new()
    {
        Id = id,
        Label = id,
        IsPrimary = primary,
        MaxParallel = max,
        IsPrivate = isPrivate,
        InteractiveOnly = interactiveOnly,
        TakesSubagents = takes,
        CooldownKey = key,
        Resolve = _ => resolve is null ? Task.FromResult(new FleetTarget(FleetTestSupport.Reports(id), "model-" + id, 8_000)) : resolve(),
    };

    /// <summary>The server behind <paramref name="key"/> says to slow down, for <paramref name="seconds"/> from now.</summary>
    private void Rest(string key, double seconds) => _cooldown.HoldFor(key, TimeSpan.FromSeconds(seconds), 429, "slow down", _clock.GetUtcNow());

    private static FleetStatus Status(AgentFleet fleet, string id) => fleet.Snapshot().Single(s => s.Id == id);

    private static Task<FleetLease> Acquire(AgentFleet fleet, string? preferred = null, bool sensitive = false, bool unattended = false,
                                            string? owner = null, CancellationToken cancellationToken = default) =>
        fleet.AcquireAsync(new FleetRequest { Preferred = preferred, Sensitive = sensitive, Unattended = unattended, Owner = owner }, cancellationToken);

    /// <summary>Wait until <paramref name="count"/> tasks are in line, so a test knows who came first.</summary>
    private static async Task InLine(AgentFleet fleet, int count)
    {
        for (var i = 0; i < 500 && fleet.Waiting != count; i++) await Task.Delay(10);
        Assert.Equal(count, fleet.Waiting);
    }

    private static async Task<string> Message(Func<Task<FleetLease>> work)
    {
        try
        {
            using var lease = await work().WaitAsync(TimeSpan.FromSeconds(5));
            return "ran on " + lease.Label;
        }
        catch (FleetUnavailableException error)
        {
            return error.Message;
        }
    }

    // MARK: Who takes subagents

    [Fact]
    public async Task AServerThatTakesNoSubagentsIsListedButNeverLeased()
    {
        var fleet = MakeFleet(Server("primary", primary: true, max: 4, takes: false), Server("worker", max: 1));
        Assert.Equal(["primary", "worker"], fleet.Servers.Select(s => s.Id));
        Assert.Equal([false, true], fleet.Snapshot().Select(s => s.TakesSubagents));
        Assert.Equal(1, fleet.Capacity);

        // The primary may take overflow (the default), and is even asked for by name: still not.
        var held = await Acquire(fleet, preferred: "primary");
        Assert.Equal("worker", held.Label);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        Assert.False(waiting.IsCompleted, "it waits for the worker rather than going to the primary");
        held.Dispose();
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("worker", lease.Label);
    }

    [Fact]
    public async Task WithSubagentsOffEverywhereEveryKindOfTaskIsToldSo()
    {
        var fleet = MakeFleet(Server("primary", primary: true, takes: false), Server("other", takes: false));
        Assert.False(fleet.HasWorkers);
        Assert.Equal(0, fleet.Capacity);
        Assert.Equal(AgentFleet.SubagentsOff, await Message(() => Acquire(fleet)));
        Assert.Equal(AgentFleet.SubagentsOff, await Message(() => Acquire(fleet, sensitive: true)));
        Assert.Equal(AgentFleet.SubagentsOff, await Message(() => Acquire(fleet, unattended: true)));
        Assert.Contains("Allow subagents", AgentFleet.SubagentsOff);
    }

    /// <summary>A chat whose own model the user said no to: its subagents go to the others, and with none they are off.</summary>
    [Fact]
    public async Task AChatsOwnModelThatTakesNoSubagentsIsNeverLeased()
    {
        var fleet = MakeFleet();
        var home = Server("spark-b", primary: true, max: 4, takes: false);
        Assert.Equal(AgentFleet.SubagentsOff, await Message(() => fleet.AcquireAsync(new FleetRequest { Home = home }, default)));
        fleet.Configure([Server("worker", max: 1)]);
        using var lease = await fleet.AcquireAsync(new FleetRequest { Home = home }, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("worker", lease.Label);
        Assert.Equal(1, fleet.ChoiceCount(home, null));
    }

    [Fact]
    public async Task SwitchingSubagentsOffEndsTheWaitOfATaskInLine()
    {
        var fleet = MakeFleet(Server("only", primary: true, max: 1));
        var held = await Acquire(fleet);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        fleet.Configure([Server("only", primary: true, max: 1, takes: false)]);
        var error = await Assert.ThrowsAsync<FleetUnavailableException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(AgentFleet.SubagentsOff, error.Message);
        // The one at work carries on and gives its slot back as ever.
        Assert.Equal(1, Status(fleet, "only").InFlight);
        held.Dispose();
        Assert.Equal(0, Status(fleet, "only").InFlight);
    }

    [Fact]
    public async Task APrimaryWithoutOtherWillingServersTakesThemAll()
    {
        // "Use the primary too" is about overflow from other servers: with none that may help, it takes everything.
        var fleet = MakeFleet(Server("primary", primary: true, max: 2), Server("other", takes: false));
        fleet.UsePrimaryWhenWorkersBusy = false;
        using var ordinary = await Acquire(fleet);
        using var sensitive = await Acquire(fleet, sensitive: true);
        Assert.Equal(["primary", "primary"], new[] { ordinary.Label, sensitive.Label });
        Assert.False(fleet.HasWorkers, "a server that takes no subagents is no worker");
    }

    [Fact]
    public async Task SensitiveAndUnattendedWorkKeepOffServersThatTakeNoSubagentsToo()
    {
        var noPrivate = MakeFleet(Server("spark", primary: true, takes: false), Server("kimi", isPrivate: false));
        Assert.Equal(NoPrivateServerException.Text, await Message(() => Acquire(noPrivate, sensitive: true)));
        var interactive = MakeFleet(Server("spark", primary: true, takes: false), Server("qwen", interactiveOnly: true));
        var unattended = await Message(() => Acquire(interactive, unattended: true));
        Assert.Contains("interactive use only", unattended);
        Assert.EndsWith("Do it yourself.", unattended);
    }

    [Fact]
    public void ATaskCanOnlyMoveToAServerThatMayTakeIt()
    {
        var fleet = MakeFleet(Server("spark", primary: true), Server("qwen", isPrivate: false, interactiveOnly: true), Server("spare", takes: false));
        Assert.Equal(2, fleet.ChoiceCount(null, null, sensitive: false, unattended: false));
        Assert.Equal(1, fleet.ChoiceCount(null, null, sensitive: false, unattended: true));
        Assert.Equal(1, fleet.ChoiceCount(null, null, sensitive: true, unattended: false));
    }

    [Fact]
    public async Task AllowingThePrimaryToHelpReachesTheTasksAlreadyWaiting()
    {
        var fleet = MakeFleet(Server("primary", primary: true), Server("worker", max: 1));
        fleet.UsePrimaryWhenWorkersBusy = false;
        using var held = await Acquire(fleet);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        fleet.UsePrimaryWhenWorkersBusy = true;
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("primary", lease.Label);
    }

    // MARK: Resting

    [Fact]
    public async Task ARestingServerGetsNoNewSubagentUntilItsHoldEnds()
    {
        var fleet = MakeFleet(Server("a", key: "key-a"), Server("b", max: 4, key: "key-b"));
        Rest("key-a", 30);
        var resting = Status(fleet, "a");
        Assert.Equal(_clock.GetUtcNow().AddSeconds(30), resting.RestingUntil);
        Assert.True(resting.Healthy, "it isn't down");
        Assert.Null(Status(fleet, "b").RestingUntil);

        // Everything goes to the other one meanwhile, also when the resting one is asked for.
        var first = await Acquire(fleet);
        var second = await Acquire(fleet, preferred: "a");
        Assert.Equal(["b", "b"], new[] { first.Label, second.Label });

        _clock.AdvanceSeconds(30);
        Assert.Null(Status(fleet, "a").RestingUntil);
        var third = await Acquire(fleet);
        Assert.Equal("a", third.Label);
        foreach (var lease in new[] { first, second, third }) lease.Dispose();
    }

    [Fact]
    public async Task ThePrimaryStepsInForAWorkerThatRests()
    {
        // As for one that is down: resting isn't being busy, which is all "keep the primary free" is about.
        var fleet = MakeFleet(Server("primary", primary: true), Server("worker", key: "k"));
        fleet.UsePrimaryWhenWorkersBusy = false;
        Rest("k", 30);
        using var lease = await Acquire(fleet);
        Assert.Equal("primary", lease.Label);
    }

    [Fact]
    public async Task WhenEveryWillingServerRestsATaskWaitsAndTheTimerWakesIt()
    {
        var fleet = MakeFleet(Server("only", primary: true, max: 4, key: "k"), Server("off", takes: false));
        Rest("k", 30);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        _clock.AdvanceSeconds(29);
        await Task.Delay(60);
        Assert.False(waiting.IsCompleted, "one second to go");
        // Nobody releases anything; the end of the hold alone must bring it on.
        _clock.AdvanceSeconds(1);
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("only", lease.Label);
    }

    /// <summary>A task whose every server rests says until when, or it looks stuck: with one provider, that is the chat's own.</summary>
    [Fact]
    public void WhenEveryServerOfAChatRestsItIsSaidUntilWhen()
    {
        var fleet = MakeFleet();
        var home = Server("home", primary: true, key: "k");
        Assert.Null(fleet.AllRestUntil(home, null));
        Rest("k", 30);
        Assert.Equal(_clock.GetUtcNow().AddSeconds(30), fleet.AllRestUntil(home, null));
        // One that doesn't rest is somewhere to go: then it isn't the rest it waits for.
        fleet.Configure([Server("worker")]);
        Assert.Null(fleet.AllRestUntil(home, null));
        Assert.Equal(_clock.GetUtcNow().AddSeconds(30), fleet.AllRestUntil(home, new HashSet<string>()));
    }

    [Fact]
    public async Task AHoldThatGetsLongerIsWaitedOutToItsNewEnd()
    {
        var fleet = MakeFleet(Server("only", primary: true, key: "k"));
        Rest("k", 10);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        Rest("k", 60);
        _clock.AdvanceSeconds(20);
        await Task.Delay(60);
        Assert.False(waiting.IsCompleted);
        _clock.AdvanceSeconds(40);
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ARestingServerIsWaitedForRatherThanTryingOneThatIsDown()
    {
        var fleet = MakeFleet(Server("down"), Server("resting", key: "k"));
        var failed = await Acquire(fleet, preferred: "down");
        Assert.Equal("down", failed.Label);
        failed.Fail(LlmException.Connection("refused"));
        failed.Dispose();
        Rest("k", 10);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        Assert.False(waiting.IsCompleted, "the one that only rests is worth waiting for");
        _clock.Advance(TimeSpan.FromSeconds(10));
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("resting", lease.Label);
    }

    [Fact]
    public async Task AServerThatStartsToRestWhileItIsAskedIsWaitedFor()
    {
        // The only server refuses with "slow down" just as the task is about to start: that is a wait, not a failure.
        var asked = 0;
        FleetServer? only = null;
        only = Server("only", primary: true, key: "k", resolve: () =>
        {
            if (Interlocked.Increment(ref asked) == 1)
            {
                Rest("k", 30);
                throw LlmException.Throttled(429, TimeSpan.FromSeconds(30), "slow down");
            }
            return Task.FromResult(new FleetTarget(FleetTestSupport.Reports("x"), "m", 8_000));
        });
        var fleet = MakeFleet(only);
        var waiting = Acquire(fleet);
        for (var i = 0; i < 500 && !(Volatile.Read(ref asked) == 1 && fleet.Waiting == 1); i++) await Task.Delay(10);
        Assert.Equal((1, 1), (Volatile.Read(ref asked), fleet.Waiting));
        Assert.False(waiting.IsCompleted);
        _clock.AdvanceSeconds(30);
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref asked));
    }

    [Fact]
    public async Task StopEndsAWaitForARestingServer()
    {
        var fleet = MakeFleet(Server("only", primary: true, key: "k"));
        Rest("k", 600);
        using var stop = new CancellationTokenSource();
        var waiting = Acquire(fleet, cancellationToken: stop.Token);
        await InLine(fleet, 1);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, fleet.Waiting);
        Assert.Equal(0, Status(fleet, "only").InFlight);
    }

    [Fact]
    public void TheListenerHearsWhenOneOfItsServersStartsToRest()
    {
        var fleet = MakeFleet(Server("a", key: "k"));
        var resting = new List<bool>();
        fleet.Changed += () =>
        {
            lock (resting) resting.Add(fleet.Snapshot()[0].RestingUntil is not null);
        };
        Rest("somebody else's", 30);
        Assert.Empty(resting);
        Rest("k", 30);
        Assert.Equal([true], resting);
    }

    /// <summary>The app's own cool-down (the one the clients write to) is the one a fleet watches by default.</summary>
    [Fact]
    public void TheAppsOwnCooldownIsTheOneItWatches()
    {
        var key = "fleet-test-" + Guid.NewGuid().ToString("N");
        var fleet = new AgentFleet();
        fleet.Configure([Server("a", max: 4, key: key)]);
        RouteCooldown.Shared.HoldFor(key, TimeSpan.FromSeconds(30), 429, "slow down");
        Assert.NotNull(fleet.Snapshot()[0].RestingUntil);
        Assert.Equal(2, fleet.Snapshot()[0].CurrentLimit);
    }

    // MARK: Fewer at once, and more again

    [Fact]
    public async Task ASlowDownHalvesTheLimitOnceAndFinishedTasksGiveItBack()
    {
        var fleet = MakeFleet(Server("a", max: 8, key: "k"));
        Assert.Equal(8, Status(fleet, "a").CurrentLimit);
        var leases = new List<FleetLease>();
        for (var i = 0; i < 5; i++) leases.Add(await Acquire(fleet));

        Rest("k", 20);
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);
        // The other requests in flight hear the same thing a moment later, and make the hold a little longer.
        _clock.AdvanceSeconds(2);
        Rest("k", 20);
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);
        // One that finishes while the server rests was let in before: no reason to send more afterwards.
        Pop(leases).Dispose();
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);

        _clock.AdvanceSeconds(20);
        Assert.Equal(8, Status(fleet, "a").MaxParallel);
        Pop(leases).Dispose();
        Assert.Equal(5, Status(fleet, "a").CurrentLimit);
        Pop(leases).Dispose();
        Assert.Equal(6, Status(fleet, "a").CurrentLimit);
        // Stopped or failed work is no sign that the server takes more.
        var stopped = Pop(leases);
        stopped.Abandon();
        stopped.Dispose();
        var failed = Pop(leases);
        failed.Fail(LlmException.Http(400, "bad request"));
        failed.Dispose();
        Assert.Equal(6, Status(fleet, "a").CurrentLimit);

        // It says so again: half of what it had by now.
        Rest("k", 5);
        Assert.Equal(3, Status(fleet, "a").CurrentLimit);
    }

    private static FleetLease Pop(List<FleetLease> leases)
    {
        var last = leases[^1];
        leases.RemoveAt(leases.Count - 1);
        return last;
    }

    [Fact]
    public async Task TheHalvedLimitIsKeptToAndNeverGoesBelowOne()
    {
        var fleet = MakeFleet(Server("a", max: 3, key: "k"));
        Rest("k", 5);
        _clock.AdvanceSeconds(5);
        Rest("k", 5);
        _clock.AdvanceSeconds(5);
        Rest("k", 5);
        Assert.Equal(1, Status(fleet, "a").CurrentLimit);
        _clock.AdvanceSeconds(5);
        var first = await Acquire(fleet);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        Assert.False(waiting.IsCompleted, "one at a time for now");
        first.Dispose();
        var second = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Status(fleet, "a").CurrentLimit);
        second.Dispose();
        Assert.Equal(3, Status(fleet, "a").CurrentLimit);
    }

    [Fact]
    public void QuietMinutesGiveTheLimitBack()
    {
        var fleet = MakeFleet(Server("a", max: 4, key: "k"));
        Rest("k", 10);
        _clock.AdvanceSeconds(10);
        Assert.Equal(2, Status(fleet, "a").CurrentLimit);
        _clock.AdvanceSeconds(59);
        Assert.Equal(2, Status(fleet, "a").CurrentLimit);
        _clock.AdvanceSeconds(1);
        Assert.Equal(3, Status(fleet, "a").CurrentLimit);
        _clock.AdvanceSeconds(60);
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);
        _clock.AdvanceSeconds(6_000);
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);
    }

    [Fact]
    public async Task AWaitingTaskGetsTheSlotAQuietMinuteBrings()
    {
        var fleet = MakeFleet(Server("a", max: 2, key: "k"));
        Rest("k", 10);
        _clock.AdvanceSeconds(10);
        using var held = await Acquire(fleet);
        var waiting = Acquire(fleet);
        await InLine(fleet, 1);
        Assert.False(waiting.IsCompleted);
        _clock.AdvanceSeconds(60); // nothing is released
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Status(fleet, "a").InFlight);
    }

    [Fact]
    public async Task ASubagentThatIsToldToSlowDownEasesTheServerOffToo()
    {
        // No hold on the route (a provider whose client keeps none): the failed lease says it.
        var fleet = MakeFleet(Server("a", max: 8));
        var leases = new List<FleetLease>();
        for (var i = 0; i < 3; i++) leases.Add(await Acquire(fleet));
        leases[0].Fail(LlmException.Throttled(429, null, "slow down"));
        leases[1].Fail(LlmException.Http(429, "slow down"));
        leases[2].Fail(LlmException.Throttled(503, TimeSpan.FromSeconds(5), "busy"));
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);
        foreach (var lease in leases) lease.Dispose();

        // A server that is down isn't asking for fewer.
        var other = MakeFleet(Server("b", max: 8));
        var down = await Acquire(other);
        down.Fail(LlmException.Connection("refused"));
        down.Dispose();
        Assert.Equal(8, Status(other, "b").CurrentLimit);
    }

    [Fact]
    public async Task AHoldAndTheLeaseItFailsAreOneSlowDown()
    {
        var fleet = MakeFleet(Server("a", max: 8, key: "k"));
        var lease = await Acquire(fleet);
        Rest("k", 30);
        lease.Fail(LlmException.Throttled(429, TimeSpan.FromSeconds(30), "slow down"));
        lease.Dispose();
        Assert.Equal(4, Status(fleet, "a").CurrentLimit);
    }

    /// <summary>A chat's own model is no configured server: the chat's own request may hear "slow down" before any of its
    /// subagents comes along. It rests, and then gets half, like a configured one.</summary>
    [Fact]
    public async Task AChatsOwnModelThatWasToldToSlowDownFirstIsEasedOffToo()
    {
        var fleet = MakeFleet();
        var home = Server("spark", primary: true, max: 4, key: "k");
        Rest("k", 30); // the chat's own request heard it
        Task<FleetLease> Ask() => fleet.AcquireAsync(new FleetRequest { Home = home, Owner = "chat" }, default);
        var first = Ask();
        await InLine(fleet, 1);
        Assert.False(first.IsCompleted, "it rests");
        _clock.Advance(TimeSpan.FromSeconds(31));
        var one = await first.WaitAsync(TimeSpan.FromSeconds(5));
        var two = await Ask().WaitAsync(TimeSpan.FromSeconds(5));
        var third = Ask();
        await InLine(fleet, 1);
        Assert.False(third.IsCompleted, "half of its 4 at a time after the rest");
        Assert.Equal(2, Status(fleet, "spark").CurrentLimit);
        one.Dispose();
        using var three = await third.WaitAsync(TimeSpan.FromSeconds(5));
        two.Dispose();
    }

    [Fact]
    public void AServerThatRestsAlreadyWhenItIsAddedStartsWithHalf()
    {
        Rest("k", 30);
        var fleet = MakeFleet(Server("a", max: 4, key: "k"));
        Assert.Equal(2, Status(fleet, "a").CurrentLimit);
        // Settings that change something else keep it that way.
        fleet.Configure([Server("a", max: 4, key: "k"), Server("b")]);
        Assert.Equal(2, Status(fleet, "a").CurrentLimit);
        Assert.Equal(2, Status(fleet, "b").CurrentLimit);
    }

    // MARK: Sharing between chats

    [Fact]
    public async Task AFreedSlotGoesToTheChatWithTheFewestAtWork()
    {
        var fleet = MakeFleet(Server("only", primary: true, max: 2));
        var order = new List<string>();
        var one = await Acquire(fleet, owner: "A");
        var two = await Acquire(fleet, owner: "A");
        Task<FleetLease> Start(string name, string owner) => Task.Run(async () =>
        {
            var lease = await Acquire(fleet, owner: owner);
            lock (order) order.Add(name);
            return lease;
        });
        // Chat A has two more to start; chat B comes last with its only one.
        var a3 = Start("a3", "A");
        await InLine(fleet, 1);
        var a4 = Start("a4", "A");
        await InLine(fleet, 2);
        var b1 = Start("b1", "B");
        await InLine(fleet, 3);

        one.Dispose();
        var b = await b1.WaitAsync(TimeSpan.FromSeconds(5));
        lock (order) Assert.Equal(["b1"], order);
        two.Dispose();
        var third = await a3.WaitAsync(TimeSpan.FromSeconds(5));
        lock (order) Assert.Equal(["b1", "a3"], order);
        third.Dispose();
        var fourth = await a4.WaitAsync(TimeSpan.FromSeconds(5));
        lock (order) Assert.Equal(["b1", "a3", "a4"], order);
        fourth.Dispose();
        b.Dispose();
    }

    [Fact]
    public async Task ChatsWithTheSameNumberAtWorkAreServedInOrder()
    {
        var fleet = MakeFleet(Server("only", primary: true, max: 1));
        var order = new List<string>();
        var held = await Acquire(fleet, owner: "X");
        var tasks = new List<Task>();
        var index = 0;
        foreach (var name in new[] { "C", "A", "B" })
        {
            tasks.Add(Task.Run(async () =>
            {
                using var lease = await Acquire(fleet, owner: name);
                lock (order) order.Add(name);
            }));
            await InLine(fleet, ++index);
        }
        held.Dispose();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["C", "A", "B"], order);
    }

    [Fact]
    public async Task WhatAChatHasAtWorkIsCountedPerServer()
    {
        // Chat A is at work on b only, chat B on a only. The slot that comes free on a goes to A, though B asked first.
        var fleet = MakeFleet(Server("a", max: 2), Server("b", max: 1));
        var elsewhere = await Acquire(fleet, preferred: "b", owner: "A");
        var first = await Acquire(fleet, preferred: "a", owner: "B");
        var second = await Acquire(fleet, preferred: "a", owner: "B");
        var forB = Acquire(fleet, owner: "B");
        await InLine(fleet, 1);
        var forA = Acquire(fleet, owner: "A");
        await InLine(fleet, 2);
        first.Dispose();
        var lease = await forA.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("a", lease.Label);
        Assert.False(forB.IsCompleted);
        foreach (var one in new[] { elsewhere, second, lease }) one.Dispose();
        using var last = await forB.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ManyChatsAndRestsLeaveNobodyBehind()
    {
        // Real time here: forty tasks of four chats, some stopped, on a server that says "slow down" twice meanwhile. Every one
        // of them ends, the limit holds, and no slot is lost.
        var cooldown = new RouteCooldown();
        var fleet = new AgentFleet(cooldown: cooldown) { Nap = TimeSpan.FromMilliseconds(10) };
        fleet.Configure([Server("a", max: 3, key: "k"), Server("b", max: 1)]);
        var served = 0;
        var busiest = 0;
        var tasks = new List<Task>();
        var stops = new List<CancellationTokenSource>();
        for (var i = 0; i < 40; i++)
        {
            var stop = new CancellationTokenSource();
            stops.Add(stop);
            var owner = $"chat {i % 4}";
            tasks.Add(Task.Run(async () =>
            {
                FleetLease lease;
                try
                {
                    lease = await Acquire(fleet, owner: owner, cancellationToken: stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                var now = fleet.Snapshot().Single(s => s.Id == "a").InFlight;
                lock (stops) busiest = Math.Max(busiest, now);
                await Task.Delay(3);
                Interlocked.Increment(ref served);
                lease.Dispose();
            }));
            if (i % 10 == 9) stop.Cancel();
        }
        for (var round = 0; round < 2; round++)
        {
            await Task.Delay(15);
            cooldown.HoldFor("k", TimeSpan.FromMilliseconds(30), 429, "slow down");
        }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(served >= 36, $"all but the four that were stopped: {served}");
        Assert.True(busiest <= 3, $"at most 3 at once on a: {busiest}");
        Assert.Equal(0, fleet.Waiting);
        Assert.All(fleet.Snapshot(), s => Assert.Equal(0, s.InFlight));
        foreach (var stop in stops) stop.Dispose();
    }
}
