using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>Answers ElevenLabs and Meshy from a table — a queue of answers per "host/path", the last one repeating — and
/// keeps what each request carried, as Vision for macOS's IntegrationStub does. Nothing reaches the network.</summary>
public sealed class IntegrationStub
{
    public sealed record Answer(int Status, byte[] Body, string Type, IReadOnlyDictionary<string, string>? Headers = null)
    {
        public static Answer Json(int status, string text, IReadOnlyDictionary<string, string>? headers = null) =>
            new(status, Encoding.UTF8.GetBytes(text), "application/json", headers);

        public static Answer Bytes(byte[] data, string type) => new(200, data, type);
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<Answer>> _answers = new(StringComparer.Ordinal);

    public FakeHttpHandler Handler { get; }

    public IntegrationStub(Dictionary<string, Answer[]>? table = null)
    {
        Handler = new FakeHttpHandler(Respond);
        foreach (var (route, answers) in table ?? []) _answers[route] = new Queue<Answer>(answers);
    }

    /// <summary>Every request seen, in order.</summary>
    public IReadOnlyList<FakeHttpHandler.Recorded> Requests => Handler.Requests;

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var url = request.RequestUri!;
        var route = url.Host + url.AbsolutePath;
        Answer answer;
        lock (_lock)
        {
            if (!_answers.TryGetValue(route, out var queue) || queue.Count == 0)
                answer = Answer.Json(404, """{"message":"no such route in the stub"}""");
            else
                answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
        }
        var response = new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new ByteArrayContent(answer.Body) };
        response.Content.Headers.TryAddWithoutValidation("Content-Type", answer.Type);
        foreach (var (name, value) in answer.Headers ?? new Dictionary<string, string>()) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    /// <summary>A recorded request's body as JSON.</summary>
    public static JsonObject Body(FakeHttpHandler.Recorded request) => JsonNode.Parse(request.Body) as JsonObject ?? new JsonObject();
}

/// <summary>A clock tests move themselves.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _now;
    }

    public void Advance(TimeSpan by)
    {
        lock (_lock) _now += by;
    }
}

/// <summary>Records permission questions and answers them all the same way.</summary>
public sealed class AskLog(bool allow = true)
{
    private readonly Lock _lock = new();
    private readonly List<(string Id, string Name, string Detail)> _asked = [];

    public IReadOnlyList<(string Id, string Name, string Detail)> All
    {
        get
        {
            lock (_lock) return [.. _asked];
        }
    }

    /// <summary>Runs before the answer (a slow user, say).</summary>
    public Action? OnAsk { get; init; }

    public PermissionGate Gate => (id, name, detail) =>
    {
        lock (_lock) _asked.Add((id, name, detail));
        OnAsk?.Invoke();
        return Task.FromResult(allow);
    };
}

internal static class IntegrationTesting
{
    public const string ElevenKey = "sk_el_0123456789abcdef0123";
    public const string MeshyKey = "msy_live_abcdef0123456789";

    /// <summary>Keys in a store of their own (never Credential Manager, never another test's).</summary>
    public static IntegrationKeys Keys(bool eleven = true, bool meshy = true)
    {
        var keys = new IntegrationKeys(new MemoryCredentialStore());
        if (eleven) keys.SetKey(ElevenKey, Integration.ElevenLabs);
        if (meshy) keys.SetKey(MeshyKey, Integration.Meshy);
        return keys;
    }

    /// <summary>A context in <paramref name="root"/> whose permission questions go to <paramref name="asked"/>.</summary>
    public static ToolContext ContextFor(string root, PermissionPreset preset, AskLog? asked = null) => new()
    {
        Workspace = root,
        Policy = new PermissionPolicy(preset, root),
        Client = new ScriptedClient(),
        Registry = new ToolRegistry([]),
        RequestPermission = (asked ?? new AskLog()).Gate,
    };

    public static void NoKeyAnywhere(string text)
    {
        Assert.DoesNotContain(ElevenKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(MeshyKey, text, StringComparison.Ordinal);
    }

    /// <summary>A sleep that waits for nothing, recording what it was asked to wait.</summary>
    public static Func<TimeSpan, CancellationToken, Task> NoSleep(List<TimeSpan>? waits = null, ManualClock? clock = null) => (wait, _) =>
    {
        if (waits is not null)
        {
            lock (waits) waits.Add(wait);
        }
        clock?.Advance(wait);
        return Task.CompletedTask;
    };
}
