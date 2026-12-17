using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Chat names end to end, against the fake model server: named from the first reply, kept up with the chat, never over
/// a title the user typed (across a restart too), the setting and the shield honoured, and never a request beside the chat's
/// own work (ported from Vision for macOS's ChatNamingHostTests).</summary>
public sealed class ChatNamingHostTests : IDisposable
{
    private const string Reply = "Here is a long enough reply about the parser and what changed in it.";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-naming-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public ChatNamingHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text(Reply));
        _server.NamingScript = _ => new FakeReply.Text("Parser Refactor Plan");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    private string Settings => Path.Combine(_dir, "settings.json");
    private string LogDir => Path.Combine(_dir, "log");

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private AppConfig MakeConfig()
    {
        var config = new AppConfig(Settings);
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.MemoryEnabled = false;
        config.GitSyncEnabled = false;
        return config;
    }

    /// <summary>A host over the test's folder; a second one over the same folder is a restart.</summary>
    private AgentHost MakeHost(AppConfig? config = null) =>
        new(config ?? MakeConfig(), new ConversationLog(LogDir), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(20) },
            NamingIdleDelay = TimeSpan.FromMilliseconds(20),
        };

    private void Run(Func<AgentHost, Task> body) => UiThread.Run(async () =>
    {
        var host = MakeHost();
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static int Replies(SessionVM vm) => vm.Entries.OfType<MessageEntryVM>().Count(m => m.Role == MessageRole.Assistant);

    /// <summary>Send a message and wait for its reply.</summary>
    private static async Task Ask(AgentHost host, SessionVM vm, string text)
    {
        var before = Replies(vm);
        host.Send(text, vm.Id);
        await WaitUntil($"a reply to “{text}”", () => Replies(vm) > before && !vm.Running);
    }

    /// <summary>Long enough for a naming request that was going to happen to have happened.</summary>
    private static Task Settle() => Task.Delay(300);

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    [Fact]
    public void TheFirstReplyNamesTheChatAndTheNameIsKeptAsTheHarnesss() => Run(async host =>
    {
        var vm = host.NewSession(null);
        Assert.Equal(TitleSource.Auto, vm.TitleSource);
        await Ask(host, vm, "can you look at the parser\nit is slow");
        await WaitUntil("the model's name", () => vm.Title == "Parser Refactor Plan");
        Assert.Equal(TitleSource.Auto, vm.TitleSource);
        Assert.NotNull(vm.TitleCheckedAt);
        var request = _server.NamingSeen.First();
        Assert.StartsWith(ChatNaming.NamePromptStart, request.System, StringComparison.Ordinal);
        Assert.Contains("can you look at the parser", request.LastUser, StringComparison.Ordinal);
        Assert.Contains(Reply, request.LastUser, StringComparison.Ordinal);
        // The scripted conversation never saw it.
        Assert.DoesNotContain(_server.Seen, FakeModelServer.IsNaming);

        var stored = new ConversationLog(LogDir).Row(vm.Id)!;
        Assert.Equal("Parser Refactor Plan", stored.Title);
        Assert.Equal("auto", stored.TitleSource);
        Assert.NotNull(stored.TitleCheckedAt);
    });

    [Fact]
    public void KeepLeavesTheTitleAndANewFocusRenamesIt() => Run(async host =>
    {
        host.NamingRule = new ChatNamingRule(1, TimeSpan.Zero);
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the first name", () => vm.Title == "Parser Refactor Plan");
        var firstCheck = vm.TitleCheckedAt!.Value;

        _server.NamingScript = _ => new FakeReply.Text("KEEP");
        await Task.Delay(20); // so the next look is later on the clock
        await Ask(host, vm, "and its error messages");
        await WaitUntil("the second look", () => (vm.TitleCheckedAt ?? firstCheck) > firstCheck);
        Assert.Equal("Parser Refactor Plan", vm.Title); // KEEP keeps it
        var request = _server.NamingSeen.Last();
        Assert.StartsWith(ChatNaming.KeepPromptStart, request.System, StringComparison.Ordinal);
        Assert.Contains("Current title: Parser Refactor Plan", request.LastUser, StringComparison.Ordinal);
        Assert.Contains("and its error messages", request.LastUser, StringComparison.Ordinal);

        _server.NamingScript = _ => new FakeReply.Text("Release Notes Draft");
        await Ask(host, vm, "now write the release notes");
        await WaitUntil("the new name", () => vm.Title == "Release Notes Draft");
        Assert.Equal(TitleSource.Auto, vm.TitleSource);
    });

    [Fact]
    public void ABadAnswerLeavesTheTitle() => Run(async host =>
    {
        _server.NamingScript = _ => new FakeReply.Text("Sure!\nHere are some ideas");
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the look", () => vm.TitleCheckedAt is not null);
        Assert.Equal("look at the parser", vm.Title); // the working title stands
        Assert.Null(host.Banner); // only Rename with AI says it couldn't
    });

    [Fact]
    public void AFailedRequestChangesNothingButIsNotRepeatedEveryTurn() => Run(async host =>
    {
        _server.NamingScript = _ => new FakeReply.Http(500, """{"error":{"message":"overloaded"}}""");
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the look", () => vm.TitleCheckedAt is not null);
        Assert.Equal("look at the parser", vm.Title);
        var asked = _server.NamingSeen.Count;

        // Looked at (and failed) just now: the next ordinary turn isn't asked about yet.
        await Ask(host, vm, "and the lexer");
        await Settle();
        Assert.Equal(asked, _server.NamingSeen.Count);
        Assert.DoesNotContain(vm.Entries.OfType<MessageEntryVM>(), m => m.Role == MessageRole.Error);
    });

    [Fact]
    public void AManualRenameSurvivesARestartAndLaterTurns() => UiThread.Run(async () =>
    {
        var config = MakeConfig();
        var host = MakeHost(config);
        var vm = host.NewSession(null);
        host.RenameSession(vm.Id, "My Own Name");
        Assert.Equal(TitleSource.User, vm.TitleSource);
        await Ask(host, vm, "look at the parser");
        await Settle();
        Assert.Equal("My Own Name", vm.Title);
        Assert.Empty(_server.NamingSeen);

        host.StopAll();
        await Task.Delay(50);
        var again = MakeHost(config); // a restart: the same chat files, nothing in memory
        again.NamingRule = new ChatNamingRule(1, TimeSpan.Zero);
        try
        {
            var reopened = again.Session(vm.Id)!;
            Assert.Equal(TitleSource.User, reopened.TitleSource);
            await Ask(again, reopened, "now the lexer");
            await Ask(again, reopened, "and the tests");
            await Settle();
            Assert.Equal("My Own Name", reopened.Title);
            Assert.Empty(_server.NamingSeen); // a title the user typed is never asked about
        }
        finally
        {
            again.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AnOldChatsTypedTitleIsLeftAloneAndItsWorkingTitleIsNamed() => UiThread.Run(async () =>
    {
        // Chat files from before titles' sources were kept.
        Directory.CreateDirectory(LogDir);
        const string rows = """[{"seq":0,"kind":"user","text":"look at the parser","isError":false,"at":"2026-11-01T10:00:00+00:00"},{"seq":1,"kind":"assistant","text":"Sure.","isError":false,"at":"2026-11-01T10:00:05+00:00"}]""";
        File.WriteAllText(Path.Combine(LogDir, "typed.json"),
            $$"""{"session":{"id":"typed","title":"Q3 Parser Work","updatedAt":"2026-11-01T10:00:10+00:00"},"items":{{rows}}}""");
        File.WriteAllText(Path.Combine(LogDir, "prefix.json"),
            $$"""{"session":{"id":"prefix","title":"look at the parser","updatedAt":"2026-11-01T09:00:00+00:00"},"items":{{rows}}}""");
        var host = MakeHost();
        try
        {
            var typed = host.Session("typed")!;
            var prefix = host.Session("prefix")!;
            Assert.Null(typed.TitleSource); // an old file says nothing
            Assert.Equal(TitleSource.User, host.TitleSourceOf(typed));
            Assert.Equal(TitleSource.Auto, host.TitleSourceOf(prefix));

            await Ask(host, typed, "and the lexer");
            await Ask(host, prefix, "and the lexer");
            await WaitUntil("the working title named", () => prefix.Title == "Parser Refactor Plan");
            await Settle();
            Assert.Equal("Q3 Parser Work", typed.Title);
            Assert.Equal("user", new ConversationLog(LogDir).Row("typed")!.TitleSource); // worked out once, then kept
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void OffNamesNothingButRenameWithAIStillDoes() => Run(async host =>
    {
        host.Config.ChatNamingMode = ChatNamingMode.Off;
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await Settle();
        Assert.Equal("look at the parser", vm.Title);
        Assert.Empty(_server.NamingSeen);

        host.RenameSession(vm.Id, "Typed");
        host.RenameWithAI(vm.Id);
        await WaitUntil("the AI's name", () => vm.Title == "Parser Refactor Plan");
        Assert.Equal(TitleSource.Auto, vm.TitleSource); // Rename with AI hands the title back to the harness
        // Rename with AI always asks for a title.
        Assert.StartsWith(ChatNaming.NamePromptStart, _server.NamingSeen.Single().System, StringComparison.Ordinal);

        host.Config.SaveNow();
        Assert.Contains("\"chatNaming\": \"off\"", File.ReadAllText(Settings), StringComparison.Ordinal);
        Assert.Equal(ChatNamingMode.Off, new AppConfig(Settings).ChatNamingMode);
    });

    [Fact]
    public void NoNamingRequestWhileTheChatsTurnRuns() => Run(async host =>
    {
        host.Config.ChatNamingMode = ChatNamingMode.Off;
        _server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(500), Reply));
        var vm = host.NewSession(null);
        host.Send("look at the parser", vm.Id);
        await WaitUntil("the turn running", () => vm.Running);
        host.RenameWithAI(vm.Id);
        while (vm.Running)
        {
            Assert.Empty(_server.NamingSeen); // nothing beside the chat's own turn
            await Task.Delay(10);
        }
        await WaitUntil("the name after the turn", () => vm.Title == "Parser Refactor Plan");
        Assert.Single(_server.NamingSeen); // one request per chat at a time
    });

    [Fact]
    public void AMaskedRouteSeesTheNamingRequestMaskedToo() => Run(async host =>
    {
        host.Config.Privacy = host.Config.Privacy with { Mask = true };
        var vm = host.NewSession(null);
        await Ask(host, vm, "Please email ann@example.com about the parser");
        await WaitUntil("the name", () => vm.Title == "Parser Refactor Plan");
        var request = _server.NamingSeen.First();
        // The naming request goes through the same shield as the chat's turns.
        Assert.DoesNotContain(request.Messages, m => (m.Content ?? "").Contains("ann@example.com", StringComparison.Ordinal));
        Assert.Contains("⟦EMAIL_1⟧", request.LastUser, StringComparison.Ordinal);
    });

    [Fact]
    public void ARenameWhileRenameWithAIIsAskingStands() => Run(async host =>
    {
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the first name", () => vm.Title == "Parser Refactor Plan");
        var asked = _server.NamingSeen.Count;

        _server.NamingScript = _ => new FakeReply.Slow(TimeSpan.FromMilliseconds(400), "Lexer Cleanup Work");
        host.RenameWithAI(vm.Id);
        await WaitUntil("the request at the model", () => _server.NamingSeen.Count > asked);
        host.RenameSession(vm.Id, "Mine Now");
        await Task.Delay(700);
        Assert.Equal("Mine Now", vm.Title); // the title the user typed while the model thought stands
        Assert.Equal(TitleSource.User, vm.TitleSource);
    });

    [Fact]
    public void ARouteMadeMaskedSinceTheLastTurnIsMaskedForNaming() => Run(async host =>
    {
        host.Config.ChatNamingMode = ChatNamingMode.Off;
        host.Config.Privacy = host.Config.Privacy with { Mask = true };
        var route = host.Config.ActiveProvider!;
        route.IsPrivate = true;
        host.Config.Activate(route);
        var vm = host.NewSession(null);
        await Ask(host, vm, "Please email ann@example.com about the parser");
        Assert.Contains("ann@example.com", _server.Seen.Last().LastUser, StringComparison.Ordinal); // a private route sees it as it is

        // The route is no longer private: what goes to it is masked from now on, naming included.
        route.IsPrivate = false;
        host.Config.Activate(route);
        host.RenameWithAI(vm.Id);
        await WaitUntil("the name", () => vm.Title == "Parser Refactor Plan");
        Assert.DoesNotContain(_server.NamingSeen.Single().Messages,
            m => (m.Content ?? "").Contains("ann@example.com", StringComparison.Ordinal));
    });

    [Fact]
    public void ANamingRequestWaitsForTheChatToSettle() => Run(async host =>
    {
        host.NamingIdleDelay = TimeSpan.FromMilliseconds(600);
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        // The next message comes before the chat has been idle long enough: nothing is asked beside it.
        await Ask(host, vm, "and the lexer");
        Assert.Empty(_server.NamingSeen); // a chat that carries on at once isn't asked about yet
        await WaitUntil("the name once the chat settles", () => vm.Title == "Parser Refactor Plan");
        Assert.Single(_server.NamingSeen);
    });

    [Fact]
    public void ARequestCutOffByTheNextTurnBacksOff() => Run(async host =>
    {
        var clock = new ManualClock(DateTimeOffset.Now);
        host.NamingClock = clock;
        host.NamingRule = new ChatNamingRule(1, TimeSpan.Zero);
        var held = new TaskCompletionSource(); // the model never answers this one
        _server.NamingScript = _ => new FakeReply.Gated(held.Task, "Lexer Cleanup Work");
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        // At the model: the fake server holds it (asking is noted just before the request is sent).
        await WaitUntil("the request at the model", () => host.NamingAsking(vm.Id) && _server.NamingSeen.Count == 1);

        // The user carries on while the model is still thinking about the name: the request is cut off...
        await Ask(host, vm, "and the lexer");
        Assert.False(host.NamingPending(vm.Id));
        await Ask(host, vm, "and the tests");
        await Settle();
        Assert.Single(_server.NamingSeen); // ...and the chat isn't asked again on every turn for a while
        Assert.Equal("look at the parser", vm.Title);

        // Once the back-off is over, the next finished turn asks again (what the chat did meanwhile still counts).
        clock.Now += host.NamingCancelBackoff + TimeSpan.FromSeconds(1);
        _server.NamingScript = _ => new FakeReply.Text("Parser Refactor Plan");
        await Ask(host, vm, "one more");
        await WaitUntil("the name", () => vm.Title == "Parser Refactor Plan");
        var last = _server.NamingSeen.Last();
        Assert.Contains("one more", last.LastUser, StringComparison.Ordinal);
    });

    [Fact]
    public void RenameWithAIAsksAtOnceDuringABackOff() => Run(async host =>
    {
        host.NamingRule = new ChatNamingRule(1, TimeSpan.Zero);
        var held = new TaskCompletionSource();
        _server.NamingScript = _ => new FakeReply.Gated(held.Task, "Lexer Cleanup Work");
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the request at the model", () => host.NamingAsking(vm.Id) && _server.NamingSeen.Count == 1);
        await Ask(host, vm, "and the lexer"); // cut off: backing off now
        Assert.False(host.NamingPending(vm.Id)); // the turn that cut it off asked nothing

        _server.NamingScript = _ => new FakeReply.Text("Parser Refactor Plan");
        host.RenameWithAI(vm.Id);
        await WaitUntil("the name", () => vm.Title == "Parser Refactor Plan");
    });

    [Fact]
    public void FixedTitlesStay() => Run(async host =>
    {
        host.NamingRule = new ChatNamingRule(1, TimeSpan.Zero);
        var vm = host.NewSession(null);
        host.RenameSession(vm.Id, "🚀 Write parser tests", TitleSource.Fixed);
        await Ask(host, vm, "look at the parser");
        await Settle();
        Assert.Equal("🚀 Write parser tests", vm.Title);
        Assert.Empty(_server.NamingSeen);
        Assert.Equal("fixed", host.Log.Row(vm.Id)!.TitleSource);
    });

    // MARK: Windows

    [Fact]
    public void AShortFirstReplyNamesNothingYet() => Run(async host =>
    {
        _server.Reset((_, _) => new FakeReply.Text("Done."));
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await Settle();
        Assert.Empty(_server.NamingSeen); // "Done." names nothing
        Assert.Equal("look at the parser", vm.Title);
        Assert.Null(vm.TitleCheckedAt);

        // A later turn with something to say names it.
        _server.Reset((_, _) => new FakeReply.Text(Reply));
        await Ask(host, vm, "and why is it slow?");
        await WaitUntil("the name", () => vm.Title == "Parser Refactor Plan");
    });

    [Fact]
    public void ATurnThatChangesAFileAsksAgainAtOnce() => Run(async host =>
    {
        var project = Project("main");
        host.AdoptProject(project);
        var vm = host.NewSession(project);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the first name", () => vm.Title == "Parser Refactor Plan");
        var asked = _server.NamingSeen.Count;

        // Every three turns and ten minutes otherwise, but a turn that changed files asks straight away.
        _server.Reset((request, _) => request.Fresh
            ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "RELEASE.md", content = "# 1.0\n" }))
            : new FakeReply.Text("Wrote the release notes."));
        _server.NamingScript = _ => new FakeReply.Text("Release Notes Draft");
        await Ask(host, vm, "write the release notes");
        Assert.True(File.Exists(Path.Combine(project, "RELEASE.md")));
        await WaitUntil("the new name", () => vm.Title == "Release Notes Draft");
        var request = _server.NamingSeen[asked];
        Assert.Contains("Current title: Parser Refactor Plan", request.LastUser, StringComparison.Ordinal);
        Assert.Contains("Files changed: RELEASE.md", request.LastUser, StringComparison.Ordinal);
    });

    [Fact]
    public void ASensitiveChatsTextGoesOnlyWhereItsTurnsMay() => Run(async host =>
    {
        host.Config.Privacy = host.Config.Privacy with { Mask = false };
        var vm = host.NewSession(null);
        host.SetChatSensitive(vm, true);
        Assert.NotNull(host.SensitiveRefusal(vm));
        host.RenameWithAI(vm.Id);
        await WaitUntil("the answer", () => host.Banner is not null);
        Assert.StartsWith($"Couldn't name “{vm.Title}”: This chat is Sensitive.", host.Banner, StringComparison.Ordinal);
        Assert.Empty(_server.NamingSeen);
    });

    [Fact]
    public void RenameWithAIOnAChatWithNoModelSaysSo() => Run(async host =>
    {
        var vm = host.NewSession(null);
        vm.PinnedRoute = "Gone|nothing"; // another app started it on a route that has since been removed
        host.RenameWithAI(vm.Id);
        await WaitUntil("the answer", () => host.Banner is not null);
        Assert.Equal("Couldn't name “New chat”: it has no model to ask.", host.Banner);
        Assert.Empty(_server.NamingSeen);
    });

    [Fact]
    public void RenameWithAIWithNoTitleBackSaysSo() => Run(async host =>
    {
        _server.NamingScript = _ => new FakeReply.Text("Sorry, I can't help with that.");
        var vm = host.NewSession(null);
        host.RenameSession(vm.Id, "Typed");
        host.RenameWithAI(vm.Id);
        await WaitUntil("the answer", () => host.Banner is not null);
        Assert.Equal("Couldn't name “Typed”: the model didn't answer with a title.", host.Banner);
        Assert.Equal("Typed", vm.Title);
        Assert.Equal(TitleSource.User, vm.TitleSource);
    });

    [Fact]
    public void TheSettingChangedWhileARequestWaitedIsHonoured() => Run(async host =>
    {
        host.NamingIdleDelay = TimeSpan.FromMilliseconds(400);
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        Assert.True(host.NamingPending(vm.Id)); // waiting for the chat to settle
        host.Config.ChatNamingMode = ChatNamingMode.Off;
        await WaitUntil("the request gone", () => !host.NamingPending(vm.Id));
        Assert.Empty(_server.NamingSeen);
        Assert.Equal("look at the parser", vm.Title);
    });

    [Fact]
    public void CompactingStopsARequestAtTheModel() => Run(async host =>
    {
        var held = new TaskCompletionSource(); // the model never answers this one
        _server.NamingScript = _ => new FakeReply.Gated(held.Task, "Lexer Cleanup Work");
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the request at the model", () => host.NamingAsking(vm.Id) && _server.NamingSeen.Count == 1);

        // /compact is the chat's own work, like a turn, /skill new or a task: the request at the model goes at once.
        host.Send("/compact", vm.Id);
        Assert.False(host.NamingAsking(vm.Id));
        Assert.False(host.NamingPending(vm.Id));
        await WaitUntil("the compaction over", () => !vm.Running);
        await Settle();
        Assert.Equal("look at the parser", vm.Title);
        Assert.Single(_server.NamingSeen);
    });

    [Fact]
    public void DeletingAChatStopsItsRequest() => Run(async host =>
    {
        var held = new TaskCompletionSource();
        _server.NamingScript = _ => new FakeReply.Gated(held.Task, "Lexer Cleanup Work");
        var vm = host.NewSession(null);
        await Ask(host, vm, "look at the parser");
        await WaitUntil("the request at the model", () => host.NamingAsking(vm.Id));
        host.DeleteSession(vm.Id);
        Assert.False(host.NamingPending(vm.Id));
        Assert.False(host.NamingAsking(vm.Id));
    });

    [Fact]
    public void TheSettingDefaultsToKeepingUpAndIsWrittenOnlyWhenChanged() => UiThread.Run(() =>
    {
        var config = new AppConfig(Settings);
        Assert.Equal(ChatNamingMode.KeepUp, config.ChatNamingMode);
        config.SaveNow();
        Assert.DoesNotContain("chatNaming", File.ReadAllText(Settings), StringComparison.Ordinal);

        config.ChatNamingMode = ChatNamingMode.FirstReply;
        config.SaveNow();
        Assert.Contains("\"chatNaming\": \"firstReply\"", File.ReadAllText(Settings), StringComparison.Ordinal);
        Assert.Equal(ChatNamingMode.FirstReply, new AppConfig(Settings).ChatNamingMode);

        // A value this build doesn't know (a newer one's) reads as the default.
        File.WriteAllText(Settings, """{"chatNaming":"sometimes"}""");
        Assert.Equal(ChatNamingMode.KeepUp, new AppConfig(Settings).ChatNamingMode);
        return Task.CompletedTask;
    });
}
