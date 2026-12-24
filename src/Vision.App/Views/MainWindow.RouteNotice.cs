using System.Windows;
using System.Windows.Threading;
using Vision.App.Model;

namespace Vision.App.Views;

// MARK: - The notice about routes that moved off retired models
//
// It is said once, so it is forgotten only when it was really there to read: in the banner of the window in use for a few
// seconds. Until then — Vision started minimized for another app, or something else took the banner — it comes back when the
// banner is free, and at the next start (AgentHost.RetiredModels.cs).

public partial class MainWindow
{
    private DispatcherTimer? _routeNoticeTimer;

    /// <summary>The banner changed: while it holds the notice, look every few seconds whether it has been on screen.</summary>
    private void WatchRouteNotice()
    {
        if (!Model.Host.RouteNoticeInBanner)
        {
            _routeNoticeTimer?.Stop();
            return;
        }
        if (_routeNoticeTimer is null)
        {
            _routeNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _routeNoticeTimer.Tick += (_, _) =>
            {
                if (!IsActive || WindowState == WindowState.Minimized) return;
                _routeNoticeTimer.Stop();
                Model.Host.BannerSeen();
            };
        }
        if (!_routeNoticeTimer.IsEnabled) _routeNoticeTimer.Start();
    }
}
