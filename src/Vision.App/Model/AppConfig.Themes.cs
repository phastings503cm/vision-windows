using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

public sealed partial class AppConfig
{
    /// <summary>The colour theme: an id from <see cref="ThemeCatalog"/> (Settings › Themes, or Ctrl+Alt+T). An unknown id — a
    /// theme renamed or removed since it was chosen — loads as the default, Vision. <see cref="Theme"/> stays the light or
    /// dark choice for a theme that follows Windows. Stored as "colorTheme"; older builds ignore it.</summary>
    [ObservableProperty] private string _colorTheme = ThemeCatalog.DefaultId;
}
