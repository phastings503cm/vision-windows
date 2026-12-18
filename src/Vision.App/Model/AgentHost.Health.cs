using Vision.Core;

namespace Vision.App.Model;

// MARK: - The app's health: waking from sleep

public sealed partial class AgentHost
{
    /// <summary>The PC slept for a while: a stream that was open then may be on a socket the server gave up on long ago, and
    /// nothing would say so for up to ten minutes. Cancel the model requests in flight (each after a short random delay, so
    /// twenty chats don't reconnect at once); every chat's engine retries at once, as after any dropped connection. Requests
    /// still waiting for a model slot aren't touched. Credential Manager reads that failed before the sleep are asked again.
    /// Returns how many requests were cut.</summary>
    public int DidWakeFromLongSleep(TimeSpan slept)
    {
        var running = Sessions.Count(s => s.Running);
        DiagnosticLog.Notice(DiagnosticCategory.Lifecycle,
            $"woke after {(long)slept.TotalSeconds}s asleep; {running} chat(s) running, cancelling model requests in flight");
        Config.ForgetSecretFailures();
        return ModelRequests.CancelAllInFlight();
    }
}
