using System.Net.Http;
using Vision.Core;

namespace Vision.App.Tests;

// MARK: - Chat naming requests, answered apart from the scripted conversation
//
// With Name chats on (the default), a chat's model is asked for a title a few seconds after a turn. Those requests go to
// NamingScript and count only in NamingSeen, so a test's script, its request numbers and Seen are the same as without naming.

public sealed partial class FakeModelServer
{
    private readonly List<SeenRequest> _namingSeen = [];
    private Func<SeenRequest, FakeReply> _namingScript = _ => new FakeReply.Text("KEEP");

    /// <summary>A chat naming request (AgentHost.ChatNaming.cs), told apart by its system prompt.</summary>
    public static bool IsNaming(SeenRequest request) =>
        request.System.StartsWith(ChatNaming.NamePromptStart, StringComparison.Ordinal)
        || request.System.StartsWith(ChatNaming.KeepPromptStart, StringComparison.Ordinal);

    /// <summary>How naming requests are answered (KEEP unless a test says otherwise: a first name is then left as it was).</summary>
    public Func<SeenRequest, FakeReply> NamingScript
    {
        get
        {
            lock (_lock) return _namingScript;
        }
        set
        {
            lock (_lock) _namingScript = value;
        }
    }

    /// <summary>The naming requests seen, oldest first.</summary>
    public IReadOnlyList<SeenRequest> NamingSeen
    {
        get
        {
            lock (_lock) return [.. _namingSeen];
        }
    }

    private async Task<HttpResponseMessage> AnswerNamingAsync(SeenRequest seen, CancellationToken cancellationToken)
    {
        Func<SeenRequest, FakeReply> script;
        lock (_lock)
        {
            _namingSeen.Add(seen);
            script = _namingScript;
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
                throw new InvalidOperationException("a naming request is answered with text");
        }
    }
}
