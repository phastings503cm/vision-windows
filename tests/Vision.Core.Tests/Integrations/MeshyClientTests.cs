using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using static Vision.Core.Tests.IntegrationTests.IntegrationTesting;
using Answer = Vision.Core.Tests.IntegrationTests.IntegrationStub.Answer;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>Meshy: API v2 in one call, the key only to Meshy's API (never to the asset host), the balance, and following a
/// task to its end. Vision for macOS's IntegrationsTests, Meshy part, and what the Windows port adds (a 429 while polling,
/// a wait that runs out).</summary>
public sealed class MeshyClientTests
{
    [Fact]
    public async Task RequestsUseAPIv2AndOneCallTextTo3D()
    {
        var client = new MeshyClient(MeshyKey);
        using var balance = client.BalanceRequest();
        Assert.Equal("https://api.meshy.ai/openapi/v2/balance", balance.RequestUri!.ToString());
        Assert.Equal($"Bearer {MeshyKey}", balance.Headers.Authorization!.ToString());

        using var text = client.CreateRequest(new MeshyJob(new MeshySource.Text("a red fox"), TexturePrompt: "autumn fur", Format: MeshyFormat.Fbx));
        Assert.Equal("https://api.meshy.ai/openapi/v2/text-to-3d", text.RequestUri!.ToString());
        var body = JsonNode.Parse(await text.Content!.ReadAsStringAsync())!.AsObject();
        Assert.False(body.ContainsKey("mode")); // no deprecated preview/refine mode
        Assert.False(body.ContainsKey("art_style")); // ignored by Meshy, so not sent
        Assert.Equal("a red fox", (string?)body["prompt"]);
        Assert.Equal("latest", (string?)body["ai_model"]);
        Assert.True((bool)body["should_texture"]!);
        Assert.Equal("meshy-7", (string?)body["texture_model"]);
        Assert.Equal("autumn fur", (string?)body["texture_prompt"]);
        Assert.Equal(["fbx"], body["target_formats"]!.AsArray().Select(n => (string?)n));
        Assert.Equal(body.Select(p => p.Key).Order(StringComparer.Ordinal), body.Select(p => p.Key)); // keys sorted, as the Mac sends them

        var bare = new MeshyJob(new MeshySource.Image("https://example.com/fox.png"), Texture: false);
        using var image = client.CreateRequest(bare);
        Assert.Equal("/openapi/v2/image-to-3d", image.RequestUri!.AbsolutePath);
        var imageBody = JsonNode.Parse(await image.Content!.ReadAsStringAsync())!.AsObject();
        Assert.Equal("https://example.com/fox.png", (string?)imageBody["image_url"]);
        Assert.False(imageBody.ContainsKey("texture_model")); // no texture model for a bare mesh
        Assert.False(imageBody.ContainsKey("model_type")); // v2 refuses model_type
        Assert.Equal(20, bare.EstimatedCredits);
        Assert.Equal(30, new MeshyJob(new MeshySource.Text("x")).EstimatedCredits);
        Assert.Equal(15, new MeshyJob(new MeshySource.Text("x"), "meshy-6-lite").EstimatedCredits);
        Assert.Equal(5, new MeshyJob(new MeshySource.Text("x"), "meshy-6-lite", Texture: false).EstimatedCredits);
        var pbr = new MeshyJob(new MeshySource.Text(new string('p', 900)), Pbr: true).Body();
        Assert.True((bool)pbr["enable_pbr"]!);
        Assert.Equal(800, ((string?)pbr["prompt"])!.Length);

        using var download = MeshyClient.DownloadRequest(new Uri("https://assets.meshy.ai/fox.glb?Expires=1"));
        Assert.Null(download.Headers.Authorization); // the key never goes to the asset host
        using var task = client.TaskRequest("a b/c");
        Assert.Equal("/openapi/v2/tasks/a%20b%2Fc", task.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task BalanceReadsTheCredits()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var stub = new IntegrationStub(new()
            {
                ["api.meshy.ai/openapi/v2/balance"] =
                    [Answer.Json(200, """{"balance":1200,"monthly_credits":1000,"permanent_credits":200,"monthly_resets_at":1798761600000}""")],
            });
            var check = await IntegrationCheck.RunAsync(Integration.Meshy, MeshyKey, stub.Handler);
            Assert.True(check.Ok);
            Assert.StartsWith("1,200 credits (1,000 monthly, 200 kept) · monthly credits reset ", check.Message, StringComparison.Ordinal);
            Assert.Equal($"Bearer {MeshyKey}", stub.Requests.Single().Headers["Authorization"]);
            Assert.Equal("5 credits", new MeshyBalance(5).Summary);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task ABalanceWithoutABalanceIsAnError()
    {
        var stub = new IntegrationStub(new() { ["api.meshy.ai/openapi/v2/balance"] = [Answer.Json(200, """{"monthly_credits":3}""")] });
        var check = await IntegrationCheck.RunAsync(Integration.Meshy, MeshyKey, stub.Handler);
        Assert.Equal(new IntegrationCheck(false, "Meshy's balance answer had no balance in it."), check);
    }

    [Fact]
    public async Task WaitingFollowsTheTaskToTheEndAndReportsProgress()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/tasks/t-1"] =
            [
                Answer.Json(200, """{"id":"t-1","status":"PENDING","progress":0}""", new Dictionary<string, string> { ["Retry-After"] = "2" }),
                Answer.Json(200, """{"id":"t-1","status":"IN_PROGRESS","progress":45}"""),
                Answer.Json(200, """{"id":"t-1","status":"SUCCEEDED","progress":100,"consumed_credits":30,"output":{"model_urls":{"glb":"https://assets.meshy.ai/t-1.glb"}}}"""),
            ],
        });
        var waits = new List<TimeSpan>();
        var client = new MeshyClient(MeshyKey, stub.Handler, NoSleep(waits));
        var seen = new List<int>();
        var task = await client.WaitAsync("t-1", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60), seen.Add);
        Assert.Equal(MeshyStatus.Succeeded, task.Status);
        Assert.Equal("https://assets.meshy.ai/t-1.glb", task.ModelUrls["glb"].ToString());
        Assert.Equal(30, task.ConsumedCredits);
        Assert.Equal([0, 45, 100], seen);
        // Meshy's Retry-After sets the pace, 5 s when it doesn't say.
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], waits);
    }

    [Fact]
    public async Task ARateLimitWhilePollingWaitsAndCarriesOn()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/tasks/t-2"] =
            [
                Answer.Json(429, """{"message":"Too many requests"}"""),
                Answer.Json(200, """{"id":"t-2","status":"SUCCEEDED","progress":100}"""),
            ],
        });
        var waits = new List<TimeSpan>();
        var task = await new MeshyClient(MeshyKey, stub.Handler, NoSleep(waits)).WaitAsync("t-2", null, TimeSpan.FromSeconds(60));
        Assert.Equal(MeshyStatus.Succeeded, task.Status);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], waits); // 10 s after a 429
    }

    [Fact]
    public async Task AWaitThatRunsOutNamesTheTaskToPickUp()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/tasks/t-3"] = [Answer.Json(200, """{"id":"t-3","status":"IN_PROGRESS","progress":40}""")],
        });
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var waits = new List<TimeSpan>();
        var client = new MeshyClient(MeshyKey, stub.Handler, NoSleep(waits, clock), time: clock);
        var error = await Assert.ThrowsAsync<IntegrationException>(() => client.WaitAsync("t-3", TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(60)));
        Assert.Equal("Meshy task t-3 wasn't finished after 60 s (40% done). It keeps running on Meshy's side: call again with task_id \"t-3\" to pick it up without paying again.",
            error.Message);
        // Never more than 30 s at once; then every 5 s until more than 60 s have gone by (at 65 s).
        Assert.Equal([TimeSpan.FromSeconds(30), .. Enumerable.Repeat(TimeSpan.FromSeconds(5), 7)], waits);
    }

    [Fact]
    public void AFailedTaskReadsItsError()
    {
        var task = MeshyClient.ParseTask(Encoding.UTF8.GetBytes("""{"id":"t","status":"FAILED","progress":10,"task_error":{"message":"prompt rejected"}}"""));
        Assert.Equal(MeshyStatus.Failed, task!.Status);
        Assert.Equal("prompt rejected", task.Error);
        Assert.Equal(10, task.Progress);
        // The legacy shape, with the results at the top.
        var legacy = MeshyClient.ParseTask(Encoding.UTF8.GetBytes("""{"id":"t","status":"succeeded","model_urls":{"OBJ":"https://a/x.obj","mtl":"https://a/x.mtl"}}"""));
        Assert.Equal(MeshyStatus.Succeeded, legacy!.Status);
        Assert.Equal(["mtl", "obj"], legacy.ModelUrls.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("no good", MeshyClient.ParseTask(Encoding.UTF8.GetBytes("""{"id":"t","status":"WEIRD","task_error":"no good"}"""))!.Error);
        Assert.Equal(MeshyStatus.Pending, MeshyClient.ParseTask(Encoding.UTF8.GetBytes("""{"id":"t","status":"WEIRD"}"""))!.Status);
        Assert.Null(MeshyClient.ParseTask(Encoding.UTF8.GetBytes("""{"status":"FAILED"}""")));
    }

    [Fact]
    public async Task ATaskIdComesFromEitherShapeOfAnswer()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/text-to-3d"] =
            [
                Answer.Json(202, """{"result":"legacy-1"}""", new Dictionary<string, string> { ["Retry-After"] = "7" }),
                Answer.Json(202, """{"status":"PENDING"}"""),
            ],
        });
        var client = new MeshyClient(MeshyKey, stub.Handler);
        var started = await client.CreateAsync(new MeshyJob(new MeshySource.Text("a chair")));
        Assert.Equal(("legacy-1", (TimeSpan?)TimeSpan.FromSeconds(7)), started);
        var nothing = await Assert.ThrowsAsync<IntegrationException>(() => client.CreateAsync(new MeshyJob(new MeshySource.Text("a chair"))));
        Assert.Equal("Meshy started nothing: its answer had no task id.", nothing.Message);
    }

    [Fact]
    public async Task AnEmptyModelFileIsAnError()
    {
        var stub = new IntegrationStub(new() { ["assets.meshy.ai/x.glb"] = [Answer.Bytes([], "model/gltf-binary")] });
        var error = await Assert.ThrowsAsync<IntegrationException>(() => new MeshyClient(MeshyKey, stub.Handler).DownloadAsync(new Uri("https://assets.meshy.ai/x.glb")));
        Assert.Equal("Meshy's model file came back empty.", error.Message);
        Assert.False(stub.Requests.Single().Headers.ContainsKey("Authorization"));
    }
}
