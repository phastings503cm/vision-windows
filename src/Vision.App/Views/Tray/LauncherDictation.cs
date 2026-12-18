namespace Vision.App.Views.Tray;

/// <summary>A dictation service the tray launcher's mic button can use. The launcher works without one: the button only shows
/// once something has set <see cref="LauncherDictation.Provider"/>.</summary>
public interface ILauncherDictation
{
    /// <summary>The launcher's dictation is listening right now (or about to).</summary>
    bool IsListening { get; }

    /// <summary>Raised (on the UI thread) when <see cref="IsListening"/> changes.</summary>
    event Action? ListeningChanged;

    /// <summary>Start listening. <paramref name="heard"/> gets everything heard so far in this dictation, on the UI thread, each
    /// call replacing the last.</summary>
    void Start(Action<string> heard);

    void Stop();

    /// <summary>Raised (on the UI thread) with why listening couldn't start, or stopped early.</summary>
    event Action<string>? Failed;
}

public static class LauncherDictation
{
    /// <summary>Set at startup by the app's voice service, when there is one.</summary>
    public static ILauncherDictation? Provider { get; set; }
}
