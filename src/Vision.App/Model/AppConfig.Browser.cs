using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

public sealed partial class AppConfig
{
    /// <summary>Settings › General › Your browser: the browser_* tools, through the user's own Ludworks Browser. On by default
    /// (they appear only where Ludworks Browser is installed); stored only when switched off.</summary>
    [ObservableProperty] private bool _browserToolsEnabled = true;
}
