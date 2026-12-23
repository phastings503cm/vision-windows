namespace Vision.App.Model;

// MARK: - Keep computer awake (Vision for macOS 0.24, 9536fa6)
//
// A setting — the top bar's sun button, Settings › General › Power, /awake on|off|display — that holds off idle sleep, and
// optionally the display's, for as long as it is on, whether or not an agent works. It rides on the one execution state the
// UI thread already holds while agents work (AgentHost.RunControl.cs): SetThreadExecutionState replaces the state on each call,
// so both holds go into one call — ES_SYSTEM_REQUIRED while either wants the PC up, ES_DISPLAY_REQUIRED while the setting
// asks for the screen too. UI thread only.

public sealed partial class AgentHost
{
    /// <summary>Whether the setting's hold is in force right now.</summary>
    public bool IsHoldingComputerAwake { get; private set; }

    /// <summary>Whether the setting's hold keeps the display on too.</summary>
    public bool IsHoldingDisplayAwake { get; private set; }

    /// <summary>Tests: called instead of Windows with what is asked of it — the system kept up, the display kept on.</summary>
    public Action<bool, bool>? ExecutionStateSetterForTesting { get; set; }

    /// <summary>What Windows is asked for: the system stays up while agents work or the setting is on; the display stays on only
    /// while the setting asks for it.</summary>
    public static (bool System, bool Display) ExecutionRequest(bool working, bool keepAwake, bool keepDisplay) =>
        (working || keepAwake, keepAwake && keepDisplay);

    /// <summary>Take or release the setting's hold to match <see cref="AppConfig.KeepComputerAwake"/> (and
    /// <see cref="AppConfig.KeepDisplayAwake"/>). Cheap; call it whenever either changes, and at launch.</summary>
    public void ReconcileKeepComputerAwake()
    {
        // The execution state belongs to the thread that sets it, so it is only ever set (and let go) on the UI thread.
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(ReconcileKeepComputerAwake);
            return;
        }
        var wanted = Config.KeepComputerAwake;
        var display = wanted && Config.KeepDisplayAwake;
        if (wanted == IsHoldingComputerAwake && display == IsHoldingDisplayAwake) return;
        IsHoldingComputerAwake = wanted;
        IsHoldingDisplayAwake = display;
        ApplyExecutionState();
        OnPropertyChanged(nameof(IsHoldingComputerAwake));
    }

    /// <summary>Turn "Keep computer awake" on or off (the top bar's sun button, Settings, <c>/awake</c>); <paramref name="display"/>
    /// sets the display option too when given.</summary>
    public void SetKeepComputerAwake(bool on, bool? display = null)
    {
        Config.KeepComputerAwake = on;
        if (display is { } keepDisplay) Config.KeepDisplayAwake = keepDisplay;
        ReconcileKeepComputerAwake();
    }

    /// <summary>Ask Windows for what both holds want, in one call (each call replaces the last).</summary>
    private void ApplyExecutionState()
    {
        var (system, display) = ExecutionRequest(IsKeepingAwake, IsHoldingComputerAwake, IsHoldingDisplayAwake);
        if (ExecutionStateSetterForTesting is { } setter)
        {
            setter(system, display);
            return;
        }
        var flags = ExecutionState.Continuous;
        if (system) flags |= ExecutionState.SystemRequired;
        if (display) flags |= ExecutionState.DisplayRequired;
        try
        {
            SetThreadExecutionState(flags);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not fatal: the PC just doesn't stay up.
        }
    }

    /// <summary>/awake [on|off|display].</summary>
    private void AwakeCommand(string? argument, SessionVM vm)
    {
        switch ((argument ?? "").Trim().ToLowerInvariant())
        {
            case "off" or "false" or "no":
                SetKeepComputerAwake(false);
                vm.Note("Keep computer awake is off: the PC sleeps as usual (it still stays up while agents work).");
                break;
            case "display" or "screen":
                SetKeepComputerAwake(true, display: true);
                vm.Note("Keep computer awake is on, display included: neither the PC nor its screen sleeps until you turn it off (`/awake off`).");
                break;
            case "on" or "true" or "yes":
                SetKeepComputerAwake(true, display: false);
                vm.Note("Keep computer awake is on: the PC won't idle-sleep until you turn it off (`/awake off`). The screen can still sleep; `/awake display` keeps it on too.");
                break;
            case "":
                vm.Note(Config.KeepComputerAwake
                    ? $"Keep computer awake is on{(Config.KeepDisplayAwake ? ", display included" : "")}. `/awake off` turns it off."
                    : "Keep computer awake is off. `/awake on` keeps the PC from sleeping; `/awake display` keeps the screen on too.");
                break;
            default:
                vm.Note("Usage: `/awake on|off|display`");
                break;
        }
    }
}
