namespace Vision.Core.Tests;

/// <summary>The project's Auto-merge switch: the agent hears about merging only while it is on (and never in Plan mode),
/// and what it is told keeps merging inside the permission model.</summary>
public sealed class AutoMergeTests
{
    private const string Base = "You are Vision.";

    [Fact]
    public void OffLeavesThePromptAlone()
    {
        Assert.Null(AutoMerge.SectionFor(false, PermissionPreset.WorkspaceWrite));
        Assert.Null(AutoMerge.SectionFor(false, PermissionPreset.FullAccess));
        Assert.Equal(Base, AutoMerge.AddTo(Base, false, PermissionPreset.WorkspaceWrite));
        Assert.Equal(Base, AutoMerge.AddTo(Base, false, PermissionPreset.FullAccess));
    }

    [Theory]
    [InlineData(PermissionPreset.WorkspaceWrite)]
    [InlineData(PermissionPreset.FullAccess)]
    public void OnAddsTheSectionAfterThePrompt(PermissionPreset preset)
    {
        var prompt = AutoMerge.AddTo(Base, true, preset);
        Assert.StartsWith(Base + "\n\n--- Auto-merge ---\n", prompt, StringComparison.Ordinal);
        Assert.Equal(AutoMerge.PromptSection, AutoMerge.SectionFor(true, preset));
    }

    [Fact]
    public void PlanModeMergesNothing()
    {
        // Plan mode changes nothing, so the switch says nothing there.
        Assert.Null(AutoMerge.SectionFor(true, PermissionPreset.Plan));
        Assert.Equal(Base, AutoMerge.AddTo(Base, true, PermissionPreset.Plan));
    }

    [Fact]
    public void TheSectionCoversPullRequestsLocalBranchesAndPermission()
    {
        var section = AutoMerge.PromptSection;
        // A pull request: GitHub's auto-merge, with a method the repository allows.
        Assert.Contains("gh pr merge --auto", section, StringComparison.Ordinal);
        Assert.Contains("squashMergeAllowed,mergeCommitAllowed,rebaseMergeAllowed", section, StringComparison.Ordinal);
        // A local branch with no pull request: merged into its base once the tests pass.
        Assert.Contains("local branch", section, StringComparison.Ordinal);
        Assert.Contains("the tests pass", section, StringComparison.Ordinal);
        // Never around the gates or the repository's own protection.
        Assert.Contains("permission checks", section, StringComparison.Ordinal);
        Assert.Contains("--admin", section, StringComparison.Ordinal);
        Assert.Contains("force-push", section, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gh pr merge 12 --auto --squash")]
    [InlineData("gh pr create --fill --base main")]
    [InlineData("git merge --no-ff feature/stock")]
    [InlineData("git push -u origin feature/stock")]
    public void WhatTheSectionAsksForAsksUnderWorkspaceWrite(string command)
    {
        // The commands the section has the agent run are outward actions: workspace-write asks before each.
        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, Path.GetTempPath());
        Assert.Equal(PermissionVerdict.Ask, policy.CheckShell(command).Verdict);
    }
}
