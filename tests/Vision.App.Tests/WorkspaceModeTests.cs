using Vision.App.Model;

namespace Vision.App.Tests;

/// <summary>Which mode a chat opens in when it's opened from another one (the Active Agents list, the queue's "Open chat", a chat
/// restored from the archive, a click in the sidebar while Agent mode or Automations is showing). Vision for macOS 0.23.2's
/// WorkspaceModeTests.</summary>
public sealed class WorkspaceModeTests
{
    [Fact]
    public void AnAgentThreadOpensInAgentModeFromAnywhereElse()
    {
        Assert.Equal(WorkspaceMode.Agent, WorkspaceMode.Chat.ModeShowing(isAgent: true, inCode: false));
        Assert.Equal(WorkspaceMode.Agent, WorkspaceMode.Code.ModeShowing(isAgent: true, inCode: false));
        Assert.Equal(WorkspaceMode.Agent, WorkspaceMode.Automations.ModeShowing(isAgent: true, inCode: false));
        Assert.Null(WorkspaceMode.Agent.ModeShowing(isAgent: true, inCode: false)); // already there
    }

    [Fact]
    public void AChatOpenedFromAgentModeGoesToItsOwnMode()
    {
        Assert.Equal(WorkspaceMode.Chat, WorkspaceMode.Agent.ModeShowing(isAgent: false, inCode: false));
        Assert.Equal(WorkspaceMode.Code, WorkspaceMode.Agent.ModeShowing(isAgent: false, inCode: true));
        Assert.Equal(WorkspaceMode.Code, WorkspaceMode.Automations.ModeShowing(isAgent: false, inCode: true));
        Assert.Equal(WorkspaceMode.Chat, WorkspaceMode.Automations.ModeShowing(isAgent: false, inCode: false));
    }

    [Fact]
    public void ChatAndCodeModeKeepAnyChatTheyCanDraw()
    {
        // Either one lists and draws any chat: picking one from the sidebar or search never swaps the mode under you.
        Assert.Null(WorkspaceMode.Chat.ModeShowing(isAgent: false, inCode: true));
        Assert.Null(WorkspaceMode.Code.ModeShowing(isAgent: false, inCode: false));
    }

    [Fact]
    public void OnlyAScreenThatCantDrawTheChatIsLeftWhenItIsSelectedElsewhere()
    {
        Assert.True(WorkspaceMode.Agent.CannotShow(isAgent: false));
        Assert.True(WorkspaceMode.Chat.CannotShow(isAgent: true));
        Assert.False(WorkspaceMode.Code.CannotShow(isAgent: true));
        // Automations keeps its own screen: a chat selected meanwhile doesn't pull you out of it.
        Assert.False(WorkspaceMode.Automations.CannotShow(isAgent: false));
        Assert.False(WorkspaceMode.Agent.CannotShow(isAgent: true));
    }

    /// <summary>Active Agents, the activity menu, the task list and search open a chat by the same rule (AppModel.RevealMode).</summary>
    [Theory]
    [InlineData(WorkspaceMode.Agent, false, true, WorkspaceMode.Code)]
    [InlineData(WorkspaceMode.Automations, false, true, WorkspaceMode.Code)]
    [InlineData(WorkspaceMode.Agent, false, false, WorkspaceMode.Chat)]
    [InlineData(WorkspaceMode.Chat, false, true, WorkspaceMode.Chat)]
    [InlineData(WorkspaceMode.Code, false, false, WorkspaceMode.Code)]
    [InlineData(WorkspaceMode.Code, true, true, WorkspaceMode.Agent)]
    public void ACodeChatOpenedFromAgentModeOrAutomationsOpensInCodeMode(WorkspaceMode current, bool agentThread, bool inCode, WorkspaceMode opens) =>
        Assert.Equal(opens, AppModel.RevealMode(current, agentThread, inCode));
}
