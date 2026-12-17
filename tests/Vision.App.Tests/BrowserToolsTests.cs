using System.IO;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The browser_* tools in the app: Settings › General › Your browser (on by default, stored only when off), the
/// tools and the "Using the browser" block in a chat's request while it is on and there is a browser, from the next message
/// after it changes, each chat as a browser session of its own, the per-site question on the chat's card, and the labels.</summary>
public sealed class BrowserToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-browser-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public BrowserToolsTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Settings => Path.Combine(_dir, "settings.json");

    /// <summary>Stands in for Ludworks Browser: records each call and the chat it came from.</summary>
    private sealed class FakeBrowser(string url) : IBrowserBackend
    {
        private readonly Lock _lock = new();
        private readonly List<BrowserCall> _calls = [];

        public string Name => "the fake browser";
        public IReadOnlySet<string> Tools { get; } = BrowserCatalog.Names.Where(n => n != BrowserCatalog.Batch).ToHashSet();

        public IReadOnlyList<BrowserCall> Calls
        {
            get
            {
                lock (_lock) return [.. _calls];
            }
        }

        public Task<BrowserResult> CallAsync(BrowserCall call, CancellationToken cancellationToken)
        {
            lock (_lock) _calls.Add(call);
            return Task.FromResult(BrowserResult.Ok($"did {call.Tool}"));
        }

        public Task<string?> PageUrlAsync(BrowserChat chat, long? tab, CancellationToken cancellationToken) => Task.FromResult<string?>(url);
    }

    /// <param name="lookForIt">Leave the browser to the host: Ludworks Browser where it is installed (LWB_BROWSER).</param>
    private AgentHost MakeHost(IBrowserBackend? browser, bool on = true, bool lookForIt = false)
    {
        var config = new AppConfig(Settings);
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = on;
        var host = new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
        };
        if (!lookForIt) host.Browser = browser;
        return host;
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static bool HasBrowserTools(SeenRequest request) =>
        request.Tools.Contains(BrowserCatalog.Navigate) && request.Tools.Contains(BrowserCatalog.Batch);

    [Fact]
    public void TheSettingIsOnByDefaultAndOnlyANoIsWritten() => UiThread.Run(() =>
    {
        var config = new AppConfig(Settings);
        Assert.True(config.BrowserToolsEnabled);
        config.SaveNow();
        Assert.DoesNotContain("browserToolsEnabled", File.ReadAllText(Settings), StringComparison.OrdinalIgnoreCase);

        config.BrowserToolsEnabled = false;
        config.SaveNow();
        Assert.Contains("\"browserToolsEnabled\": false", File.ReadAllText(Settings), StringComparison.Ordinal);
        Assert.False(new AppConfig(Settings).BrowserToolsEnabled);

        var reloaded = new AppConfig(Settings) { BrowserToolsEnabled = true };
        reloaded.SaveNow();
        Assert.True(new AppConfig(Settings).BrowserToolsEnabled);
        Assert.DoesNotContain("browserToolsEnabled", File.ReadAllText(Settings), StringComparison.OrdinalIgnoreCase);
        return Task.CompletedTask;
    });

    [Fact]
    public void WithABrowserEveryChatGetsTheToolsAndHowToUseThemWhileTheSettingIsOn() => UiThread.Run(async () =>
    {
        var host = MakeHost(new FakeBrowser("https://example.com/"));
        try
        {
            var vm = host.NewSession(null);
            Assert.True(host.BrowserOn);
            host.Send("look something up", vm.Id);
            await WaitUntil("first reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.True(HasBrowserTools(_server.Seen[0]));
            Assert.Contains(BrowserRules.Ludworks, _server.Seen[0].System, StringComparison.Ordinal);

            // Switched off between messages: the next one has neither.
            host.Config.BrowserToolsEnabled = false;
            Assert.False(host.BrowserOn);
            host.Send("and now?", vm.Id);
            await WaitUntil("second reply", () => !vm.Running && _server.Seen.Count == 2);
            Assert.DoesNotContain(BrowserCatalog.Navigate, _server.Seen[1].Tools);
            Assert.DoesNotContain("--- Using the browser ---", _server.Seen[1].System, StringComparison.Ordinal);

            // And on again.
            host.Config.BrowserToolsEnabled = true;
            host.Send("once more", vm.Id);
            await WaitUntil("third reply", () => !vm.Running && _server.Seen.Count == 3);
            Assert.True(HasBrowserTools(_server.Seen[2]));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void WithoutABrowserThereAreNoBrowserTools() => UiThread.Run(async () =>
    {
        var host = MakeHost(browser: null);
        try
        {
            var vm = host.NewSession(null);
            Assert.False(host.BrowserOn);
            host.Send("look something up", vm.Id);
            await WaitUntil("reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.DoesNotContain(_server.Seen[0].Tools, name => name.StartsWith("browser_", StringComparison.Ordinal));
            Assert.DoesNotContain("--- Using the browser ---", _server.Seen[0].System, StringComparison.Ordinal);
            Assert.False(host.HasBrowserChat(vm.Id));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void ABrowserInstalledWhileVisionRunsReachesTheChatsAlreadyOpen() => UiThread.Run(async () =>
    {
        var profile = Environment.GetEnvironmentVariable("LWB_PROFILE");
        var program = Environment.GetEnvironmentVariable("LWB_BROWSER");
        var exe = Path.Combine(_dir, "Ludworks Browser.exe");
        Environment.SetEnvironmentVariable("LWB_PROFILE", Path.Combine(_dir, "lwb-profile"));
        Environment.SetEnvironmentVariable("LWB_BROWSER", exe);
        var host = MakeHost(browser: null, lookForIt: true);
        try
        {
            // Installed on this PC already: there is nothing to find later.
            if (LudworksBrowser.InstalledApp is not null) return;
            var vm = host.NewSession(null);
            host.Send("look something up", vm.Id);
            await WaitUntil("first reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.DoesNotContain(BrowserCatalog.Navigate, _server.Seen[0].Tools);

            // Installed between two messages: the same chat has the tools from the next one.
            File.WriteAllText(exe, "");
            host.Send("and now?", vm.Id);
            await WaitUntil("second reply", () => !vm.Running && _server.Seen.Count == 2);
            Assert.True(HasBrowserTools(_server.Seen[1]));
            Assert.Contains(BrowserRules.Ludworks, _server.Seen[1].System, StringComparison.Ordinal);
            Assert.IsType<LudworksBrowser>(host.Browser);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
            Environment.SetEnvironmentVariable("LWB_PROFILE", profile);
            Environment.SetEnvironmentVariable("LWB_BROWSER", program);
        }
    });

    [Fact]
    public void ActingOnASiteAsksOnTheChatsCardAndTheChatIsItsOwnBrowserSession() => UiThread.Run(async () =>
    {
        var browser = new FakeBrowser("https://github.com/ada");
        var host = MakeHost(browser);
        try
        {
            _server.Reset((_, n) => n switch
            {
                1 => new FakeReply.ToolCall(BrowserCatalog.Click, """{"ref":"e4"}"""),
                2 => new FakeReply.ToolCall(BrowserCatalog.Click, """{"ref":"e5"}"""),
                _ => new FakeReply.Text("Clicked twice."),
            });
            var vm = host.NewSession(null);
            vm.Title = "Star the repo";
            host.Send("star it", vm.Id);
            await WaitUntil("the permission card", () => vm.PendingGates.Count == 1);
            var gate = vm.PendingGates[0];
            Assert.Equal(BrowserCatalog.Click, gate.Name);
            Assert.Equal("Browser click", gate.ToolLabel);
            Assert.Equal(BrowserAccess.Question(BrowserCatalog.Click, "github.com", PermissionPreset.WorkspaceWrite), gate.Detail);
            host.AnswerGate(vm.Id, gate.Id, allow: true);
            await WaitUntil("the turn", () => !vm.Running && _server.Seen.Count == 3);
            // Allowed once, for the rest of the chat: the second click didn't ask.
            Assert.Equal(2, browser.Calls.Count);
            Assert.All(browser.Calls, call => Assert.Equal(vm.Id, call.Chat.Id));
            Assert.Equal("Star the repo", browser.Calls[0].Chat.Title);
            Assert.True(host.HasBrowserChat(vm.Id));

            // A rename reaches the browser's label for the chat.
            vm.Title = "Starred";
            Assert.Equal("Starred", browser.Calls[0].Chat.Title);

            // The chat's browser session goes with the chat.
            host.DeleteSession(vm.Id);
            Assert.False(host.HasBrowserChat(vm.Id));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void BrowserCallsReadAsWhatTheyDo()
    {
        Assert.Equal("Browse", Icons.ToolLabel(BrowserCatalog.Navigate));
        Assert.Equal("Browser sign-in", Icons.ToolLabel(BrowserCatalog.FillLogin));
        Assert.Equal("Browser batch", Icons.ToolLabel(BrowserCatalog.Batch));
        Assert.Equal("Run page script", Icons.ToolLabel(BrowserCatalog.Evaluate));
        foreach (var name in BrowserCatalog.Names)
        {
            Assert.NotEqual(name, Icons.ToolLabel(name));
            Assert.Equal(Icons.Globe, Icons.ForTool(name));
        }
        Assert.Equal("Fetch", Icons.ToolLabel("web_fetch"));
        Assert.Equal("browser_teleport", Icons.ToolLabel("browser_teleport"));
    }
}
