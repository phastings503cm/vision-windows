using System.Text.Json;

namespace Vision.Core.Tests;

/// <summary>Periscope capture: open-model turns are recorded with how the person took them, in the <c>periscope.trace/1</c>
/// format Periscope's Strands screen reads. Ported from PeriscopeCaptureTests.swift.</summary>
public sealed class PeriscopeCaptureTests : IDisposable
{
    private readonly TempDirectory _folder = new("vision-periscope");

    public void Dispose() => _folder.Dispose();

    private static List<LlmMessage> Transcript(string question, string answer, IEnumerable<LlmMessage>? prior = null) =>
    [
        .. prior ?? [],
        LlmMessage.User(question),
        LlmMessage.Assistant("", [new ToolCall("c1", "read_file", """{"file_path":"a.cs"}""")]),
        LlmMessage.ToolOutput("c1", "read_file", "var x = 1;"),
        LlmMessage.Assistant(answer),
    ];

    [Fact]
    public void OnlyOpenModelsAreRecorded()
    {
        Assert.True(PeriscopeCapture.IsOpenModel("qwen3.5-27b", privateRoute: false));
        Assert.True(PeriscopeCapture.IsOpenModel("kimi-for-coding", privateRoute: false));
        Assert.True(PeriscopeCapture.IsOpenModel("gpt-oss-120b", privateRoute: false));
        Assert.True(PeriscopeCapture.IsOpenModel("anything-on-my-box", privateRoute: true)); // a private server's model
        Assert.False(PeriscopeCapture.IsOpenModel("claude-opus-5-5", privateRoute: false));
        Assert.False(PeriscopeCapture.IsOpenModel("gpt-5.2", privateRoute: false));
        Assert.False(PeriscopeCapture.IsOpenModel("gemini-3-pro", privateRoute: true)); // never a closed model, even through a proxy
    }

    [Fact]
    public void TheNextMessageJudgesTheAnswer()
    {
        Assert.Equal(PeriscopeVerdict.Accepted, PeriscopeCapture.Classify("thanks!").Verdict);
        Assert.Equal(PeriscopeSignal.Followup, PeriscopeCapture.Classify("Perfect, now add tests").Signal);
        Assert.Equal(PeriscopeVerdict.Accepted, PeriscopeCapture.Classify("lgtm").Verdict);
        Assert.Equal(PeriscopeVerdict.Accepted, PeriscopeCapture.Classify("👍").Verdict);
        Assert.Equal(PeriscopeVerdict.Corrected, PeriscopeCapture.Classify("no, use the other API").Verdict);
        Assert.Equal(PeriscopeVerdict.Corrected, PeriscopeCapture.Classify("That's not what I asked").Verdict);
        Assert.Equal(PeriscopeVerdict.Corrected, PeriscopeCapture.Classify("still broken: same error").Verdict);
        // Whole words only.
        Assert.Equal(PeriscopeSignal.MovedOn, PeriscopeCapture.Classify("now add a README").Signal); // "now" is not "no"
        Assert.Equal(PeriscopeSignal.MovedOn, PeriscopeCapture.Classify("yesterday's build failed").Signal);
        Assert.Equal(PeriscopeVerdict.Accepted, PeriscopeCapture.Classify("Add caching to the loader").Verdict);
        Assert.Equal(PeriscopeSignal.MovedOn, PeriscopeCapture.Classify("Add caching to the loader").Signal); // moving on is a weak accept
    }

    [Fact]
    public void ATurnIsRecordedThenJudgedAndACorrectionIsLinked()
    {
        var capture = new PeriscopeChatCapture("chat-1", _folder.Path);
        capture.Record("Parser", "qwen3.5-27b", "Spark", Transcript("make it faster", "Use a lookup table."), "Use a lookup table.");
        capture.Heard("no, keep the switch and cache instead");
        capture.Record("Parser", "qwen3.5-27b", "Spark",
            Transcript("no, keep the switch and cache instead", "Cached the switch result."), "Cached the switch result.");
        capture.Heard("perfect, thanks");

        var episodes = capture.Episodes;
        Assert.Equal(2, episodes.Count);
        Assert.Equal(PeriscopeVerdict.Corrected, episodes[0].Verdict);
        Assert.Equal("no, keep the switch and cache instead", episodes[0].Feedback);
        Assert.Equal(PeriscopeVerdict.Accepted, episodes[1].Verdict);
        Assert.Equal(PeriscopeSignal.Followup, episodes[1].Signal);
        Assert.Equal(1, episodes[1].CorrectionOf); // the accepted answer is linked to the one it fixed: a preference pair
        Assert.NotNull(episodes[1].AcceptedAt);
        // What the model saw ends with the question; the tool work is kept as steps; the answer is the response.
        Assert.Equal("user", episodes[0].Messages[^1].Role);
        Assert.Equal(["assistant", "tool"], episodes[0].Steps.Select(s => s.Role));
        Assert.Equal("read_file", episodes[0].Steps[0].ToolCalls?[0].Name);
        Assert.Equal("Use a lookup table.", episodes[0].Response);

        // On disk, one JSON object per line, in the shape Periscope reads.
        var lines = File.ReadAllText(capture.File).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var second = JsonDocument.Parse(lines[1]);
        var root = second.RootElement;
        Assert.Equal("periscope.trace/1", root.GetProperty("format").GetString());
        Assert.Equal("accepted", root.GetProperty("verdict").GetString());
        Assert.Equal(1, root.GetProperty("correction_of").GetInt32());
        Assert.Equal("Cached the switch result.", root.GetProperty("response").GetString());
        Assert.Equal(JsonValueKind.String, root.GetProperty("accepted_at").ValueKind);
        var messages = root.GetProperty("messages");
        Assert.Equal("user", messages[messages.GetArrayLength() - 1].GetProperty("role").GetString());
        // A value that isn't there is left out, as Swift's encoder leaves it out.
        using var first = JsonDocument.Parse(lines[0]);
        Assert.False(first.RootElement.TryGetProperty("correction_of", out _));

        // A later run picks the file back up and keeps numbering turns.
        var again = new PeriscopeChatCapture("chat-1", _folder.Path);
        Assert.Equal(2, again.Episodes.Count);
        again.Record("Parser", "qwen3.5-27b", "Spark", Transcript("now docs", "Added docs."), "Added docs.");
        Assert.Equal(3, again.Episodes[^1].Turn);
        Assert.Null(again.Episodes[^1].CorrectionOf);
    }

    [Fact]
    public void ExplicitMarksAndGoals()
    {
        var capture = new PeriscopeChatCapture("chat-2", _folder.Path);
        Assert.False(capture.Mark(PeriscopeVerdict.Accepted)); // nothing to mark yet
        capture.Record("T", "glm-5", "Z.ai", Transcript("q1", "a1"), "a1");
        capture.Record("T", "glm-5", "Z.ai", Transcript("q2", "a2"), "a2");
        // The reply's menu marks the answer it was opened on, not only the last.
        Assert.True(capture.Mark(PeriscopeVerdict.Accepted, note: "great answer", response: "a1"));
        Assert.Equal(PeriscopeVerdict.Accepted, capture.Episodes[0].Verdict);
        Assert.Equal(PeriscopeSignal.Explicit, capture.Episodes[0].Signal);
        Assert.Equal("great answer", capture.Episodes[0].Feedback);
        // A goal that ends complete accepts its last answer, unless the person already judged it.
        capture.GoalCompleted();
        Assert.Equal(PeriscopeVerdict.Accepted, capture.Episodes[1].Verdict);
        Assert.Equal(PeriscopeSignal.GoalComplete, capture.Episodes[1].Signal);
        capture.Mark(PeriscopeVerdict.Corrected, note: "actually no");
        capture.GoalCompleted();
        Assert.Equal(PeriscopeVerdict.Corrected, capture.Episodes[1].Verdict);
        // An empty answer isn't recorded.
        Assert.Null(capture.Record("T", "glm-5", "Z.ai", [], "  "));
    }

    [Fact]
    public void AutomaticMessagesAndLongContextAreLeftOut()
    {
        var prior = new List<LlmMessage>();
        for (var i = 0; i < 60; i++)
        {
            prior.Add(LlmMessage.User($"question {i} " + new string('x', 2_000)));
            prior.Add(LlmMessage.Assistant($"answer {i}"));
        }
        prior.Add(new LlmMessage(MessageRole.User, "[Automatic message: you have used your whole step budget.]") { ImageSource = "step limit" });
        var (context, _) = PeriscopeCapture.Split(Transcript("final question", "done", prior));
        Assert.True(context.Count <= PeriscopeCapture.MaxContextMessages);
        Assert.True(context.Sum(m => m.Content.Length) <= PeriscopeCapture.MaxContextLength + 10_000);
        Assert.Equal("final question", context[^1].Content);
        Assert.DoesNotContain(context, m => m.Content.Contains("Automatic message", StringComparison.Ordinal));
        // A huge tool result is cut.
        var big = PeriscopeCapture.Messages([LlmMessage.ToolOutput("c", "grep", new string('y', 50_000))]);
        Assert.True(big[0].Content.Length < 7_000);
        Assert.Contains("44,000 characters cut", big[0].Content);
    }

    [Fact]
    public void WhatThePersonSentWhileTheAgentWorkedIsTheirs()
    {
        // Windows marks a message typed into a running turn as "steering": it is the person's, so it stays in the context.
        var transcript = new List<LlmMessage>
        {
            LlmMessage.User("build the parser"),
            new(MessageRole.User, "and keep the old API") { ImageSource = "steering" },
            LlmMessage.Assistant("Done, old API kept."),
        };
        var (context, steps) = PeriscopeCapture.Split(transcript);
        Assert.Equal(["build the parser", "and keep the old API"], context.Select(m => m.Content));
        Assert.Empty(steps);
    }

    [Fact]
    public async Task ChangesQueuedFromAnotherThreadLandInOrder()
    {
        var capture = new PeriscopeChatCapture("chat-3", _folder.Path);
        _ = capture.Enqueue(() => capture.Record("T", "qwen3", "Spark", Transcript("q", "a"), "a"));
        _ = capture.Enqueue(() => capture.Heard("thanks"));
        await capture.Flush().WaitAsync(TimeSpan.FromSeconds(10));
        var episode = Assert.Single(new PeriscopeChatCapture("chat-3", _folder.Path).Episodes);
        Assert.Equal(PeriscopeVerdict.Accepted, episode.Verdict);
        Assert.Equal("thanks", episode.Feedback);
    }
}
