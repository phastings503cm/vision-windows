using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

public sealed partial class AppConfig
{
    /// <summary>The sidebar's Active Agents list is folded to its one-line header (the default), or shows every agent working.
    /// Stored as "sidebarActiveAgentsCollapsed"; older builds ignore it.</summary>
    [ObservableProperty] private bool _sidebarActiveAgentsCollapsed = true;
}
