namespace Vision.Core;

// MARK: - The tool watchdog
//
// A tool call has a time limit, and the user can press Stop at any moment. Both have to end the call even when the tool
// ignores cancellation (a blocking read, a helper that never answers, a plugin that never checks): a chat whose tool never
// returns stays "Stopping…" until the app quits, refuses new messages, and holds up a task list behind it. So the tool runs
// on its own, and the call answers with whichever comes first: the tool's result, the deadline, or Stop. A tool that loses
// the race is cancelled and left to finish by itself; AbandonedCount says how many are still out there, so a leak shows.
// The same rules and the same words as Vision for macOS (ToolWatchdog.swift).

/// <summary>Runs one tool call against its time limit and the caller's cancellation, and answers with whichever comes
/// first. Never waits for the tool once the deadline or Stop has answered.</summary>
public static class ToolWatchdog
{
    private static int _abandoned;

    /// <summary>The longest limit a timer can take (Task.Delay's ceiling, about 49.7 days); past it there is no deadline.</summary>
    private static readonly TimeSpan LongestLimit = TimeSpan.FromMilliseconds(4_294_967_294d);

    /// <summary>Tool calls the deadline or Stop answered whose tool hasn't finished yet.</summary>
    public static int AbandonedCount => Volatile.Read(ref _abandoned);

    public const string CancelledMessage = "Error: cancelled by user.";

    public static string TimedOutMessage(TimeSpan timeout) =>
        $"Error: tool timed out after {(long)Math.Clamp(timeout.TotalSeconds, 0, int.MaxValue)}s. It may still be running in the background; check what it did before running it again.";

    /// <summary>Runs <paramref name="work"/> and returns its result, or a timed-out result after <paramref name="timeout"/>,
    /// or a cancelled result as soon as <paramref name="cancellationToken"/> is cancelled, whichever is first. The tool sees
    /// the cancellation too (a well-behaved one stops at once). A call that is already cancelled doesn't start the tool. An
    /// infinite or huge limit means no deadline; a negative one is no time at all.</summary>
    public static async Task<ToolResult> RunAsync(Func<CancellationToken, Task<ToolResult>> work, TimeSpan timeout,
                                                  CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return new ToolResult(CancelledMessage);
        var limit = timeout == Timeout.InfiniteTimeSpan || timeout >= LongestLimit ? Timeout.InfiniteTimeSpan
            : timeout <= TimeSpan.Zero ? TimeSpan.Zero
            : timeout;

        var workCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // On the pool, so a tool doing synchronous work never blocks the caller's timer.
        var tool = Task.Run(() => work(workCts.Token), CancellationToken.None);
        var timerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The timer ends when the caller is cancelled as well, so Stop answers at once.
        var deadline = Task.Delay(limit, timerCts.Token);
        var first = await Task.WhenAny(tool, deadline).ConfigureAwait(false);
        // Whoever won, the timer is done: a quick tool must not leave a five-minute timer behind.
        timerCts.Cancel();
        timerCts.Dispose();

        if (first == tool)
        {
            workCts.Dispose();
            try
            {
                return await tool.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new ToolResult(CancelledMessage);
            }
            catch (Exception ex)
            {
                return new ToolResult($"Error: tool failed: {ex.Message}");
            }
        }

        // The deadline or Stop answered while the tool is still out: give up on it, tell it to stop, and count it until it
        // finally ends by itself.
        Interlocked.Increment(ref _abandoned);
        try
        {
            workCts.Cancel();
        }
        catch (AggregateException)
        {
            // A tool's own cancellation callback threw; the call is answered all the same.
        }
        _ = tool.ContinueWith(finished =>
        {
            _ = finished.Exception; // observed, so a late failure isn't an unobserved-task error
            Interlocked.Decrement(ref _abandoned);
            workCts.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new ToolResult(cancellationToken.IsCancellationRequested ? CancelledMessage : TimedOutMessage(timeout));
    }
}
