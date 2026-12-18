using System.IO;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Infrastructure.Speech;
using Vision.App.Model;
using Vision.App.Model.Voice;
using Vision.App.Views.Tray;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Everything that starts or stops agents from outside the window — vision:// links, the tray's Stop all, the launcher with
/// its Active Agents rows, task lists, footer and mic — driven against a window of the test's own and no icon in the notification
/// area. Vision for macOS's AgentLaunchTests and its launcher's rules. One class, so the launcher's static mic provider is only
/// ever changed by one test at a time.</summary>
public sealed class TrayLauncherTests : RunControlHarness
{
    /// <summary>The main window, as the tray sees it: what it was asked to do.</summary>
    private sealed class FakeWindow : ITrayWindow
    {
        public Dispatcher Dispatcher { get; } = Dispatcher.CurrentDispatcher;
        public List<string> Calls { get; } = [];
        public void BringToFront() => Calls.Add("front");
        public void ShowActivity() => Calls.Add("activity");
        public void ShowActiveAgents() => Calls.Add("agents");
        public void QuitVision() => Calls.Add("quit");
    }

    /// <summary>A mic the test speaks into.</summary>
    private sealed class FakeDictation : ILauncherDictation
    {
        private Action<string>? _heard;
        public bool IsListening { get; private set; }
        public int Stops { get; private set; }
        public event Action? ListeningChanged;
        public event Action<string>? Failed;

        public void Start(Action<string> heard)
        {
            _heard = heard;
            IsListening = true;
            ListeningChanged?.Invoke();
        }

        public void Stop()
        {
            Stops++;
            IsListening = false;
            _heard = null;
            ListeningChanged?.Invoke();
        }

        public void Hear(string text) => _heard?.Invoke(text);
        public void Fail(string problem) => Failed?.Invoke(problem);
    }

    private sealed record Rig(AgentHost Host, AppModel Model, FakeWindow Window, TrayController Tray, string Project);

    /// <summary>A host with a project open (and so recent), the app's model over it, and the tray over a window of the test's own.</summary>
    private void RunTray(Func<Rig, Task> body) => Run(async host =>
    {
        var project = Project();
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        model.OpenProject(project, activateSession: false);
        var window = new FakeWindow();
        var tray = new TrayController(model, window, withIcon: false)
        {
            // Nothing here may wait on a real dialog.
            ConfirmStopAll = _ => throw new InvalidOperationException("asked the tray's Stop all question"),
            ConfirmLinkStopAll = _ => throw new InvalidOperationException("asked a link's Stop all question"),
            ConfirmLinkStart = (_, _, _) => throw new InvalidOperationException("asked a link's start question"),
            Inform = (title, text) => throw new InvalidOperationException($"said {title}: {text}"),
        };
        try
        {
            await body(new Rig(host, model, window, tray, project));
        }
        finally
        {
            tray.Dispose();
        }
    });

    private static List<string> Prompts(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.User).Select(m => m.Text).ToList();

    // MARK: vision:// links

    [Fact]
    public void AnAgentsLinkOpensTheWindowWithActiveAgentsUnfolded() => RunTray(rig =>
    {
        rig.Model.Config.SidebarActiveAgentsCollapsed = true;
        rig.Tray.HandleLink("vision://agents");
        Assert.False(rig.Model.Config.SidebarActiveAgentsCollapsed);
        Assert.Equal(["agents"], rig.Window.Calls);
        rig.Tray.HandleLink("vision://status");
        Assert.Equal(["agents", "activity"], rig.Window.Calls);
        rig.Tray.HandleLink("vision://open");
        Assert.Equal("front", rig.Window.Calls[^1]);
        return Task.CompletedTask;
    });

    [Fact]
    public void ALinkThatCantRunSaysWhyAndShowsTheWindow() => RunTray(rig =>
    {
        rig.Tray.HandleLink("vision://delete?prompt=x");
        Assert.Equal("A vision:// link couldn't run: Vision doesn't know the link command “delete”.", rig.Host.Banner);
        Assert.Equal(["front"], rig.Window.Calls);
        return Task.CompletedTask;
    });

    /// <summary>A link that starts an agent asks first, showing the whole task and where it runs, and starts exactly that: nothing
    /// on Cancel; on yes, that task in that folder — even when the open project changed while the question waited.</summary>
    [Fact]
    public void ALinkAsksFirstAndStartsExactlyWhatItShowed() => RunTray(async rig =>
    {
        Server.Reset((_, _) => new FakeReply.Text("On it."));
        var other = Path.Combine(Dir, "other");
        Directory.CreateDirectory(other);
        AgentLaunchRequest? asked = null;
        AgentLaunchPlan? shown = null;
        rig.Tray.ConfirmLinkStart = (request, plan, _) =>
        {
            asked = request;
            shown = plan;
            return false;
        };
        var before = rig.Host.Sessions.Count;
        rig.Tray.HandleLink("vision://agent?prompt=fix%20the%20tests%0Athen%20lint");
        Assert.Equal("fix the tests\nthen lint", asked!.Prompt);
        Assert.Equal(new AgentLaunchPlan(rig.Project, AgentLaunchMode.Code, "fix the tests\nthen lint"), shown);
        Assert.Equal(before, rig.Host.Sessions.Count); // Cancel starts nothing
        var existing = rig.Host.Sessions.ToList();

        rig.Tray.ConfirmLinkStart = (_, _, _) =>
        {
            // The open project changes while the question waits.
            rig.Model.OpenProject(other, activateSession: false);
            return true;
        };
        rig.Tray.HandleLink("vision://agent?prompt=fix%20the%20tests%0Athen%20lint");
        var started = Assert.Single(rig.Host.Sessions, s => !existing.Contains(s));
        Assert.Equal(rig.Project, started.WorkspacePath);
        Assert.Equal($"Started ‘fix the tests’ on {Path.GetFileName(rig.Project)} in Vision.", rig.Tray.LastNotice);
        await WaitUntil("the task sent", () => Server.Seen.Any(r => r.LastUser == "fix the tests\nthen lint"));
        Assert.Equal(["fix the tests\nthen lint"], Prompts(started));
    });

    [Fact]
    public void ALinkThatComesWhileOneIsAskingIsIgnored() => RunTray(rig =>
    {
        var questions = 0;
        rig.Tray.ConfirmLinkStart = (_, _, _) =>
        {
            questions++;
            rig.Tray.HandleLink("vision://agent?prompt=something%20else");
            return false;
        };
        rig.Tray.HandleLink("vision://agent?prompt=first");
        Assert.Equal(1, questions);
        Assert.Equal("A vision:// link was ignored: Vision was still asking about the one before it.", rig.Host.Banner);
        return Task.CompletedTask;
    });

    [Fact]
    public void ALinkWithoutATaskOpensTheLauncherSetAsItSays() => RunTray(rig =>
    {
        rig.Tray.HandleLink(VisionLink.Build("goal", ("project", rig.Project)));
        var launcher = rig.Tray.Launcher!;
        Assert.True(launcher.IsFollowing);
        launcher.Dismiss();
        Assert.False(launcher.IsFollowing);
        return Task.CompletedTask;
    });

    // MARK: Stop all from outside the window

    [Fact]
    public void StopAllWithNothingWorkingSaysSoWithoutAsking() => RunTray(rig =>
    {
        string? said = null;
        rig.Tray.Inform = (_, text) => said = text;
        rig.Tray.HandleLink("vision://stop-all");
        Assert.Equal("Nothing was working in Vision.", said);
        said = null;
        rig.Tray.StopAllAsking();
        Assert.Equal("Nothing was working in Vision.", said);
        return Task.CompletedTask;
    });

    [Fact]
    public void StopAllAsksHowManyAndStopsOnlyOnYes() => RunTray(async rig =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(20), "Done."));
        var vm = Chat(rig.Host, select: false);
        rig.Host.Send("work", vm.Id);
        await WaitUntil("running", () => vm.Running);
        int? askedAbout = null;
        rig.Tray.ConfirmLinkStopAll = count =>
        {
            askedAbout = count;
            return false;
        };
        rig.Tray.HandleLink("vision://stop-all");
        Assert.Equal(1, askedAbout);
        Assert.True(vm.Running); // Cancel stops nothing
        rig.Tray.ConfirmStopAll = _ => true;
        rig.Tray.StopAllAsking();
        await WaitUntil("stopped", () => !vm.Running);
        Assert.Equal("Stopped the agent that was working.", rig.Tray.LastNotice);
    });

    // MARK: The launcher

    [Fact]
    public void TheLauncherListsWorkingAgentsWhileOpenAndNoneOnceStopped() => RunTray(async rig =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(20), "Done."));
        var launcher = new TrayLauncherWindow(rig.Model, rig.Tray);
        launcher.Prepare();
        Assert.Equal("ACTIVE AGENTS", launcher.AgentsHeader);
        Assert.Empty(launcher.AgentTitles);
        Assert.Equal("Task lists: 0 waiting · 0 done", launcher.QueueLine);

        var vm = Chat(rig.Host, select: false);
        vm.Title = "Fix the tests";
        rig.Host.Send("fix the tests", vm.Id);
        await WaitUntil("running", () => vm.Running);
        launcher.Refresh();
        Assert.Equal(["Fix the tests"], launcher.AgentTitles);
        Assert.Equal("ACTIVE AGENTS · 1", launcher.AgentsHeader);

        rig.Host.StopAll();
        await WaitUntil("stopped", () => !vm.Running);
        launcher.Refresh();
        Assert.Empty(launcher.AgentTitles);
        Assert.Equal("ACTIVE AGENTS", launcher.AgentsHeader);

        // Closed, it follows nothing.
        Assert.True(launcher.IsFollowing);
        launcher.Dismiss();
        Assert.False(launcher.IsFollowing);
        launcher.CloseForGood();
    });

    [Fact]
    public void TheLauncherStartsAnAgentInTheBackgroundAndSaysSo() => RunTray(async rig =>
    {
        Server.Reset((_, _) => new FakeReply.Text("On it."));
        var onScreen = Chat(rig.Host);
        var launcher = new TrayLauncherWindow(rig.Model, rig.Tray);
        launcher.Prepare();
        launcher.SelectMode(AgentLaunchMode.Code);
        launcher.Prompt = "  tidy the README  ";
        launcher.Launch(goal: false);
        Assert.Equal($"Started ‘tidy the README’ on {Path.GetFileName(rig.Project)} in Vision.", launcher.ResultText);
        Assert.Equal("", launcher.Prompt);
        // The chat on screen stays on screen.
        Assert.Equal(onScreen.Id, rig.Host.SelectedId);
        await WaitUntil("the task sent", () => Server.Seen.Any(r => r.LastUser == "tidy the README"));

        // Nothing typed, nothing starts; and a slash command is refused with why.
        var count = rig.Host.Sessions.Count;
        launcher.Launch(goal: true);
        Assert.Equal(count, rig.Host.Sessions.Count);
        await Task.Delay(550);
        launcher.Prompt = "/clear";
        launcher.Launch(goal: false);
        Assert.Equal("Only a plain task or /goal can be started from outside Vision.", launcher.ResultText);
        Assert.Equal(count, rig.Host.Sessions.Count);
        launcher.CloseForGood();
    });

    [Fact]
    public void SettingsOpensSettingsOverTheWindow() => RunTray(rig =>
    {
        var asked = 0;
        rig.Model.SettingsRequested += (_, _) => asked++;
        var launcher = new TrayLauncherWindow(rig.Model, rig.Tray);
        launcher.Prepare();
        launcher.OpenSettings();
        Assert.Equal(1, asked);
        Assert.Equal(["front"], rig.Window.Calls);
        Assert.False(launcher.IsFollowing);
        launcher.CloseForGood();
        return Task.CompletedTask;
    });

    /// <summary>The mic: what is heard goes after what was typed, each update replacing the last; a launch and closing the launcher
    /// stop it; a failure is said on the result line; with no dictation service there is no mic.</summary>
    [Fact]
    public void TheMicTypesAfterWhatWasTyped() => RunTray(rig =>
    {
        var previous = LauncherDictation.Provider;
        try
        {
            LauncherDictation.Provider = null;
            var plain = new TrayLauncherWindow(rig.Model, rig.Tray);
            plain.Prepare();
            Assert.False(plain.MicShown);
            plain.CloseForGood();

            var mic = new FakeDictation();
            LauncherDictation.Provider = mic;
            var launcher = new TrayLauncherWindow(rig.Model, rig.Tray);
            launcher.Prepare();
            Assert.True(launcher.MicShown);
            launcher.Prompt = "fix ";
            launcher.ToggleDictation();
            Assert.True(mic.IsListening);
            mic.Hear("the");
            Assert.Equal("fix the", launcher.Prompt);
            mic.Hear("the tests");
            Assert.Equal("fix the tests", launcher.Prompt);
            launcher.Launch(goal: false);
            Assert.Equal(1, mic.Stops);
            Assert.False(mic.IsListening);

            launcher.ToggleDictation();
            launcher.Dismiss();
            Assert.Equal(2, mic.Stops);

            launcher.Prepare();
            launcher.ToggleDictation();
            mic.Fail("The microphone went away.");
            Assert.Equal("The microphone went away.", launcher.ResultText);
            Assert.Equal(3, mic.Stops);
            launcher.CloseForGood();
        }
        finally
        {
            LauncherDictation.Provider = previous;
        }
        return Task.CompletedTask;
    });

    // MARK: The mic through voice input

    private sealed class ScriptedEngine : IDictationEngine
    {
        public bool IsOnDevice => true;
        public string LanguageTag => "en-US";
        public event Action<DictationEvent>? Event;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task CancelAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => default;
        public void Say(string text) => Event?.Invoke(DictationEvent.Final(1, text));
    }

    private sealed class Microphone : IDictationAudio
    {
        public bool HasMicrophone() => true;
        public void StartMeter(Action<double> onLevel) { }
        public void StopMeter() { }
        public event Action? DefaultMicrophoneChanged { add { } remove { } }
    }

    private sealed class Box : IDictationSink
    {
        public string Text = "";
        public void Show(string transcript) => Text = transcript;
        public void Finish(string transcript) => Text = transcript;
        public bool CanSubmit => false;
        public void Submit() { }
    }

    [Fact]
    public void TheLaunchersMicListensThroughVoiceInputAndNeverSends() => UiThread.Run(async () =>
    {
        var engines = new List<ScriptedEngine>();
        var controller = new DictationController(engines: (_, _) =>
        {
            var engine = new ScriptedEngine();
            engines.Add(engine);
            return engine;
        }, audio: new Microphone(), reader: new SpeechReader(listening: () => false), beep: () => { });
        var mic = new VoiceLauncherDictation(controller);
        var heard = new List<string>();
        var changes = 0;
        mic.ListeningChanged += () => changes++;

        // Dictating into the window's prompt: the launcher's takes the microphone over once that one has let go.
        var prompt = new Box();
        controller.Start(new DictationTarget.Into(prompt));
        await WaitUntil("the prompt's dictation", () => controller.Phase == DictationPhase.Listening);
        Assert.False(mic.IsListening); // the prompt's dictation isn't the launcher's
        mic.Start(heard.Add);
        Assert.True(mic.IsListening); // about to: waiting for the prompt's to let go
        await WaitUntil("the launcher's dictation", () => mic.IsListening && engines.Count == 2 && controller.Phase == DictationPhase.Listening);
        engines[1].Say("fix the tests");
        await WaitUntil("words", () => heard.Contains("fix the tests"));
        Assert.Equal("", prompt.Text); // nothing heard for the launcher lands in the prompt
        Assert.True(changes > 0);

        mic.Stop();
        await WaitUntil("idle", () => controller.Phase == DictationPhase.Idle);
        Assert.False(mic.IsListening);
    });

    // MARK: Links reach the running Vision

    [Fact]
    public void ASecondLaunchHandsItsLinkToTheFirstUnchanged() => UiThread.Run(async () =>
    {
        var id = $"Vision-Test-{Guid.NewGuid():N}";
        using var first = new SingleInstance(id);
        Assert.True(first.IsFirst);
        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Listen(args => received.TrySetResult(args));
        using var second = new SingleInstance(id);
        Assert.False(second.IsFirst);
        string[] link = [VisionLink.ArgumentFlag, "vision://agent?prompt=a%0Ab"];
        Assert.True(second.Forward(link, TimeSpan.FromSeconds(10)));
        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(link, got);
        Assert.Equal("vision://agent?prompt=a%0Ab", VisionLink.FromArguments(got));
    });
}
