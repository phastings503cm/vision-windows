using System.ComponentModel;
using Vision.App.Model;
using Vision.App.Views;

namespace Vision.App;

// MARK: - A chat opened from another mode (Vision for macOS 0.23.2's mode-hop scene)

public sealed partial class SelfTest
{
    /// <summary>Code mode, then Agent mode, then the main chat opened from outside them as the Active Agents list does: it opens in
    /// its own mode in one step (nothing else selected on the way), at its last row.</summary>
    private async Task CaptureModeHop(MainWindow window, AppModel model, SessionVM chat)
    {
        var selections = new List<string?>();
        void Selected(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AgentHost.SelectedId)) selections.Add(model.Host.SelectedId);
        }
        try
        {
            model.Mode = WorkspaceMode.Code;
            await Settle(300);
            model.Mode = WorkspaceMode.Agent;
            model.Host.EnterAgentMode();
            await Settle(300);
            model.Host.PropertyChanged += Selected;
            model.Reveal(chat.Id);
            model.Host.PropertyChanged -= Selected;
            await Settle(1200);
            Capture(window, "mode-hop");
            var follow = window.SelfTestChatView.SelfTestFollow;
            Note($"mode-hop: the chat opened in {model.Mode} mode after {selections.Count} selection(s); following {follow.Following}, " +
                 $"its last row {(follow.EndInView ? "in view" : "NOT IN VIEW")}");
            if (model.Mode != WorkspaceMode.Chat || model.Host.SelectedId != chat.Id || selections.Count != 1)
                throw new InvalidOperationException($"the chat opened in {model.Mode} mode after {selections.Count} selections");
            if (!follow.EndInView) throw new InvalidOperationException("the chat opened without its last row in view");
        }
        catch (Exception error)
        {
            Fail("mode-hop", error);
        }
        finally
        {
            model.Host.PropertyChanged -= Selected;
            model.Mode = WorkspaceMode.Chat;
            model.Select(chat.Id);
        }
    }
}
