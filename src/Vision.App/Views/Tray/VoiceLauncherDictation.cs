using System.ComponentModel;
using Vision.App.Model.Voice;

namespace Vision.App.Views.Tray;

/// <summary>The launcher's mic, through voice input (<see cref="DictationController"/>): what is heard goes to the launcher, and
/// the launcher never sends by itself. Set as <see cref="LauncherDictation.Provider"/> at startup (Vision for macOS's
/// DictationController: TrayDictationProvider, which 9ea4aa7 finally set). One recognizer is on the microphone at a time, so
/// starting here stops a dictation into the window's prompt first.</summary>
internal sealed class VoiceLauncherDictation : ILauncherDictation
{
    private readonly DictationController _dictation;
    /// <summary>The launcher's words go here once a dictation elsewhere has finished letting go of the microphone.</summary>
    private Action<string>? _waiting;
    /// <summary>A dictation the launcher started is running (so its failure is the launcher's to show).</summary>
    private bool _ours;

    public VoiceLauncherDictation(DictationController? dictation = null)
    {
        _dictation = dictation ?? DictationController.Shared;
        PropertyChangedEventManager.AddHandler(_dictation, OnChanged, "");
    }

    /// <summary>The launcher's own dictation is listening, or about to (waiting for one into the window's prompt to let go). A
    /// dictation into the prompt isn't the launcher's: its mic stays off for it.</summary>
    public bool IsListening => _waiting is not null || (_ours && _dictation.Phase is DictationPhase.Starting or DictationPhase.Listening);

    public event Action? ListeningChanged;

    public event Action<string>? Failed;

    public void Start(Action<string> heard)
    {
        if (_dictation.IsActive)
        {
            // Dictating into the window's prompt: that one stops (keeping its words), and the launcher's starts once it has.
            _waiting = heard;
            _dictation.Stop();
            return;
        }
        Begin(heard);
    }

    public void Stop()
    {
        _waiting = null;
        if (_ours) _dictation.Stop();
    }

    private void Begin(Action<string> heard)
    {
        _ours = true;
        _dictation.Start(new DictationTarget.Handler((text, _) => heard(text)));
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DictationController.Phase):
                if (_dictation.Phase == DictationPhase.Idle)
                {
                    _ours = false;
                    // Once everyone has heard that the last one is over (a start from inside the change would interleave them).
                    if (_waiting is not null)
                    {
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() =>
                        {
                            if (_waiting is not { } next || _dictation.IsActive) return;
                            _waiting = null;
                            Begin(next);
                        });
                    }
                }
                ListeningChanged?.Invoke();
                break;
            case nameof(DictationController.ErrorMessage):
                if (_ours && _dictation.ErrorMessage is { Length: > 0 } problem)
                {
                    // It has stopped by itself; once the controller has finished stopping, the launcher says why (and it isn't left
                    // above the window's prompt for later).
                    _ours = false;
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() =>
                    {
                        if (_dictation.ErrorMessage == problem) _dictation.Dismiss();
                        Failed?.Invoke(problem);
                    });
                }
                break;
        }
    }
}
