using System.Runtime.Versioning;
using System.Text;

namespace Vision.Core.Tests.Terminal;

/// <summary>End to end through ConPTY: a real cmd.exe draws into the emulator.</summary>
[SupportedOSPlatform("windows")]
// Alone: a handle count of the whole test process means nothing while the rest of the suite opens files and processes.
[Collection(TimingSensitive.Name)]
public class PseudoConsoleTests
{
    [WindowsFact]
    public async Task RunsACommandAndReportsItsExit()
    {
        var emulator = new TerminalEmulator(24, 100);
        var output = new StringBuilder();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        PseudoConsoleSession? console = null;
        emulator.OnReply = reply => console?.Write(reply);
        // Handlers attached at Start: this command can finish before Start even returns.
        using var session = console = PseudoConsoleSession.Start($"\"{cmd}\" /d /c echo vision-conpty-ok & exit /b 7",
            Path.GetTempPath(), 100, 24,
            output: (buffer, count) =>
            {
                lock (emulator)
                {
                    emulator.Feed(buffer.AsSpan(0, count));
                    output.Append(Encoding.UTF8.GetString(buffer, 0, count));
                }
            },
            exited: code => exited.TrySetResult(code));

        var finished = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.Same(exited.Task, finished);
        Assert.Equal(7, await exited.Task);
        lock (emulator) Assert.Contains("vision-conpty-ok", emulator.Transcript);
    }

    [WindowsFact]
    public async Task InteractiveInputReachesTheShell()
    {
        var emulator = new TerminalEmulator(24, 100);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        PseudoConsoleSession? console = null;
        emulator.OnReply = reply => console?.Write(reply);
        using var session = console = PseudoConsoleSession.Start($"\"{cmd}\" /d /q /k prompt $G", Path.GetTempPath(), 100, 24,
            output: (buffer, count) =>
            {
                lock (emulator)
                {
                    emulator.Feed(buffer.AsSpan(0, count));
                    if (emulator.Transcript.Contains("typed-through-conpty-42")) seen.TrySetResult();
                }
            });

        await Task.Delay(500);
        // One command line typed in pieces, with cursor keys in between, then Enter: cmd echoes it
        // and runs it, so the joined text shows up once the input has reached the shell.
        session.Write("echo typed-through-conpty-");
        session.Write(Encoding.ASCII.GetBytes("42"));
        session.Write(TerminalInput.Encode(TerminalKey.Home)!);
        session.Write(TerminalInput.Encode(TerminalKey.End)!);
        session.Write("\r");
        var finished = await Task.WhenAny(seen.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        string transcript;
        lock (emulator) transcript = emulator.Transcript;
        Assert.True(seen.Task == finished, $"The typed command never showed up. Terminal:\n{transcript}");
        session.Resize(80, 20);
        session.Write("exit\r");
    }

    /// <summary>Ported from testAShellThatExitsClosesItsPtyWithoutTerminate: a shell that ends by itself and is let go of in
    /// its exit callback (as a terminal tab now does) gives back its process and thread handles, pipes and wait.</summary>
    [WindowsFact]
    public async Task AShellThatExitsGivesBackItsHandles()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        async Task RunOnce()
        {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PseudoConsoleSession? session = null;
            session = PseudoConsoleSession.Start($"\"{cmd}\" /d /c echo done", Path.GetTempPath(), 80, 24,
                output: (_, _) => { },
                exited: _ =>
                {
                    // Released from the reader thread, the way TerminalSession and ConPtyProcess do it.
                    Volatile.Read(ref session)?.Dispose();
                    exited.TrySetResult();
                });
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(30));
            session.Dispose(); // a second Dispose (closing the tab later) is a no-op
        }
        // Warm up the runtime as well as the console: the first ConPTY runs grow the thread pool, and every
        // runtime thread carries handles of its own that count here. A session that gave nothing back would
        // still hold its process and thread, two pipes and its pseudo console: over 20 runs, well over 100.
        for (var i = 0; i < 5; i++) await RunOnce();
        await Task.Delay(1_500);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        self.Refresh();
        var before = self.HandleCount;
        for (var i = 0; i < 20; i++) await RunOnce();
        await Task.Delay(2_500);
        self.Refresh();
        // The runtime's own thread, event and wait handles can still move the count by a few per run on a busy
        // Windows CI runner (45 over 20 was seen), so leave headroom below what a leaked session would show.
        Assert.True(self.HandleCount - before < 80, $"{before} handles before, {self.HandleCount} after");
    }

    [WindowsFact]
    public async Task AReleasedSessionIgnoresWriteResizeKillAndDispose()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = PseudoConsoleSession.Start($"\"{cmd}\" /d /c exit /b 3", Path.GetTempPath(), 80, 24,
            exited: code => exited.TrySetResult(code));
        Assert.Equal(3, await exited.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        session.Dispose();
        session.Write("echo after\r");
        session.Resize(100, 30);
        session.Kill();
        session.Dispose();
        await Task.Delay(1_500); // anything Kill queued has run, without throwing on a pool thread
        Assert.True(session.HasExited);
    }
}
