using Vision.App.Views.Wizard;

namespace Vision.App.Tests;

/// <summary>The setup wizard's model step (Vision for macOS 0.22): a long list is filtered by every word typed, in any case.</summary>
public sealed class WizardModelListTests
{
    private static readonly string[] Ids = ["Qwen/Qwen3-Coder-30B", "qwen3:8b", "deepseek-coder-v3", "meta/llama3-70b", "glm-5.4"];

    [Fact]
    public void EveryWordMustBeInTheId()
    {
        Assert.Equal(["Qwen/Qwen3-Coder-30B"], SetupWizardWindow.FilterModels(Ids, "qwen coder"));
        Assert.Equal(["Qwen/Qwen3-Coder-30B", "deepseek-coder-v3"], SetupWizardWindow.FilterModels(Ids, "CODER"));
        Assert.Empty(SetupWizardWindow.FilterModels(Ids, "qwen llama"));
    }

    [Fact]
    public void AnEmptyFilterKeepsEveryModel()
    {
        Assert.Equal(Ids, SetupWizardWindow.FilterModels(Ids, ""));
        Assert.Equal(Ids, SetupWizardWindow.FilterModels(Ids, "   "));
    }

    [Fact]
    public void ToolCapableFamiliesAreMarked()
    {
        Assert.True(SetupWizardWindow.LooksToolCapable("Qwen/Qwen3-Coder-30B"));
        Assert.True(SetupWizardWindow.LooksToolCapable("gpt-oss-120b"));
        Assert.False(SetupWizardWindow.LooksToolCapable("phi-2"));
        Assert.Equal(30, SetupWizardWindow.FilterAbove);
    }
}
