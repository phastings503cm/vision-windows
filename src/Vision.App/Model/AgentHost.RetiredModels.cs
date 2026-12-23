using Vision.Core;

namespace Vision.App.Model;

// MARK: - Routes that moved off a retired model: the notice, and the chats on them
//
// The settings moved the route when they loaded, and wrote down what to say about it (AppConfig.PendingRouteNotice). The banner
// says it once: it waits while something else is up there, and is forgotten only when it has been on screen (the window tells:
// MainWindow.RouteNotice.cs) or was closed — not when Vision quit, or was started in the background, before anyone could read it.

public sealed partial class AgentHost
{
    /// <summary>Put the notice about moved routes in the banner, unless something else is there or there is none.</summary>
    private void OfferRouteNotice()
    {
        if (Banner is null && Config.PendingRouteNotice is { } notice) Banner = notice;
    }

    /// <summary>The banner shows the notice about moved routes, which hasn't been marked as seen yet.</summary>
    public bool RouteNoticeInBanner => Banner is { } banner && banner == Config.PendingRouteNotice;

    /// <summary>The banner has been on screen: if it held the notice about moved routes, that has been said.</summary>
    public void BannerSeen()
    {
        if (RouteNoticeInBanner) Config.RouteNoticeShown();
    }

    /// <summary>The user closed the banner.</summary>
    public void DismissBanner()
    {
        BannerSeen();
        Banner = null;
    }

    /// <summary>A chat stored on a route that moved off a retired model (AppConfig.MovedRoutes) follows it there — the way a
    /// renamed route keeps its chats — instead of falling back to the primary with "no longer set up". Nothing is said in the
    /// chat: the banner has it. The new route is written to the chat's record, so this happens once.</summary>
    private void FollowMovedRoute(SessionVM vm)
    {
        if (Config.MovedRoute(vm.RouteId) is { } route)
        {
            vm.RouteId = route;
            Log.SetChoice(vm.Id, route, vm.Thinking?.RawValue());
        }
        if (Config.MovedRoute(vm.PinnedRoute) is { } pinned)
        {
            vm.PinnedRoute = pinned;
            Log.SetPinnedRoute(vm.Id, pinned);
        }
    }
}
