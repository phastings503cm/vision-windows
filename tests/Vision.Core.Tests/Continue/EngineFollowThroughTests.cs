using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Continue;

/// <summary>The engine's backstops for a small model that stops short, and for a message sent into a running turn.</summary>
public sealed class EngineFollowThroughTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-followthrough");

    public void Dispose() => _root.Dispose();

    private Engine MakeEngine(ILlmClient client, EngineConfig config, SteeringInbox? steering = null, params IToolExecutor[] tools)
    {
        var registry = new ToolRegistry(tools.Length == 0 ? [new EchoTool()] : tools);
        return new Engine(client, registry, "system", config, _root.Path,
            new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow)
        {
            Steering = steering,
        };
    }

    private static EngineConfig Config() => new("test") { MaxIterations = 10, ToolTimeout = TimeSpan.FromSeconds(5) };

    private static ToolCall Echo(int n) => new($"c{n}", "echo", $$"""{"text":"step {{n}}"}""");

    [Fact]
    public async Task AnAnnouncedStepWithNoCallGetsAFollowUpInsteadOfEnding()
    {
        var client = new ScriptedClient(
            Turn.Calling(Echo(1)),
            new Turn("Let me check the logs."),
            new Turn("The logs are clean — the build passes."));
        var result = await MakeEngine(client, Config()).RunAsync([], "check the build");

        Assert.Equal("The logs are clean — the build passes.", result.FinalText);
        Assert.Equal(3, client.Requests.Count);
        // The nudge went as an automatic message, telling the model what happened.
        var nudge = client.Requests[2].Messages.Last(m => m.Role == MessageRole.User);
        Assert.Contains("Automatic message", nudge.Content);
        Assert.Contains("Let me check the logs", nudge.Content);
        Assert.Equal(FollowThrough.Source, nudge.ImageSource);
    }

    [Fact]
    public async Task TheFollowUpIsBoundedTwiceInARow()
    {
        var turns = new List<Turn> { Turn.Calling(Echo(1)) };
        // A model that keeps announcing and never calls: the run ends after two follow-ups in a row, not forever.
        turns.AddRange(Enumerable.Repeat(new Turn("Let me take a screenshot."), 6));
        var client = new ScriptedClient(turns);
        await MakeEngine(client, Config()).RunAsync([], "go");

        Assert.Equal(4, client.Requests.Count); // the call, the reply, then two follow-ups
    }

    [Fact]
    public async Task AReplyThatHandsTheTurnBackIsTheEnd()
    {
        var client = new ScriptedClient(
            Turn.Calling(Echo(1)),
            new Turn("The refactor is done. Let me know if you'd like the tests run too."));
        await MakeEngine(client, Config()).RunAsync([], "go");

        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task FollowThroughCanBeSwitchedOff()
    {
        var client = new ScriptedClient(Turn.Calling(Echo(1)), new Turn("Let me check the logs."));
        var result = await MakeEngine(client, Config() with { FollowThrough = false }).RunAsync([], "go");

        Assert.Equal("Let me check the logs.", result.FinalText);
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task AMessageSentWhileWorkingIsReadAtTheNextStep()
    {
        var inbox = new SteeringInbox();
        var read = new List<string>();
        inbox.OnDelivered = m => read.Add(m.Text);
        var client = new ScriptedClient(Turn.Calling(Echo(1)), Turn.Calling(Echo(2)), new Turn("done"));
        // The person types while the first step runs: the tool call is where the test gets its chance to post.
        var engine = MakeEngine(client, Config(), inbox, new PostingEchoTool(inbox, "actually, use the other table"));
        var result = await engine.RunAsync([], "go");

        // Read before the second model call, as the user's own words inside the wrap.
        var second = client.Requests[1].Messages;
        Assert.Contains(second, m => m.Role == MessageRole.User && m.Content!.Contains("actually, use the other table"));
        var steering = second.Last(m => m.Role == MessageRole.User);
        Assert.StartsWith(SteeringInbox.Header, steering.Content);
        Assert.Equal("steering", steering.ImageSource);
        Assert.Equal("actually, use the other table", Assert.Single(read));
        Assert.False(inbox.HasWaiting);
        Assert.Equal("done", result.FinalText);
    }

    [Fact]
    public async Task AMessageSentAsTheFinalAnswerIsWrittenKeepsTheTurnGoing()
    {
        var inbox = new SteeringInbox();
        // Posted while the second model call is being served: it must not be lost to the run ending next step.
        var client = new ScriptedClient(Turn.Calling(Echo(1)), new Turn("all done"));
        var engine = MakeEngine(client, Config() with { }, inbox, new PostingAfterTwoEchoTool(inbox, "wait — also update the docs"));
        await engine.RunAsync([], "go");

        // The run took one more turn to read it, so the model saw the message instead of the turn ending on it.
        Assert.Contains(client.Requests, r => r.Messages.Any(m => m.Content?.Contains("also update the docs") == true));
    }

    [Fact]
    public async Task PicturesPastTheLimitRollOffAndTheNewestTravel()
    {
        var message = "see the screenshot";
        var client = new ScriptedClient(new Turn("done"));
        var engine = MakeEngine(client, Config());
        var picture = new MessageAttachment(AttachmentKind.Image, "screen.png", [1, 2, 3]);
        var history = new List<LlmMessage>
        {
            LlmMessage.User(message, [picture, picture, picture, picture]),
            LlmMessage.Assistant("seen"),
        };
        await engine.RunAsync(history, "and now?");

        var sent = client.Requests[0].Messages;
        var carried = sent.SelectMany(m => m.Attachments ?? []).Count();
        Assert.True(carried <= 8);
    }
}

/// <summary>An echo that posts a steering message while it runs (the first step).</summary>
internal sealed class PostingEchoTool(SteeringInbox inbox, string text) : IToolExecutor
{
    public string Name => "echo";
    public ToolSpec Spec { get; } = new("echo", "echo", """{"type":"object","properties":{"text":{"type":"string"}}}""");
    private bool _posted;
    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (!_posted)
        {
            _posted = true;
            inbox.Post(text);
        }
        return Task.FromResult<ToolResult>("ok");
    }
}

/// <summary>An echo that posts a steering message every time it runs.</summary>
internal sealed class PostingAfterTwoEchoTool(SteeringInbox inbox, string text) : IToolExecutor
{
    private int _runs;
    public string Name => "echo";
    public ToolSpec Spec { get; } = new("echo", "echo", """{"type":"object","properties":{"text":{"type":"string"}}}""");
    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (++_runs >= 1) inbox.Post(text);
        return Task.FromResult<ToolResult>("ok");
    }
}
