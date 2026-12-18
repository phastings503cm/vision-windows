using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The composer row tidied (Vision for macOS 0.23): the permission preset as an icon, the last turn's tokens in the context
/// meter's tooltip.</summary>
public sealed class ComposerRowTests
{
    [Fact]
    public void ThePresetIsAnIconTintedOnlyWhenItIsntWorkspaceWrite()
    {
        Assert.Equal("TextFillColorSecondaryBrush", ChatView.PresetTint(PermissionPreset.WorkspaceWrite));
        Assert.Equal("AccentTextFillColorPrimaryBrush", ChatView.PresetTint(PermissionPreset.Plan));
        Assert.Equal("SystemFillColorCriticalBrush", ChatView.PresetTint(PermissionPreset.FullAccess));
        Assert.Equal($"Full access: {PermissionPreset.FullAccess.Detail()}", ChatView.PresetToolTip(PermissionPreset.FullAccess));
        Assert.Equal("Permissions: Plan only", ChatView.PresetAccessibleName(PermissionPreset.Plan));
    }

    [Fact]
    public void TheLastTurnsTokensEndTheMetersTooltip()
    {
        Assert.Equal("", ChatView.LastTurnLine(null));
        Assert.Equal($"\nLast turn: {12_345:N0} tokens in · {678:N0} out.", ChatView.LastTurnLine(new LlmUsage(12_345, 678)));
    }
}
