using System.Net.Http;
using Vision.Core;

namespace Vision.App.Tests;

// MARK: - Status replies, answered apart from the scripted conversation
//
// A message sent into a running turn that the agent hasn't read within a few seconds gets a status reply (AgentHost.StatusReply.cs).
// Those requests go to StatusScript and count only in StatusSeen, so a test's script, its request numbers and Seen are the same
// as without them. Unless a test says otherwise the server can't answer them, and a message the agent will read is left as it
// was.

public sealed partial class FakeModelServer
{
    private readonly List<SeenRequest> _statusSeen = [];
    private Func<SeenRequest, FakeReply> _statusScript = _ => new FakeReply.Http(503, """{"error":{"message":"busy"}}""");

    /// <summary>A status reply's request, told apart by its system prompt.</summary>
    public static bool IsStatusReply(SeenRequest request) => request.System.StartsWith(StatusReply.PromptStart, StringComparison.Ordinal);

    /// <summary>How status replies are answered (a failure unless a test says otherwise).</summary>
    public Func<SeenRequest, FakeReply> StatusScript
    {
        get
        {
            lock (_lock) return _statusScript;
        }
        set
        {
            lock (_lock) _statusScript = value;
        }
    }

    /// <summary>The status reply requests seen, oldest first.</summary>
    public IReadOnlyList<SeenRequest> StatusSeen
    {
        get
        {
            lock (_lock) return [.. _statusSeen];
        }
    }

    private async Task<HttpResponseMessage> AnswerStatusAsync(SeenRequest seen, CancellationToken cancellationToken)
    {
        Func<SeenRequest, FakeReply> script;
        lock (_lock)
        {
            _statusSeen.Add(seen);
            script = _statusScript;
        }
        switch (script(seen))
        {
            case FakeReply.Text text:
                return Respond(200, Sse(text.Content));
            case FakeReply.Http http:
                return Respond(http.Status, http.Body, "application/json");
            case FakeReply.Transport:
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
            case FakeReply.Slow slow:
                await Task.Delay(slow.Delay, cancellationToken);
                return Respond(200, Sse(slow.Content));
            case FakeReply.Gated gated:
                await gated.Gate.WaitAsync(cancellationToken);
                return Respond(200, Sse(gated.Content));
            default:
                throw new InvalidOperationException("a status reply is answered with text");
        }
    }
}
