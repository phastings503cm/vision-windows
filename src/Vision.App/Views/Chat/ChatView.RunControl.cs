using System.Windows.Automation;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Run control in the composer
//
// Stop, then the stopwatch while the run winds down. A run still stopping 10 seconds after Stop (AgentHost.ForceStopDelay)
// turns the button into Force Stop, which lets the chat go at once. And what goes back to the chat's box — messages sent into a
// turn that never read them, or kept across a quit — comes into the composer, in front of what is already there.

public partial class ChatView
{
    public const string ForceStopTooltip =
        "Still stopping — Force Stop lets this chat go now. Whatever is stuck may finish in the background; nothing it does after that reaches the chat.";

    /// <summary>Looks again each second while the open chat is stopping, until Force Stop is offered.</summary>
    private DispatcherTimer? _forceStopTimer;

    private void InitRunControl()
    {
        _model.Host.ReturnedDraftChanged += id =>
        {
            if (_session is { } open && open.Id == id) PickUpReturnedDraft(open);
        };
    }

    /// <summary>The stop button's state beyond Stop / Stopping…: Force Stop once the open chat has been stopping long enough
    /// (called from UpdateComposerState and by its own timer).</summary>
    private void UpdateForceStop()
    {
        var session = _session;
        var stopping = session is { Running: true, Stopping: true };
        var offer = session is not null && AgentHost.OffersForceStop(session, DateTimeOffset.Now);
        if (stopping && !offer)
        {
            _forceStopTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateForceStop(), Dispatcher);
            _forceStopTimer.Start();
        }
        else _forceStopTimer?.Stop();
        if (offer)
        {
            StopButton.IsEnabled = true;
            StopGlyph.Text = Icons.Error;
            StopButton.ToolTip = ForceStopTooltip;
            AutomationProperties.SetName(StopButton, "Force stop the agent");
        }
        else
        {
            AutomationProperties.SetName(StopButton, stopping ? "Stopping" : "Stop the agent");
        }
    }

    /// <summary>Stop — or, once the chat has been stopping for a while, Force Stop.</summary>
    private void StopOrForceStop(SessionVM session)
    {
        if (AgentHost.OffersForceStop(session, DateTimeOffset.Now)) _model.Host.ForceStopSession(session.Id);
        else _model.Host.StopSession(session.Id);
    }

    /// <summary>What went back to this chat's box goes in front of what the composer holds (its files and pictures as chips).</summary>
    private void PickUpReturnedDraft(SessionVM session)
    {
        if (_model.Host.TakeReturnedDraft(session.Id) is not { } back) return;
        // The files and folders it linked come back as chips, not as "@path" lines in the box.
        var parts = PromptPaths.Split(back.Text);
        var text = parts.Typed;
        // (Not an earlier prompt that is only being looked at: what was typed before it.)
        var typed = _recall?.Typed(Composer.Text) ?? Composer.Text;
        Composer.Text = typed.Length == 0 ? text : text.Length == 0 ? typed : text + "\n\n" + typed;
        foreach (var link in parts.Linked)
            if (!_links.Any(l => string.Equals(l.Bare, link.Bare, StringComparison.OrdinalIgnoreCase))) _links.Add(link);
        foreach (var attachment in back.Attachments) Add(attachment);
        Composer.CaretIndex = Composer.Text.Length;
    }
}
