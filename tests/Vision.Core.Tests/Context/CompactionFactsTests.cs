namespace Vision.Core.Tests;

/// <summary>A compaction summary's "Key facts" section, read out and kept as notes attributed to the chat (the Mac's
/// HarnessMemoryTests key-facts cases, plus the forms Windows models write).</summary>
public sealed class CompactionFactsTests : IDisposable
{
    private readonly ToolTestContext _tools = new();

    public void Dispose() => _tools.Dispose();

    private MemoryStore Store() => new(Path.Combine(_tools.Root.Path, "memory"));

    [Fact]
    public void TheSummaryPromptAsksForKeyFacts()
    {
        var prompt = Compaction.SummaryPrompt([LlmMessage.User("deploy it"), LlmMessage.Assistant("Deployed.")], 2_000);
        Assert.Contains("- State: exactly where the conversation stands now and the very next step\n" + CompactionFacts.Instruction, prompt);
        Assert.Contains("- Key facts: 0-6 bullets of anything worth remembering across chats", prompt);
        Assert.Contains("Write \"None\" if there are none.", prompt);
    }

    [Fact]
    public void KeyFactsExtraction()
    {
        // HarnessMemoryTests.testKeyFactsExtraction
        const string summary = """
            ## Task
            Fix the swapper.

            ## Decisions
            Use ff-only pulls.

            ## Work done
            Edited AppTransport.

            ## Key facts
            - The Spark serves on 192.168.68.69:8999 with a pinned self-signed cert.
            - Patrick's Guardian account uses TOTP 2FA.
            * The org's AWS profile is dsh-bedrock.

            ## State
            Tests pass.
            """;
        var facts = CompactionFacts.KeyFacts(summary);
        Assert.Equal(3, facts.Count);
        Assert.Contains("192.168.68.69", facts[0]);
        Assert.Equal("Patrick's Guardian account uses TOTP 2FA.", facts[1]);
        Assert.Contains("dsh-bedrock", facts[2]);
    }

    [Fact]
    public void KeyFactsNoneAndMissing()
    {
        // HarnessMemoryTests.testKeyFactsNoneAndMissing
        Assert.Empty(CompactionFacts.KeyFacts("## Key facts\nNone\n"));
        Assert.Empty(CompactionFacts.KeyFacts("No key facts section here"));
        Assert.Empty(CompactionFacts.KeyFacts("- Key facts: None"));
        Assert.Empty(CompactionFacts.KeyFacts("**Key facts:**\n- None.\n"));
    }

    [Theory]
    [InlineData("**Key facts:**\n- The user deploys from main.\n- QA runs on Fridays.")]
    [InlineData("Key facts:\n- The user deploys from main.\n- QA runs on Fridays.\n\nSomething else entirely, not a fact.")]
    [InlineData("- Key facts:\n  - The user deploys from main.\n  - QA runs on Fridays.\n- State: all done")]
    [InlineData("## Key facts\n\n1. The user deploys from main.\n2. QA runs on Fridays.\n## State\nDone.")]
    [InlineData("### KEY FACTS\n• The user deploys from main.\n• QA runs on Fridays.\nState: done")]
    public void TheHeadingMayComeInAnyMarkdownForm(string summary) =>
        Assert.Equal(["The user deploys from main.", "QA runs on Fridays."], CompactionFacts.KeyFacts(summary));

    [Fact]
    public void ASectionEndsAtTheNextHeading()
    {
        var facts = CompactionFacts.KeyFacts("Key facts:\n- One fact here.\n**State:**\n- Not a fact.\n");
        Assert.Equal(["One fact here."], facts);
        Assert.Equal(["The repo uses pnpm."], CompactionFacts.KeyFacts("- Key facts: The repo uses pnpm.\nThe next step is to run it."));
    }

    [Fact]
    public void AtMostEightFacts()
    {
        var summary = "## Key facts\n" + string.Join("\n", Enumerable.Range(1, 12).Select(i => $"- Fact number {i} is true."));
        var facts = CompactionFacts.KeyFacts(summary);
        Assert.Equal(CompactionFacts.MaxFacts, facts.Count);
        Assert.Equal("Fact number 8 is true.", facts[^1]);
    }

    [Fact]
    public void TheFactsBecomeNotesOfTheChatThatLearnedThem()
    {
        var drafts = CompactionFacts.Drafts(
            "## State\nDone.\n\n## Key facts\n- The user deploys from main.\n- The API key is " + "sk-proj-" + "abcdefghijklmnopqrstuvwxyz0123456789ABCD" + ".\n",
            "chat-7", "Fix the deploy", @"C:\work\shop");
        var draft = Assert.Single(drafts); // the one that looks like a key stays out of plain-text memory
        Assert.Equal(("The user deploys from main.", "The user deploys from main."), (draft.Title, draft.Body));
        Assert.Equal((MemoryKinds.Fact, "compaction", "chat-7", "Fix the deploy", @"C:\work\shop"),
            (draft.Kind, draft.Source, draft.ChatId, draft.ChatTitle, draft.Project));

        var store = Store();
        var saved = store.Save(draft).Item;
        Assert.Equal("chat-7", saved.ChatId);
        // Restated by a later compaction: the same note, not a second one.
        store.Save(draft);
        Assert.Single(store.All());
        // The timeline names where it was learned.
        Assert.Equal("from a compaction in the chat “Fix the deploy”", MemoryTimelineTool.Origin(saved, "another-chat"));
        Assert.Equal("from a compaction in this chat", MemoryTimelineTool.Origin(saved, "chat-7"));
    }

    [Fact]
    public void ACompactionNeverRewritesWhatThePersonWrote()
    {
        var store = Store();
        var mine = store.Save(new MemoryDraft { Title = "Deploys", Body = "The user deploys from main.", Kind = MemoryKinds.Fact, Source = "user" }).Item;
        store.Save(new MemoryDraft { Title = "Deploys", Body = "The user deploys from main.", Kind = MemoryKinds.Fact, Source = "compaction", ChatId = "c" });
        Assert.Equal(2, store.All().Count);
        Assert.Equal("user", store.Get(mine.Id)!.Source);
        Assert.True(MemorySources.ModelWritten("compaction"));
        Assert.True(MemorySources.ModelWritten("agent"));
        Assert.False(MemorySources.ModelWritten("user"));
    }

    [Fact]
    public async Task TheAgentMayTakeBackACompactionsNoteWithoutAsking()
    {
        var store = Store();
        var fact = store.Save(new MemoryDraft { Title = "QA", Body = "QA runs on Fridays.", Kind = MemoryKinds.Fact, Source = "compaction" }).Item;
        var asked = 0;
        var context = _tools.Context with { RequestPermission = (_, _, _) => { asked++; return Task.FromResult(false); } };
        var result = await new MemoryForgetTool(store).ExecuteAsync($$"""{"id":"{{fact.Id}}"}""", context, default);
        Assert.StartsWith("Forgot", result.Output);
        Assert.Equal(0, asked);
    }
}
