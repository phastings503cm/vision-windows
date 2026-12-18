using Vision.Core;

namespace Vision.App.Model;

// MARK: - Chats on a route that moved off a retired model

public sealed partial class AgentHost
{
    /// <summary>A chat stored on a route that moved off a retired model (AppConfig.MovedRoutes) follows it there, quietly — the
    /// way a renamed route keeps its chats — instead of falling back to the primary with "no longer set up". The new route is
    /// written to the chat's record, so this happens once.</summary>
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
