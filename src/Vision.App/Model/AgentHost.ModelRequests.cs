using Vision.Core;

namespace Vision.App.Model;

// MARK: - Model requests that wait their turn
//
// A route with a request limit (Requests at a time, for Ollama or llama.cpp --parallel) makes a chat's model call wait in
// the app when every slot on its server is busy (see ModelRequestGate). The chat's status line says so, so a queued chat
// doesn't look hung, and clears it when the request goes out.

public sealed partial class AgentHost
{
    /// <summary>What the status line starts with while a model call waits for a slot.</summary>
    internal const string SlotWaitPrefix = "Waiting for a free model slot";

    /// <summary>"Waiting for a free model slot (2 ahead)…" while the call waits (<paramref name="ahead"/> requests before it;
    /// 0 = next in line), cleared once it has its slot — unless the status line has moved on to something else.</summary>
    internal static void ShowSlotWait(SessionVM vm, int? ahead)
    {
        if (ahead is { } n)
            vm.Activity = n == 0 ? $"{SlotWaitPrefix} (next in line)…" : $"{SlotWaitPrefix} ({n} ahead)…";
        else if (vm.Activity?.StartsWith(SlotWaitPrefix, StringComparison.Ordinal) == true)
            vm.Activity = null;
    }
}
