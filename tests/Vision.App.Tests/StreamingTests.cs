using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Streamed text reaches the screen in batches (about 30 a second) and whole: the reply is one row with every chunk in
/// it, on screen before the turn is wrapped up (ported from the Mac's ChatResponsivenessTests and fb1e3a2).</summary>
public sealed class StreamingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-streaming-{Guid.NewGuid():N}");

    public StreamingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    [Fact]
    public void StreamedTextAppendsWhole()
    {
        var session = new SessionVM("s", "t", null);
        session.AppendDelta("Hello");
        session.AppendDelta(", ");
        session.AppendDelta("world");
        var reply = Assert.IsType<MessageEntryVM>(Assert.Single(session.Entries));
        Assert.True(reply.IsAssistant);
        Assert.Equal("Hello, world", reply.Text);
    }

    /// <summary>A model that streams its reply as <see cref="Chunks"/> separate deltas, one SSE event each.</summary>
    private sealed class ChunkedServer : HttpMessageHandler
    {
        public const int Chunks = 200;

        public static string Chunk(int i) => $"w{i} ";

        public static string Whole => string.Concat(Enumerable.Range(0, Chunks).Select(Chunk));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/models", StringComparison.Ordinal))
                return Respond("""{"data":[{"id":"stub-model","max_model_len":200000}]}""", "application/json");
            if (request.Content is not null) await request.Content.ReadAsStringAsync(cancellationToken);
            var body = new StringBuilder();
            for (var i = 0; i < Chunks; i++)
            {
                var delta = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = Chunk(i) } }) };
                body.Append("data: ").Append(delta.ToJsonString()).Append("\n\n");
            }
            body.Append("""data: {"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":100,"completion_tokens":200}}""").Append("\n\n");
            body.Append("data: [DONE]\n\n");
            return Respond(body.ToString(), "text/event-stream");
        }

        private static HttpResponseMessage Respond(string body, string type) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
    }

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.MemoryEnabled = false;
        config.ChatNamingMode = ChatNamingMode.Off;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = new ChunkedServer(),
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
        };
    }

    [Fact]
    public void AReplyOfManyChunksIsOneRowWithAllOfItBeforeTheTurnEnds() => UiThread.Run(async () =>
    {
        var project = Path.Combine(_dir, "p");
        Directory.CreateDirectory(project);
        var host = MakeHost();
        try
        {
            var vm = host.NewSession(project);
            string? atEnd = null;
            var replyRows = -1;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(SessionVM.Running) || vm.Running || atEnd is not null) return;
                var replies = vm.Entries.OfType<MessageEntryVM>().Where(m => m.IsAssistant).ToList();
                replyRows = replies.Count;
                atEnd = replies.LastOrDefault()?.Text ?? "";
            };
            host.Send("say it", vm.Id);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (atEnd is null)
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("the turn never ended");
                await Task.Delay(10);
            }
            Assert.Equal(1, replyRows);
            Assert.Equal(ChunkedServer.Whole, atEnd);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
