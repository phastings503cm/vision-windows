using System.Diagnostics;
using System.Text;

namespace Vision.Core;

/// <summary>The result of one captured command. <paramref name="TimedOut"/> covers both limits; <paramref name="StoppedAtPrompt"/>
/// says it was the idle one (silent at what looked like a prompt) rather than the full timeout running out on a command that
/// was still at work, which must not be reported as waiting for input.</summary>
public sealed record ShellResult(string Output, int ExitCode, bool TimedOut, bool StoppedAtPrompt = false);

/// <summary>Runs one command in the agent's shell and captures what it prints.
///
/// Stdout and stderr are captured as they arrive (interleaved in arrival order) into a bounded tail.
/// Stdin is closed immediately, so a program that asks for input gets end-of-file instead of
/// hanging. Two limits are enforced: the total timeout, always; and an idle limit once output has
/// been seen — a command that printed a prompt and then went silent is almost certainly waiting for
/// input it will never get, so it is stopped early with the prompt in its output. Silence alone is
/// not enough: the last thing printed must read like a prompt (it didn't end its line), and the
/// command must not be using CPU (a link step or a slow test is working, not asking). A command that
/// has printed nothing (a slow, quiet build) runs to the full timeout. Both limits are measured on
/// <see cref="AwakeClock"/>, so time the PC spent asleep doesn't count against a command.</summary>
public static class ShellRunner
{
    /// <summary>How often the limits are checked.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(200);

    /// <summary>Idle limit: fail a command that goes silent this long at what looks like a prompt.</summary>
    public static TimeSpan IdleLimit(TimeSpan total) =>
        TimeSpan.FromSeconds(Math.Min(45, total.TotalSeconds * 0.9));

    /// <summary>The idle limit when the model chose the timeout itself: asking for a long one says long quiet stretches
    /// are expected (a link step, one slow test), so the limit grows with it, to a quarter of the timeout.</summary>
    public static TimeSpan IdleLimit(TimeSpan total, bool explicitTimeout) => explicitTimeout
        ? TimeSpan.FromSeconds(Math.Min(total.TotalSeconds * 0.9, Math.Max(45, total.TotalSeconds * 0.25)))
        : IdleLimit(total);

    /// <summary>Whether a command's last output reads like a prompt waiting for an answer: the last thing printed doesn't
    /// end its line ("Continue? [y/N] ", "Password: "). A build step that printed a whole line and went quiet is working,
    /// not asking. (Commands run on pipes here, so there is no terminal echo to look at, as the Mac's pty has.)</summary>
    internal static bool LooksLikePrompt(ReadOnlySpan<byte> tail)
    {
        var visible = PtyText.Clean(Encoding.UTF8.GetString(tail));
        return visible.Length > 0 && !visible.EndsWith('\n');
    }

    public static async Task<ShellResult> RunAsync(string command, string workingDirectory, AgentShell shell,
                                                   TimeSpan timeout, int maxCapture = 200_000,
                                                   Action<string>? onOutput = null,
                                                   CancellationToken cancellationToken = default,
                                                   TimeSpan? idleLimit = null)
    {
        Process process;
        try
        {
            process = new Process { StartInfo = shell.CreateStartInfo(command, workingDirectory) };
            if (!process.Start()) return new ShellResult("", -1, false);
            // The chat this command runs for owns what it starts (see ChatProcesses).
            ChatProcesses.Record(process.Id);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new ShellResult($"Could not start {shell.DisplayName}: {ex.Message}", -1, false);
        }

        using (process)
        using (var job = CommandJob.For(process))
        {
            try { process.StandardInput.Close(); } catch (IOException) { }

            var tail = new ByteTail(maxCapture);
            var promptTail = new PromptTail();
            var startedAt = AwakeClock.Now;
            var lastOutputTicks = startedAt.Ticks;
            var sawOutput = false;

            void Record(byte[] buffer, int count)
            {
                tail.Append(buffer.AsSpan(0, count));
                promptTail.Append(buffer.AsSpan(0, count));
                Interlocked.Exchange(ref lastOutputTicks, AwakeClock.Now.Ticks);
                Volatile.Write(ref sawOutput, true);
                onOutput?.Invoke(Encoding.UTF8.GetString(buffer, 0, count));
            }

            var readers = new[]
            {
                PumpAsync(process.StandardOutput.BaseStream, Record),
                PumpAsync(process.StandardError.BaseStream, Record),
            };

            var idle = idleLimit ?? IdleLimit(timeout);
            var timedOut = false;
            var stoppedAtPrompt = false;
            var lastBusy = startedAt;
            TimeSpan? lastCpu = null;
            var lastLook = startedAt;
            try
            {
                while (true)
                {
                    var now = AwakeClock.Now;
                    if (now - startedAt > timeout)
                    {
                        timedOut = true;
                        break;
                    }
                    // The idle limit only counts once the command has printed something: a command that has never
                    // printed anything is treated as slow, not stuck, and runs to the full timeout.
                    if (Volatile.Read(ref sawOutput))
                    {
                        // Quiet but working is not waiting for input: CPU the command (and what it started) used since
                        // the last look moves the idle clock on like output does.
                        if (job.CpuTime() is { } cpu)
                        {
                            if (lastCpu is { } before && cpu - before > (now - lastLook) / 20) lastBusy = now;
                            lastCpu = cpu;
                        }
                        lastLook = now;
                        var lastOutput = TimeSpan.FromTicks(Interlocked.Read(ref lastOutputTicks));
                        var quietSince = lastOutput > lastBusy ? lastOutput : lastBusy;
                        if (now - quietSince > idle && LooksLikePrompt(promptTail.Take()))
                        {
                            timedOut = true;
                            stoppedAtPrompt = true;
                            break;
                        }
                    }
                    using var tick = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    tick.CancelAfter(Tick);
                    try
                    {
                        await process.WaitForExitAsync(tick.Token).ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Poll again.
                    }
                }
            }
            catch (OperationCanceledException)
            {
                EndCommand(process, job);
                ChildProcess.Release(process);
                throw;
            }

            if (timedOut) EndCommand(process, job);

            // Let the readers drain what the process printed last. A background child that inherited
            // the pipes can keep them open indefinitely, so this is bounded.
            await Task.WhenAny(Task.WhenAll(readers), Task.Delay(timedOut ? 1_000 : 400)).ConfigureAwait(false);

            int exit;
            try
            {
                exit = process.HasExited ? process.ExitCode : -1;
            }
            catch (InvalidOperationException)
            {
                exit = -1;
            }
            // Close the pipes now rather than when the garbage collector gets to them (see ChildProcess.Release).
            ChildProcess.Release(process);
            var text = Encoding.UTF8.GetString(tail.Take());
            return new ShellResult(TextUtil.CleanConsoleOutput(text), exit, timedOut, stoppedAtPrompt);
        }
    }

    private static async Task PumpAsync(Stream stream, Action<byte[], int> sink)
    {
        var buffer = new byte[16_384];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0) return;
                sink(buffer, read);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Pipe closed.
        }
    }

    /// <summary>A cancelled or timed-out command, and everything it started. The tree by parent ids first, while the shell is
    /// still there to start from: it also reaches a child the shell started in the moment before it was put in the job. Then
    /// the job, which holds whatever the command started from then on, wherever it is now: a part whose parent has already
    /// gone (cmd's <c>start</c>, a script that launches something and returns) or one being created as the first kill landed,
    /// which the tree walk can't reach. The job keeps at it behind the caller until all of it has gone (see
    /// <see cref="ProcessJob.EndAndRelease"/>), as the Mac kills the shell's whole session, and again when the shell exits.</summary>
    private static void EndCommand(Process process, CommandJob job)
    {
        KillTree(process);
        job.End();
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }

    /// <summary>The last few hundred bytes printed, for the prompt check. Trimmed in steps, not on every chunk, so a full
    /// tail isn't copied for each read.</summary>
    private sealed class PromptTail
    {
        private readonly Lock _lock = new();
        private byte[] _data = [];

        public void Append(ReadOnlySpan<byte> chunk)
        {
            lock (_lock)
            {
                if (chunk.Length >= 256)
                {
                    _data = chunk[^256..].ToArray();
                    return;
                }
                var joined = new byte[_data.Length + chunk.Length];
                _data.CopyTo(joined, 0);
                chunk.CopyTo(joined.AsSpan(_data.Length));
                _data = joined.Length > 512 ? joined[^256..] : joined;
            }
        }

        public byte[] Take()
        {
            lock (_lock) return _data;
        }
    }

    /// <summary>A byte tail both pipe readers append to.</summary>
    private sealed class ByteTail(int capacity)
    {
        private readonly Lock _lock = new();
        private byte[] _data = new byte[Math.Min(capacity, 64 * 1024)];
        private int _count;

        public void Append(ReadOnlySpan<byte> chunk)
        {
            lock (_lock)
            {
                if (chunk.Length >= capacity)
                {
                    _data = chunk[^capacity..].ToArray();
                    _count = capacity;
                    return;
                }
                if (_count + chunk.Length > _data.Length)
                {
                    var needed = Math.Min(capacity, Math.Max(_data.Length * 2, _count + chunk.Length));
                    if (needed > _data.Length) Array.Resize(ref _data, needed);
                }
                if (_count + chunk.Length > capacity)
                {
                    var drop = _count + chunk.Length - capacity;
                    Buffer.BlockCopy(_data, drop, _data, 0, _count - drop);
                    _count -= drop;
                }
                chunk.CopyTo(_data.AsSpan(_count));
                _count += chunk.Length;
            }
        }

        public byte[] Take()
        {
            lock (_lock) return _data.AsSpan(0, _count).ToArray();
        }
    }
}
