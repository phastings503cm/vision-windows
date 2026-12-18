using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using Vision.Core.Tests.Soak;
using Xunit.Abstractions;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SoakCollection
{
    public const string Name = "soak";
}

/// <summary>Stress and soak test of the app's real chat path: <see cref="AgentHost"/>, <see cref="SessionVM"/> and the engine on a
/// WPF dispatcher thread (as the window drives them, minus the views) against <see cref="SoakModelServer"/>, a real streaming
/// model server on 127.0.0.1. The Windows port of Vision for macOS's SoakTests.
///
/// Opt-in: skipped unless VISION_SOAK=1, so CI never runs it.
///
///     $env:VISION_SOAK=1; $env:VISION_SOAK_MINUTES=12; $env:VISION_SOAK_SESSIONS=20; $env:VISION_SOAK_OUT="$env:TEMP\soak"
///     dotnet test tests/Vision.App.Tests -c Release --filter "FullyQualifiedName~SoakTests" --logger "console;verbosity=detailed"
///     Get-Content -Wait "$env:TEMP\soak\soak-live.log"     # in another window
///
/// Knobs (environment): VISION_SOAK_MINUTES (default 12), VISION_SOAK_SESSIONS (20), VISION_SOAK_TPS (tokens a second per
/// stream, 150), VISION_SOAK_STALL (seconds a stalled stream hangs, 90), VISION_SOAK_TURNS (long-history turns, 300),
/// VISION_SOAK_OUT (the folder for soak-live.log and the CSV files; the temp folder) and VISION_SOAK_HOLD (seconds to keep the
/// process alive at the end of each test, for dotnet-counters, dotnet-dump or Process Explorer; 0). Every line the test prints
/// starts with "SOAK", so Select-String '^SOAK' gives the report; the test runner shows a test's output only once it has
/// finished, so watch soak-live.log instead.
///
/// Reading the numbers: the fake server runs in this process (its sockets, buffers and pool threads count toward memory,
/// handles and threads); "fds" are handles, "ptys" the console hosts this process started (one per ConPTY), "zombies" always
/// 0, and "disk written" every byte written through Windows I/O (chat logs, the prompt ledger, the tools' own files, pipes and
/// consoles). "mainLag" is how long an action posted to the UI thread at Input priority — where a click waits — took to run.
/// The data folder (VISION_HOME), chat logs, settings and secrets all live in a throwaway folder.</summary>
[Collection(SoakCollection.Name)]
public sealed partial class SoakTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-soak-{Guid.NewGuid():N}");
    private readonly string? _previousHome = Environment.GetEnvironmentVariable("VISION_HOME");
    private readonly bool _previousMemoryOnly = SecretStore.UseMemoryOnly;
    /// <summary>Every host a test made, shut down at its end (on its UI thread).</summary>
    private readonly List<AgentHost> _hosts = [];
    private SoakModelServer? _server;
    /// <summary>The test's UI thread, once it made a host.</summary>
    private Dispatcher? _ui;
    /// <summary>Set when the test's UI thread has cleaned up; still false in Dispose when the test ran out of time.</summary>
    private volatile bool _cleanedUp;

    public SoakTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
        // The prompt ledger, checkpoints, drafts and memory go under VISION_HOME: never the real %APPDATA%\Vision. Secrets stay in
        // memory (the Mac: MemorySecretStore). The soak runs alone (its collection is not parallel), so nothing else sees either.
        Environment.SetEnvironmentVariable("VISION_HOME", Path.Combine(_dir, "home"));
        SecretStore.UseMemoryOnly = true;
    }

    public void Dispose()
    {
        // A soak that failed part-way leaves no program behind.
        ProcessManager.Shared.StopAll();
        _server?.Stop();
        if (_ui is { } ui && !_cleanedUp)
        {
            // The test ran out of time and its hosts are still at work on its UI thread: that thread is shut down, and the data
            // folder and the secrets stay where the soak put them (its throwaway folder, memory). Put back now, what a host still
            // writes would land in the real %APPDATA%\Vision and Credential Manager.
            ui.BeginInvokeShutdown(DispatcherPriority.Send);
            SoakLiveLog.Shared.Append($"{SoakReport.Prefix}note: the test ran out of time; its folder {_dir} is left in place");
            return;
        }
        Environment.SetEnvironmentVariable("VISION_HOME", _previousHome);
        SecretStore.UseMemoryOnly = _previousMemoryOnly;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A program that was just ended may still hold its folder for a moment.
                Thread.Sleep(500);
            }
        }
    }

    // MARK: - Harness

    private string LogDir => Path.Combine(_dir, "log");

    /// <summary>A host on the soak server, as the app makes one: an OpenAI-compatible route named "soak", workspace-write
    /// permissions, no computer or browser tools; its log, task list, skills, vault and memory under the test's folder. Real
    /// sockets (no HttpHandlerForTesting) and real retry waits.</summary>
    private AgentHost MakeHost(int contextWindow)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "soak", _server!.BaseUrl, "soak-model") { ContextWindow = contextWindow });
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
        _ui ??= Dispatcher.CurrentDispatcher;
        var host = new AgentHost(config, new ConversationLog(LogDir), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")));
        _hosts.Add(host);
        return host;
    }

    /// <summary>A chat's folder: an empty soak/ folder and notes.txt, 400 lines of notes.</summary>
    private string Workspace(string name)
    {
        var folder = Path.Combine(_dir, "ws", name);
        Directory.CreateDirectory(Path.Combine(folder, "soak"));
        File.WriteAllText(Path.Combine(folder, "notes.txt"),
            string.Join("\n", Enumerable.Range(1, 400).Select(n => $"note line {n}: the quick brown fox jumps over the lazy dog")));
        return folder;
    }

    /// <summary>One report line: "SOAK " + the line, to the test's output and to soak-live.log.</summary>
    private void Say(string line)
    {
        var text = SoakReport.Prefix + line;
        SoakLiveLog.Shared.Append(text);
        try
        {
            _output.WriteLine(text);
        }
        catch (InvalidOperationException)
        {
            // No test running to take it (a line written after the test timed out): the live log has it.
        }
    }

    /// <summary>Answers every permission question "allow", as a person clicking through would, every 50 ms until cancelled.</summary>
    private static async Task AnswerGatesAsync(AgentHost host, Action answered, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            foreach (var vm in host.Sessions.ToList())
            {
                // Answering takes the gate off the list: go over a copy.
                foreach (var gate in vm.PendingGates.ToList())
                {
                    host.AnswerGate(vm.Id, gate.Id, allow: true);
                    answered();
                }
            }
            await Pause(50, cancel);
        }
    }

    /// <summary>Wait, ending early (without throwing) when cancelled — or when a test that failed part-way let go of its token.</summary>
    private static async Task Pause(double milliseconds, CancellationToken cancel = default)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, milliseconds)), cancel);
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Let what the run that just ended still has queued on the UI thread finish (its bookkeeping goes on at Normal
    /// priority after the chat says it is idle), so the next send isn't refused as "still working". Input priority runs after
    /// everything queued at Normal, and isn't starved by the idle-time work Background waits behind.</summary>
    private static async Task Settle() => await Dispatcher.Yield(DispatcherPriority.Input);

    /// <summary>What changes while a chat makes progress: its timeline, the streaming text, a retry countdown, the status
    /// line, a question for the user.</summary>
    private static string Signature(SessionVM vm) =>
        $"{vm.Entries.Count}|{(vm.Entries.Count > 0 && vm.Entries[^1] is MessageEntryVM last ? last.Text.Length : 0)}|{vm.Retry?.Attempt ?? -1}|{vm.Activity ?? ""}|{vm.PendingGates.Count}";

    /// <summary>Whether a chat that shows no change says why — what the person looking at it sees: "model quiet for …", a
    /// retry countdown, a tool running, Stopping…, a question, or a wait for a free model slot.</summary>
    private static bool ExplainsSilence(SessionVM vm, DateTimeOffset now) =>
        vm.QuietFor(now) is not null || vm.Retry is not null || vm.RunningTool is not null || vm.Stopping || vm.PendingGates.Count > 0
        || vm.Activity?.StartsWith(SessionVM.ModelSlotActivityPrefix, StringComparison.Ordinal) == true;

    /// <summary>A transcript row as the slow-turn report sees it.</summary>
    private static SoakEntry EntryOf(ChatEntryVM entry) => entry switch
    {
        MessageEntryVM m => new SoakEntry(m.Role switch
        {
            MessageRole.User => "user",
            MessageRole.Assistant => "assistant",
            MessageRole.Notice => "notice",
            _ => "error",
        }, "", m.Text),
        ToolEntryVM t => new SoakEntry("tool", t.Name, t.Preview),
        _ => new SoakEntry("other", "", ""),
    };

    /// <summary>Stop every chat and give its work a moment to end, stop the server, then write what quitting writes (every
    /// chat's last changes, the Prompts timelines, the task list). On the test's UI thread, at the end of every test.</summary>
    private async Task CleanUpAsync()
    {
        try
        {
            foreach (var host in _hosts) host.StopAll();
            await Pause(500);
            _server?.Stop();
            foreach (var host in _hosts) host.Shutdown();
        }
        finally
        {
            _cleanedUp = true;
        }
    }

    /// <summary>VISION_SOAK_HOLD: keep everything alive so the process can be looked at.</summary>
    private async Task HoldAsync(string tag)
    {
        var hold = SoakKnobs.HoldSeconds;
        if (hold <= 0) return;
        Say($"{tag}holding {(int)hold}s for inspection (dotnet-counters, dotnet-dump, Process Explorer), pid={Environment.ProcessId}");
        await Pause(hold * 1000);
    }

    /// <summary>The longest a whole soak may take, with the hold.</summary>
    private static TimeSpan Budget(TimeSpan run) => run + TimeSpan.FromSeconds(SoakKnobs.HoldSeconds);
}
