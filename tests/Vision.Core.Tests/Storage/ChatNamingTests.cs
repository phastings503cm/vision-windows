namespace Vision.Core.Tests;

/// <summary>The rule for when the model is asked about a chat's title, how its answer is read, and where an older chat's title
/// came from (ported from Vision for macOS's ChatNamingRuleTests).</summary>
public sealed class ChatNamingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static ChatNamingActivity Activity(int turns = 1, string[]? files = null, bool goal = false, bool plan = false)
    {
        var activity = new ChatNamingActivity { Turns = turns, GoalCompleted = goal, PlanCompleted = plan };
        activity.Files.AddRange(files ?? []);
        return activity;
    }

    private static ChatNamingDecision Decide(ChatNamingMode mode, TitleSource source, double? checkedSecondsAgo, ChatNamingActivity activity) =>
        ChatNaming.Decide(mode, source, checkedSecondsAgo is { } ago ? Now.AddSeconds(-ago) : null, activity, Now);

    private static ChatNamingDecision Decide(double? checkedSecondsAgo, ChatNamingActivity activity) =>
        Decide(ChatNamingMode.KeepUp, TitleSource.Auto, checkedSecondsAgo, activity);

    [Fact]
    public void TheFirstReplyNamesTheChat()
    {
        Assert.Equal(ChatNamingDecision.Name, Decide(null, Activity()));
        Assert.Equal(ChatNamingDecision.Name, Decide(ChatNamingMode.FirstReply, TitleSource.Auto, null, Activity()));
        Assert.Equal(ChatNamingDecision.None, Decide(null, Activity(turns: 0))); // nothing to name it from yet
    }

    [Fact]
    public void OnlyAHarnessTitleIsEverTouched()
    {
        foreach (var source in new[] { TitleSource.User, TitleSource.Fixed })
        {
            Assert.Equal(ChatNamingDecision.None, Decide(ChatNamingMode.KeepUp, source, null, Activity()));
            Assert.Equal(ChatNamingDecision.None,
                Decide(ChatNamingMode.KeepUp, source, 3_600, Activity(turns: 10, files: ["a.cs"], goal: true)));
        }
    }

    [Fact]
    public void OffNamesNothing()
    {
        Assert.Equal(ChatNamingDecision.None, Decide(ChatNamingMode.Off, TitleSource.Auto, null, Activity()));
        Assert.Equal(ChatNamingDecision.None, Decide(ChatNamingMode.Off, TitleSource.Auto, 3_600, Activity(turns: 9, files: ["a.cs"])));
    }

    [Fact]
    public void FromTheFirstReplyNamesOnce()
    {
        Assert.Equal(ChatNamingDecision.None,
            Decide(ChatNamingMode.FirstReply, TitleSource.Auto, 3_600, Activity(turns: 9, files: ["a.cs"], goal: true)));
    }

    [Fact]
    public void DriftNeedsThreeTurnsAndTenMinutes()
    {
        Assert.Equal(ChatNamingDecision.None, Decide(3_600, Activity(turns: 2))); // two turns aren't enough
        Assert.Equal(ChatNamingDecision.None, Decide(9 * 60, Activity(turns: 5))); // nine minutes aren't enough
        Assert.Equal(ChatNamingDecision.Rename, Decide(10 * 60, Activity(turns: 3)));
        // A shorter rule (tests use one) asks sooner.
        Assert.Equal(ChatNamingDecision.Rename,
            ChatNaming.Decide(ChatNamingMode.KeepUp, TitleSource.Auto, Now, Activity(turns: 1), Now, new ChatNamingRule(1, TimeSpan.Zero)));
    }

    [Fact]
    public void WorkThatChangesTheChatAsksAtOnce()
    {
        Assert.Equal(ChatNamingDecision.Rename, Decide(5, Activity(files: ["Parser.cs"])));
        Assert.Equal(ChatNamingDecision.Rename, Decide(5, Activity(goal: true)));
        Assert.Equal(ChatNamingDecision.Rename, Decide(5, Activity(plan: true)));
        Assert.Equal(ChatNamingDecision.None, Decide(5, Activity(turns: 0, files: ["Parser.cs"]))); // but only after a turn
    }

    [Fact]
    public void TheActivityKeepsTheLastDozenFilesNewestLast()
    {
        var activity = new ChatNamingActivity();
        for (var i = 1; i <= 14; i++) activity.AddFiles([$"f{i}.cs"]);
        Assert.Equal(ChatNamingActivity.MaxFiles, activity.Files.Count);
        Assert.Equal("f3.cs", activity.Files[0]);
        Assert.Equal("f14.cs", activity.Files[^1]);

        // Changed again: it moves to the end rather than showing twice. Empty names are skipped.
        activity.AddFiles(["f5.cs", "", null]);
        Assert.Equal(ChatNamingActivity.MaxFiles, activity.Files.Count);
        Assert.Equal("f5.cs", activity.Files[^1]);
        Assert.Single(activity.Files, "f5.cs");
    }

    [Fact]
    public void TheAnswerIsCleanedAndCheckedOrIgnored()
    {
        Assert.Equal(new ChatNamingAnswer.Title("Parser Refactor Plan"), ChatNaming.Read("\"Parser Refactor Plan\".", "x"));
        Assert.Equal(new ChatNamingAnswer.Title("Login Bug Fix"), ChatNaming.Read("Title: **Login Bug Fix**", "x"));
        Assert.Equal(new ChatNamingAnswer.Title("Release Notes Draft"), ChatNaming.Read("<think>hmm</think>Release Notes Draft", "x"));
        Assert.Equal(new ChatNamingAnswer.Title("Lexer Cleanup"), ChatNaming.Read("New title: “Lexer Cleanup”", "x"));
        Assert.IsType<ChatNamingAnswer.Keep>(ChatNaming.Read("KEEP", "x"));
        Assert.IsType<ChatNamingAnswer.Keep>(ChatNaming.Read(" keep. ", "x"));
        Assert.IsType<ChatNamingAnswer.Keep>(ChatNaming.Read("parser refactor plan", "Parser Refactor Plan")); // the same title, any case
        Assert.Equal(new ChatNamingAnswer.Title("Keep Docs Up To Date"), ChatNaming.Read("Keep Docs Up To Date", "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read("One\nTwo", "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read("ok", "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read(string.Concat(Enumerable.Repeat("word ", 14)), "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read("Sorry, I can't help", "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read("New chat", "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read("", "x"));
        Assert.IsType<ChatNamingAnswer.Unusable>(ChatNaming.Read("Sure!\nHere are some ideas", "x"));
    }

    [Fact]
    public void AnOldChatsTitleIsTheUsersUnlessItIsPlainlyTheHarnesss()
    {
        static TitleSource Source(string title, string? first = "fix the login bug in the auth module\nand its tests", bool agent = false) =>
            ChatNaming.InferredSource(title, first, agent);

        Assert.Equal(TitleSource.Auto, Source("New chat"));
        Assert.Equal(TitleSource.Auto, Source("fix the login bug in the auth module")); // the first-line working title
        Assert.Equal(TitleSource.Auto, Source("fix the login"));
        Assert.Equal(TitleSource.Auto, Source("Agent", agent: true));
        Assert.Equal(TitleSource.Auto, Source("fix it", "  fix it\r\nplease")); // the working title is the trimmed first line
        Assert.Equal(TitleSource.Auto, Source(new string('a', 48), new string('a', 60))); // cut to 48 characters
        Assert.Equal(TitleSource.Fixed, Source("🚀 Write parser tests"));
        Assert.Equal(TitleSource.Fixed, Source("⏰ Morning digest"));
        Assert.Equal(TitleSource.User, Source("Agent")); // only an agent thread's placeholder
        Assert.Equal(TitleSource.User, Source("Auth Module Login Fix")); // may have been typed: never renamed
        Assert.Equal(TitleSource.User, Source("Q3 planning", null));
    }

    [Fact]
    public void TheRequestCarriesWhatTheChatIsAboutAndIsTiny()
    {
        var context = new ChatNamingContext("Login Bug Fix", ["one", "two", "three", "four"], "Done.", ["Parser.cs"], "ship it");
        var request = ChatNaming.Request(context, canKeep: true, model: "m");
        Assert.Equal(24, request.MaxTokens);
        Assert.Equal(ThinkingLevel.Off, request.Thinking);
        Assert.Empty(request.Tools);
        Assert.Equal("m", request.Model);
        Assert.Contains("KEEP", request.SystemPrompt, StringComparison.Ordinal);
        Assert.StartsWith(ChatNaming.KeepPromptStart, request.SystemPrompt, StringComparison.Ordinal);
        var text = Assert.Single(request.Messages).Content ?? "";
        foreach (var part in new[] { "Current title: Login Bug Fix", "- two", "- four", "Done.", "Files changed: Parser.cs", "Goal: ship it" })
            Assert.Contains(part, text, StringComparison.Ordinal);
        Assert.DoesNotContain("- one", text, StringComparison.Ordinal); // the last three prompts
        Assert.EndsWith("Answer:", text, StringComparison.Ordinal);

        var first = ChatNaming.Request(context, canKeep: false, model: "m");
        Assert.DoesNotContain("KEEP", first.SystemPrompt, StringComparison.Ordinal);
        Assert.StartsWith(ChatNaming.NamePromptStart, first.SystemPrompt, StringComparison.Ordinal);
        var firstText = first.Messages[0].Content ?? "";
        Assert.DoesNotContain("Current title:", firstText, StringComparison.Ordinal);
        Assert.EndsWith("Title:", firstText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRequestsWordsAreVisionForMacOSs()
    {
        var context = new ChatNamingContext("T", ["look at the parser"], "", [], null);
        Assert.Equal(
            "You name chat sessions. Reply with a 3-6 word title for the conversation: Plain words, no quotes, no punctuation at the " +
            "end, no \"Chat about\". Name the work, not the greeting.",
            ChatNaming.Request(context, canKeep: false, model: "m").SystemPrompt);
        Assert.Equal("User's message:\n- look at the parser\n\nTitle:", ChatNaming.Request(context, false, "m").Messages[0].Content);
        Assert.Equal(
            "You keep chat session titles up to date. Given a chat's current title and what has happened in it recently, answer KEEP " +
            "if the title still describes the work, or a new 3-6 word title if the focus of the work has clearly changed. Prefer KEEP " +
            "unless the focus has clearly changed. Plain words, no quotes, no punctuation at the end, no \"Chat about\". Name the work, " +
            "not the greeting. Answer with KEEP or the new title alone.",
            ChatNaming.Request(context, canKeep: true, model: "m").SystemPrompt);
    }

    [Fact]
    public void LongTextIsClippedAndMarked()
    {
        Assert.Equal("abc", ChatNaming.Clip("  abc \n", 5));
        Assert.Equal("abcde…", ChatNaming.Clip("abcdefgh", 5));
        var context = new ChatNamingContext("T", [new string('p', 500)], new string('r', 1_200), [], new string('g', 400));
        var text = ChatNaming.Request(context, canKeep: false, model: "m").Messages[0].Content ?? "";
        Assert.Contains("- " + new string('p', 400) + "…", text, StringComparison.Ordinal);
        Assert.Contains(new string('r', 1_000) + "…", text, StringComparison.Ordinal);
        Assert.Contains("Goal: " + new string('g', 300) + "…", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesAndModesKeepTheMacsStoredValues()
    {
        foreach (var source in new[] { TitleSource.User, TitleSource.Auto, TitleSource.Fixed })
            Assert.Equal(source, TitleSources.FromRaw(source.Raw()));
        Assert.Equal(["user", "auto", "fixed"], new[] { TitleSource.User, TitleSource.Auto, TitleSource.Fixed }.Select(s => s.Raw()));
        Assert.Null(TitleSources.FromRaw(null));
        Assert.Null(TitleSources.FromRaw("someone"));

        Assert.Equal(["off", "firstReply", "keepUp"], ChatNamingModes.All.Select(m => m.Raw()));
        Assert.Equal(["Off", "From the first reply", "Keep up with the chat"], ChatNamingModes.All.Select(m => m.Label()));
        foreach (var mode in ChatNamingModes.All) Assert.Equal(mode, ChatNamingModes.FromRaw(mode.Raw()));
        Assert.Null(ChatNamingModes.FromRaw("sometimes"));
        Assert.Equal(ChatNamingMode.KeepUp, ChatNamingModes.Default);
        Assert.Equal("The chat's own model names it from its first reply and renames it when the work moves on. Titles you type are never changed.",
            ChatNamingMode.KeepUp.Detail());
    }
}
