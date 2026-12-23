using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The default system prompt asks the agent to work like a colleague in a chat (Vision for macOS 0.23): no plan or
/// todo_write for most messages, a plan kept up to date when there is one (0.26), short progress lines between tool calls, a short
/// closing reply.</summary>
public sealed class SystemPromptTests
{
    private static string Flat => AgentHost.DefaultSystemPrompt.Replace("\n", " ");

    [Fact]
    public void ThePromptAsksForAColleagueNotAProjectManager()
    {
        Assert.Contains("Work like a colleague in a chat, not a project manager.", Flat);
        Assert.Contains("Don't open with a plan, a step list or headings, and don't call `todo_write` for them.", Flat);
        Assert.Contains("Use `todo_write` only when the user asks for a plan, or the work is a long job of many distinct steps", Flat);
        Assert.Contains("Keep the user posted between tool calls with a short line of plain text now and then", Flat);
        Assert.Contains("Keep the final reply short: what changed, what you checked, what's left.", Flat);
        // A list that is kept moves with the work (Vision for macOS 0.26). How to tick it off is WorkingRules.Plan, which the chat's
        // prompt adds after this one, in the calls todo_write takes now ({"current":2}, {"done":[2],"current":3}), so the base
        // prompt no longer names the old status words.
        Assert.Contains("Then keep it short, and keep it up to date as you work: a plan that stands still tells the user nothing.", Flat);
        Assert.DoesNotContain("in_progress", Flat);
        Assert.Contains("Before you start a step, mark it: {\"current\":2}.", WorkingRules.Plan);
        Assert.DoesNotContain("first lay the plan out", Flat);
    }

    [Fact]
    public void TheWindowsRulesStay()
    {
        Assert.StartsWith("You are a capable coding agent running inside a native Windows app", AgentHost.DefaultSystemPrompt);
        Assert.Contains("Keep going until the job is done.", Flat);
        Assert.Contains("This is Windows: `run_shell_command` runs in the shell named in the Environment section.", Flat);
    }
}
