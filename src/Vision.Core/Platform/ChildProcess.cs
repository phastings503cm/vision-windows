using System.ComponentModel;
using System.Diagnostics;

namespace Vision.Core;

// MARK: - Running a short helper program without wedging the caller
//
// Helpers like git are run with a deadline, and the caller may be cancelled (the user pressed Stop) at any moment. Reading
// one pipe to its end while the program writes to the other is how a tool call hangs for good: the program fills the pipe
// nobody is reading and waits, and the reader waits for an end that never comes. Waiting for the exit on a pool thread is
// how many of them starve the pool. So everything here is driven by events: both pipes are read as data arrives (into
// capped buffers), the end of the program is awaited without holding a thread, the deadline ends the program and
// everything it started, and cancellation does the same and answers at once. Whichever comes first answers the caller,
// once. The same rules as Vision for macOS (ChildProcess.swift).

/// <summary>What one run of a helper program gave back.</summary>
/// <param name="Status">The exit code (on Linux and macOS 128 + the signal when a signal ended it); -1 when it didn't
/// start, ran out of time or was cancelled.</param>
/// <param name="LaunchError">Why the program couldn't be started (null once it ran).</param>
public sealed record ChildProcessResult(int Status, byte[] Output, byte[] Error, bool TimedOut, bool Cancelled, string? LaunchError)
{
    public bool Ok => Status == 0 && !TimedOut && !Cancelled && LaunchError is null;
}

public static class ChildProcess
{
    /// <summary>The most standard output kept by default; the program can keep writing, the rest is read and dropped.</summary>
    public const int DefaultOutputCap = 8 << 20;
    /// <summary>The most standard error kept.</summary>
    internal const int ErrorCap = 1 << 20;
    /// <summary>How long to wait for the pipes to close once the program has exited (or been ended): a daemon it started
    /// can hold them open for good.</summary>
    internal static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);
    /// <summary>The shortest time limit a run gets.</summary>
    internal static readonly TimeSpan MinimumTimeout = TimeSpan.FromMilliseconds(100);
    /// <summary>The longest limit a timer can take; a limit at or past it (or <see cref="Timeout.InfiniteTimeSpan"/>) means
    /// no deadline.</summary>
    private static readonly TimeSpan LongestLimit = TimeSpan.FromMilliseconds(4_294_967_294d);

    /// <summary>Runs <paramref name="file"/> with <paramref name="arguments"/>, waits at most <paramref name="timeout"/>, and
    /// returns what it printed (an infinite or huge limit is no deadline). Never blocks a thread while waiting. At the
    /// deadline the program and everything it started
    /// are ended. Cancelling <paramref name="cancellationToken"/> does the same and returns at once with
    /// <see cref="ChildProcessResult.Cancelled"/> set; a call already cancelled starts nothing. <paramref name="mergeError"/>
    /// sends standard error into <see cref="ChildProcessResult.Output"/>, as a shell's <c>2&gt;&amp;1</c>. In
    /// <paramref name="environment"/>, a null value removes the variable. A program that can't be started is an answer
    /// (<see cref="ChildProcessResult.LaunchError"/>), not an exception.</summary>
    public static async Task<ChildProcessResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout,
                                                          string? workingDirectory = null,
                                                          IReadOnlyDictionary<string, string?>? environment = null,
                                                          bool mergeError = false, int outputCap = DefaultOutputCap,
                                                          CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new ChildProcessResult(-1, [], [], false, true, null);
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (!string.IsNullOrEmpty(workingDirectory)) info.WorkingDirectory = workingDirectory;
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                if (value is null) info.Environment.Remove(name);
                else info.Environment[name] = value;
            }
        }

        var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return Failed(file, "no process was created");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            // A spawn that fails (a missing program, too many processes after hours of work) is an answer, not a crash.
            process.Dispose();
            return Failed(file, ex.Message);
        }

        // Everything the program starts from now on, wherever it is by the time a stop comes (see EndTree).
        var job = ProcessJob.Adopt(process);
        try { process.StandardInput.Close(); } catch (IOException) { }
        var output = new CappedBuffer(Math.Max(0, outputCap));
        var error = mergeError ? output : new CappedBuffer(ErrorCap);
        var pumps = Task.WhenAll(
            PumpAsync(process.StandardOutput.BaseStream, output),
            PumpAsync(process.StandardError.BaseStream, error));

        // Disposed as soon as the run answers: nothing (a timer, a registration) keeps the process and its pipes alive
        // until a deadline long after a quick run has finished.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Past the longest a timer can wait (about 49.7 days) there is no deadline: CancelAfter would throw, with the
        // program already running and nobody left to end it.
        if (timeout != Timeout.InfiniteTimeSpan && timeout < LongestLimit)
            limit.CancelAfter(timeout < MinimumTimeout ? MinimumTimeout : timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop answers at once; ending the program and letting go of it happen behind the answer.
            _ = Task.Run(() => ReleaseAsync(process, job, pumps, end: true), CancellationToken.None);
            return new ChildProcessResult(-1, output.Take(), mergeError ? [] : error.Take(), false, true, null);
        }
        catch (OperationCanceledException)
        {
            // The deadline: end it and everything it started, keep what it printed so far.
            EndTree(process, job);
            await DrainAsync(pumps).ConfigureAwait(false);
            var late = new ChildProcessResult(-1, output.Take(), mergeError ? [] : error.Take(), true, false, null);
            _ = Task.Run(() => ReleaseAsync(process, job, pumps, end: false), CancellationToken.None);
            return late;
        }

        // The output normally ends right after the exit; a child that kept the pipe can't hold the caller.
        await DrainAsync(pumps).ConfigureAwait(false);
        int status;
        try
        {
            status = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            status = -1;
        }
        var result = new ChildProcessResult(status, output.Take(), mergeError ? [] : error.Take(), false, false, null);
        _ = Task.Run(() => ReleaseAsync(process, job, pumps, end: false), CancellationToken.None);
        return result;
    }

    private static ChildProcessResult Failed(string file, string why) =>
        new(-1, [], [], false, false, $"{Path.GetFileName(file)} couldn't be started: {why}");

    /// <summary>Ends the program (when asked), gives its pipes the drain grace, then lets go of the process and its
    /// handles. A pipe a daemon still holds is closed here, which ends its reader. The job is let go of too (a stop does
    /// that itself once it is done); without a stop, what the program left running keeps running.</summary>
    private static async Task ReleaseAsync(Process process, ProcessJob? job, Task pumps, bool end)
    {
        if (end) EndTree(process, job);
        await DrainAsync(pumps).ConfigureAwait(false);
        Release(process);
        job?.Dispose();
    }

    /// <summary>Closes the process's pipes and handle now. <see cref="Process.Dispose()"/> leaves alone the redirected
    /// streams a caller has read from (they are the caller's to close), so without this every run would keep its two pipes
    /// open until the garbage collector got to them — dozens of quick git calls are hundreds of handles.</summary>
    internal static void Release(Process process)
    {
        foreach (var close in new Action[] { () => process.StandardOutput.Dispose(), () => process.StandardError.Dispose() })
        {
            try
            {
                close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                // Not redirected, or already closed.
            }
        }
        process.Dispose();
    }

    /// <summary>Waits for the pipes to end, at most <see cref="DrainGrace"/>, without leaving the grace timer behind.</summary>
    private static async Task DrainAsync(Task pumps)
    {
        if (pumps.IsCompleted) return;
        using var grace = new CancellationTokenSource();
        var delay = Task.Delay(DrainGrace, grace.Token);
        if (await Task.WhenAny(pumps, delay).ConfigureAwait(false) == pumps) grace.Cancel();
    }

    /// <summary>The program and everything it started (hooks, ssh, credential helpers). Windows has no process groups or
    /// SIGTERM for a windowless helper: the whole tree is ended at once.
    ///
    /// The program being gone doesn't end the stop: what it started may not have gone with it. git, for one, can be ended
    /// just as it starts a child (a hook, ssh, an alias's shell), or have started one through a shell that has exited since;
    /// either way the child's parent is gone and a walk down the tree from git never finds it. The job does (see
    /// <see cref="ProcessJob"/>): every process git started is in it, wherever its parent is, and it is ended whether or not
    /// git is still there, then again for as long as anything is left in it. The tree walk comes first, while the program is
    /// there to start from, for a child it started in the moment before it was put in the job, and is all there is when
    /// there is no job (not Windows).</summary>
    private static void EndTree(Process process, ProcessJob? job)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already gone.
        }
        job?.EndAndRelease();
    }

    private static async Task PumpAsync(Stream stream, CappedBuffer sink)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0) return;
                sink.Append(buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The pipe closed, or the run let go of it.
        }
    }

    /// <summary>The first <c>cap</c> bytes a program printed; the rest is read and dropped, so it never stalls on a full
    /// pipe.</summary>
    private sealed class CappedBuffer(int cap)
    {
        private readonly Lock _lock = new();
        private readonly MemoryStream _data = new();

        public void Append(ReadOnlySpan<byte> chunk)
        {
            lock (_lock)
            {
                var room = cap - (int)_data.Length;
                if (room > 0) _data.Write(chunk[..Math.Min(room, chunk.Length)]);
            }
        }

        public byte[] Take()
        {
            lock (_lock) return _data.ToArray();
        }
    }
}
