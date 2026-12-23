namespace Vision.Core.Tests;

/// <summary>What a compaction carries word for word: the user's request, past "continue" and "go ahead", also through a second
/// compaction; a very long one with its middle left out; and the last step of a long turn kept whole. (Vision for macOS
/// CompactionTests, 0.25.)</summary>
public sealed class CompactionRequestTests
{
    /// <summary>One request, then <paramref name="rounds"/> steps that each call a tool.</summary>
    private static List<LlmMessage> LongTurn(string request, int rounds, int resultSize = 4_000)
    {
        var output = new List<LlmMessage> { LlmMessage.User(request) };
        for (var i = 0; i < rounds; i++)
        {
            output.Add(LlmMessage.Assistant("", [new ToolCall($"c{i}", "echo", "{}")]));
            output.Add(LlmMessage.ToolOutput($"c{i}", "echo", new string('r', resultSize)));
        }
        return output;
    }

    private static List<LlmMessage> Steps(int rounds = 40) => LongTurn("", rounds).Skip(1).ToList();

    /// <summary>What the engine adds after a step whose tools took a picture.</summary>
    private static readonly LlmMessage Picture = new(MessageRole.User, "[Automatic message: 1 image(s) captured by view_image.]")
    {
        Attachments = [new MessageAttachment(AttachmentKind.Image, "a.png", [1])],
        ImageSource = "view_image",
    };

    /// <summary>The plan for a transcript that has filled a window of 32,000 tokens.</summary>
    private static CompactionPlan? Planned(IReadOnlyList<LlmMessage> messages) => Compaction.MakePlan(32_000, 32_000, messages);

    private static string Summary(string note) => Compaction.SummaryHeader + note;

    [Fact]
    public void ClippingKeepsTheStartAndTheEnd()
    {
        var text = "START" + new string('x', 5_000) + "END";
        var clipped = Compaction.Clip(text, 300);
        Assert.StartsWith("START", clipped);
        Assert.EndsWith("END", clipped);
        Assert.Contains(Compaction.GapMark, clipped);
        Assert.Equal(300, clipped.Length);
        Assert.Equal(clipped, Compaction.Clip(clipped, 300)); // cut once, however often it is carried on
        Assert.Equal("short", Compaction.Clip("short", 300));
    }

    [Fact]
    public void TheUsersMessagesGetALargerShareOfTheSummary()
    {
        var messages = new List<LlmMessage> { LlmMessage.User("ASK" + new string('u', 20_000)) };
        for (var i = 0; i < 20; i++)
        {
            messages.Add(LlmMessage.Assistant(new string('v', 20_000)));
            messages.Add(LlmMessage.ToolOutput($"c{i}", "echo", new string('w', 20_000)));
        }
        // What the harness wrote is no message of the user's.
        messages.Add(new LlmMessage(MessageRole.User, new string('q', 20_000)) { ImageSource = FollowThrough.Source });
        var prompt = Compaction.SummaryPrompt(messages, 11_250); // 45 shares of 1,000 characters
        int Longest(char letter)
        {
            int best = 0, run = 0;
            foreach (var c in prompt)
            {
                run = c == letter ? run + 1 : 0;
                best = Math.Max(best, run);
            }
            return best;
        }

        Assert.True(Longest('u') > 2 * Longest('v'));
        Assert.True(Longest('u') > 2 * Longest('q'));
        Assert.True(Longest('v') > Longest('w'));
        Assert.True(prompt.Length < 60_000, "still inside the budget it is given");
    }

    // MARK: - One long turn

    /// <summary>Several big files read in the last step: they alone are more than the part that is kept.</summary>
    private static List<LlmMessage> TurnWithABigLastStep()
    {
        var messages = LongTurn("Port the parser.", 6);
        var calls = Enumerable.Range(0, 4).Select(i => new ToolCall($"big{i}", "echo", "{}")).ToList();
        messages.Add(LlmMessage.Assistant("", calls));
        foreach (var call in calls) messages.Add(LlmMessage.ToolOutput(call.Id, "echo", new string('f', 13_000)));
        return messages;
    }

    [Fact]
    public void AStepWhoseResultsFillTheWindowIsStillCompactedBefore()
    {
        // Also when the step ends on a picture: the results before it haven't been read yet.
        foreach (var messages in new[] { TurnWithABigLastStep(), [.. TurnWithABigLastStep(), Picture] })
        {
            var used = TokenEstimate.Request("", messages);
            foreach (var assistantToo in new[] { false, true })
            {
                var plan = Compaction.MakePlan(used, 16_000, messages, allowAssistantBoundary: assistantToo);
                Assert.NotNull(plan);
                Assert.Equal(messages.Skip(13), plan.ToKeep); // the last step, whole
                Assert.Equal(4, plan.ToKeep[0].ToolCalls?.Count);
                Assert.Equal(13, plan.ToSummarize.Count);
                Assert.Equal("Port the parser.", plan.Request);
            }
        }
    }

    [Fact]
    public void AStepsPictureIsNotCutOffFromTheStep()
    {
        var messages = new List<LlmMessage> { LlmMessage.User("Port the parser.") };
        for (var i = 0; i < 40; i++)
        {
            messages.AddRange(LongTurn("", 1).Skip(1));
            messages.Add(Picture);
        }
        var plan = Planned(messages);
        Assert.NotNull(plan);
        Assert.Equal(MessageRole.Assistant, plan.ToKeep[0].Role); // not the picture, which is no message of the user's
        Assert.Same(Picture, plan.ToSummarize[^1]);
        Assert.Equal("Port the parser.", plan.Request);
    }

    // MARK: - The user's request, word for word

    [Fact]
    public async Task ARequestThatIsFoldedAwayIsCarriedWordForWord()
    {
        const string request = "Port the parser to C#.\nKeep every test; don't touch `lexer.c`.";
        var plan = Planned(LongTurn(request, 40));
        Assert.NotNull(plan);
        Assert.Equal(MessageRole.Assistant, plan.ToKeep[0].Role);
        Assert.Equal(request, plan.Request);
        const string note = "Task: a port.\n\nKey facts:\n- The project is a parser.";
        var summary = await Compaction.SummarizeAsync(new ScriptedClient(new Turn(note)), plan);
        Assert.Equal($"{note}\n\n{Compaction.RequestHeader}\n{request}", summary);
        Assert.Equal(["The project is a parser."], CompactionFacts.KeyFacts(summary!)); // the request is not a fact to remember
    }

    [Fact]
    public void ARequestInTheKeptTailIsNotRepeated()
    {
        var messages = LongTurn("An older request.", 40);
        messages.AddRange([LlmMessage.Assistant("Done."), LlmMessage.User("Now the lexer."), LlmMessage.Assistant("On it.")]);
        var plan = Planned(messages);
        Assert.NotNull(plan);
        Assert.Contains(plan.ToKeep, m => m.Role == MessageRole.User && m.Content == "Now the lexer.");
        Assert.Null(plan.Request);
    }

    [Fact]
    public async Task ARequestIsCarriedThroughASecondCompaction()
    {
        const string request = "Port the parser to C#.";
        var earlier = $"Half of it is done.\n\n{Compaction.RequestHeader}\n{request}";
        var messages = new List<LlmMessage> { LlmMessage.SystemText(Summary(earlier)) };
        messages.AddRange(Steps());
        var plan = Planned(messages);
        Assert.NotNull(plan);
        Assert.Equal(request, plan.Request);
        var client = new ScriptedClient(new Turn("Nearly there."));
        var summary = await Compaction.SummarizeAsync(client, plan);
        Assert.Equal($"Nearly there.\n\n{Compaction.RequestHeader}\n{request}", summary); // once, not once per compaction
        var prompt = client.Requests[0].Messages[0].Content ?? "";
        Assert.Contains("Half of it is done.", prompt);
        Assert.DoesNotContain(Compaction.RequestHeader, prompt); // it is put back word for word anyway
    }

    [Fact]
    public void ARequestReplacedByANewerOneIsStillShownToTheSummary()
    {
        var earlier = $"Half of it is done.\n\n{Compaction.RequestHeader}\nPort the parser.";
        List<LlmMessage> messages = [LlmMessage.SystemText(Summary(earlier)), LlmMessage.User("Now the lexer."), LlmMessage.Assistant("ok")];
        var prompt = Compaction.SummaryPrompt(messages, 1_000, request: "Now the lexer.");
        Assert.Contains("User: Port the parser.", prompt); // nothing else would carry it
    }

    [Fact]
    public void ARequestIsCarriedPastTheMessagesThatOnlySayToGoOn()
    {
        const string request = "Port the parser to C#.";
        var steps = Steps();
        // Further up in the transcript.
        List<LlmMessage> asked = [.. LongTurn(request, 3), LlmMessage.Assistant("Paused."), LlmMessage.User("Continue."),
                                  LlmMessage.Assistant("Paused."), LlmMessage.User("yes")];
        var gone = Planned([.. asked, .. steps])?.Request;
        Assert.Equal(request + Compaction.GoAheadMark + "Continue.\nyes", gone); // a "yes" can change what was asked
        // In an earlier compaction's summary.
        var earlier = $"Half of it is done.\n\n{Compaction.RequestHeader}\n{request}";
        List<LlmMessage> compacted = [LlmMessage.SystemText(Summary(earlier)), LlmMessage.User("continue")];
        Assert.Equal(request + Compaction.GoAheadMark + "continue", Planned([.. compacted, .. steps])?.Request);
        // Once more: each go-ahead is there once, and the summary isn't shown the same request twice.
        var again = $"Nearly there.\n\n{Compaction.RequestHeader}\n{gone}";
        var twice = Planned([LlmMessage.SystemText(Summary(again)), LlmMessage.User("yes"), LlmMessage.User("go on"), .. steps]);
        Assert.Equal(request + Compaction.GoAheadMark + "Continue.\nyes\ngo on", twice?.Request);
        var prompt = Compaction.SummaryPrompt(twice!.ToSummarize, 10_000, request: twice.Request);
        Assert.Contains("Nearly there.", prompt);
        Assert.DoesNotContain(request, prompt);
        // The kept tail begins with the go-ahead itself, which doesn't say what to go on with.
        var paused = Planned([.. LongTurn(request, 40), LlmMessage.Assistant("Paused."), LlmMessage.User("continue"), LlmMessage.Assistant("On it.")]);
        Assert.Equal("continue", paused?.ToKeep[0].Content);
        Assert.Equal(request, paused?.Request);
        // With nothing before it, it is all there is.
        Assert.Equal("continue", Planned(LongTurn("continue", 40))?.Request);
    }

    [Fact]
    public void WhatTheAppPutsInFrontOfAMessageIsNoPartOfTheRequest()
    {
        var notes = MemoryRecall.OpenTag + "\nNotes that may help:\n- Likes tea.\n" + MemoryRecall.CloseTag + "\n\n";
        var rewound = "[Automatic message: the user rewound the file changes of an earlier turn (“Fix it”). These files are back to how " +
                      "they were before it: a.cs. Re-read them before relying on what you remember of their contents.]\n\n";
        foreach (var before in new[] { notes, rewound, rewound + notes })
        {
            Assert.Equal("Port the parser.", Planned(LongTurn(before + "Port the parser.", 40))?.Request);
            Assert.True(Compaction.IsGoAhead(LlmMessage.User(before + "continue")), before);
        }
    }

    [Theory]
    [InlineData("continue")]
    [InlineData("Continue.")]
    [InlineData(" go on… ")]
    [InlineData("Yes, please!")]
    [InlineData("OK")]
    [InlineData("Keep going")]
    [InlineData("try again")]
    [InlineData("continue\n\n[Automatic message: a background agent finished. Not from the user.]\n\n## bg-1")]
    [InlineData("continue\n\n[Harness note, not from the user: capture it as a skill.]")]
    public void WhatOnlySaysToGoOn(string text) => Assert.True(Compaction.IsGoAhead(LlmMessage.User(text)));

    [Theory]
    [InlineData("")]
    [InlineData("no")]
    [InlineData("stop")]
    [InlineData("Port the parser.")]
    [InlineData("continue with the lexer")]
    [InlineData("yes, but keep the comments")]
    [InlineData("Yes. Now the lexer.")]
    [InlineData("[Automatic message: a background agent finished.]")]
    public void WhatSaysMoreThanToGoOn(string text) => Assert.False(Compaction.IsGoAhead(LlmMessage.User(text)));

    [Fact]
    public void APictureSentToGoOnWithIsNoOtherRequest()
    {
        const string request = "Port the parser to C#.";
        var steps = Steps();
        // The picture itself, or what stands in for it: the line a replayed message keeps, or the one left when it went to make room.
        var replayed = "[Attached: a.png — image, 1 KB. Its content was sent with this message and isn't kept.]";
        var gone = "(1 earlier picture rolled off to stay inside the model's picture limit — kept on disk; view_image can show one again.)";
        foreach (var note in new[] { "", replayed, gone })
        {
            foreach (var (words, carried) in new[] { ("continue", "continue (with an attachment)"), ("", "(an attachment, without words)") })
            {
                var text = string.Join("\n\n", new[] { words, note }.Where(t => t.Length > 0));
                var message = LlmMessage.User(text, note.Length == 0 ? Picture.Attachments : null);
                var plan = Planned([.. LongTurn(request, 3), LlmMessage.Assistant("Paused."), message, .. steps]);
                Assert.Equal(request + Compaction.GoAheadMark + carried, plan?.Request);
            }
        }
    }

    [Fact]
    public void AYesAfterThePictureOfAGoalIsAboutTheGoal()
    {
        var steps = Steps();
        var shot = GoalScreenshot.Request("Port the parser.", new GoalScreenshot.Means(true, true, false));
        List<LlmMessage> taken = [.. LongTurn("Port the parser.", 3), LlmMessage.Assistant("Done."), LlmMessage.User(shot)];
        Assert.Equal(shot, Planned([.. taken, .. steps])?.Request); // while it is being taken, that is the request
        Assert.Equal("Port the parser." + Compaction.GoAheadMark + "yes",
            Planned([.. taken, LlmMessage.Assistant("The title is cut off. Shall I fix it?"), LlmMessage.User("yes"), .. steps])?.Request);
        // Also when a compaction came while it was being taken.
        List<LlmMessage> earlier = [LlmMessage.SystemText(Summary($"All ported.\n\n{Compaction.RequestHeader}\n{shot}"))];
        Assert.Equal(shot, Planned([.. earlier, .. steps])?.Request);
        Assert.Equal("Port the parser." + Compaction.GoAheadMark + "yes",
            Planned([.. earlier, LlmMessage.Assistant("Shall I fix the title?"), LlmMessage.User("yes"), .. steps])?.Request);
    }

    [Fact]
    public void OnlyTheUsersOwnMessageIsTheRequest()
    {
        const string request = "Port the parser to C#.";
        const string report = "[Automatic message: a background agent finished. Not from the user.]";
        var messages = new List<LlmMessage>
        {
            LlmMessage.User(request + "\n\n" + report),
            LlmMessage.Assistant("Let me look."),
            new(MessageRole.User, "Follow through.") { ImageSource = FollowThrough.Source },
            LlmMessage.Assistant("Looking."),
            LlmMessage.User(SteeringInbox.Wrap(["And keep the comments."])),
            LlmMessage.Assistant("I will."),
            LlmMessage.User("(Automatic — not from the user.) Your background agents finished. Their reports follow; continue the task with them."),
        };
        messages.AddRange(Steps());
        Assert.Equal(request, Planned(messages)?.Request);
    }

    [Fact]
    public async Task AVeryLongRequestKeepsItsStartAndItsEnd()
    {
        var request = "Fix this log:\n" + string.Concat(Enumerable.Repeat("line\n", 20_000)) + "Only touch the parser.";
        var plan = Planned(LongTurn(request, 60));
        Assert.NotNull(plan);
        var summary = await Compaction.SummarizeAsync(new ScriptedClient(new Turn("Note.")), plan);
        var carried = Compaction.Parts(summary!).Request ?? "";
        Assert.Equal(Compaction.RequestLimit(32_000), carried.Length);
        Assert.StartsWith("Fix this log:", carried);
        Assert.EndsWith("Only touch the parser.", carried);
        Assert.Equal(24_000, Compaction.RequestLimit(1_000_000));
    }
}
