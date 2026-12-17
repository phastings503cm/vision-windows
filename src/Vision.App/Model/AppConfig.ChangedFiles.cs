using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

public sealed partial class AppConfig
{
    /// <summary>What the Changed Files tab lists: "latest" (the latest prompt's turn, the default) or "whole" (the whole chat).</summary>
    [ObservableProperty] private string _changedFilesScope = "latest";
}
