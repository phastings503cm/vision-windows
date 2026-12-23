using System.Windows;
using System.Windows.Controls;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The compact permission card (Vision for macOS 0.24, 9536fa6)
//
// The buttons sit on the card's first line and the command or path under them is cut to a few lines (GatePreview): a long
// script used to be laid out in full, so the card grew taller than the window and pushed its own buttons out of sight. "Show
// all N lines" opens the whole text in a scroll view with a ceiling. "Full access" allows this question and stops the asking
// for good: every chat moves to Full access (the top bar's permission menu sets it back).

public partial class ChatView
{
    /// <summary>The question the card shows now, and whether its whole text is open.</summary>
    private string? _gateShownId;
    private bool _gateExpanded;

    /// <summary>Fill the card's text for <paramref name="gate"/>: its first lines, or all of it when opened.</summary>
    private void ShowGateDetail(GateVM gate)
    {
        // Another question closes the text again.
        if (gate.Id != _gateShownId)
        {
            _gateShownId = gate.Id;
            _gateExpanded = false;
        }
        var preview = new GatePreview(gate.Detail);
        if (_gateExpanded)
        {
            GateDetail.Text = preview.Full;
            GateDetail.MaxLines = int.MaxValue;
            GateDetail.MaxHeight = GatePreview.ExpandedHeight;
            GateDetail.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else
        {
            GateDetail.Text = preview.Shown;
            // Wrapped lines count too: the card never grows past a few lines.
            GateDetail.MaxLines = GatePreview.MaxLines;
            GateDetail.MaxHeight = double.PositiveInfinity;
            GateDetail.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            GateDetail.ScrollToHome();
        }
        GateMoreButton.Visibility = preview.IsCut ? Visibility.Visible : Visibility.Collapsed;
        GateMoreButton.Content = _gateExpanded ? "Show less" : preview.MoreLabel;
    }

    private void GateMore_Click(object sender, RoutedEventArgs e)
    {
        _gateExpanded = !_gateExpanded;
        if (_gate is { } gate) ShowGateDetail(gate);
    }

    private void GateFullAccess_Click(object sender, RoutedEventArgs e)
    {
        // Stops the asking for good: every chat, this question included (AgentHost.ApplyPreset answers it yes).
        _model.Host.ApplyPreset(PermissionPreset.FullAccess);
        FocusComposer();
    }
}
