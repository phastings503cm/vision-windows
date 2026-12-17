using System.Text;
using static Vision.Core.Tests.IntegrationTests.IntegrationTesting;
using Answer = Vision.Core.Tests.IntegrationTests.IntegrationStub.Answer;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>meshy_generate_3d: a model made and saved in the project after one question that says what it costs, nothing
/// started when the answer is no or in Plan mode, a project picture sent as data, what Meshy would refuse caught first, and
/// a task picked up again without starting a new one. Vision for macOS's IntegrationsTests, 3D tool part, and what the
/// Windows port adds (an .mtl beside an existing one, a slow permission answer, the watchdog).</summary>
public sealed class MeshyToolTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-meshy-tool");

    public void Dispose() => _root.Dispose();

    private static string Args(object value) => Vision.Core.Tests.Args.Json(value);

    private static MeshyGenerate3DTool Tool(IntegrationStub stub, ManualClock? clock = null) =>
        new(Keys(), stub.Handler, NoSleep(clock: clock), clock);

    [Fact]
    public async Task MakesAModelAndSavesItInTheProject()
    {
        var glb = Encoding.UTF8.GetBytes("glTF-binary");
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/text-to-3d"] = [Answer.Json(202, """{"id":"task-9","status":"PENDING","output":null}""")],
            ["api.meshy.ai/openapi/v2/tasks/task-9"] =
            [
                Answer.Json(200, """{"id":"task-9","status":"IN_PROGRESS","progress":50}"""),
                Answer.Json(200, """{"id":"task-9","status":"SUCCEEDED","progress":100,"consumed_credits":30,"output":{"model_urls":{"glb":"https://assets.meshy.ai/task-9/model.glb?sig=1"}}}"""),
            ],
            ["assets.meshy.ai/task-9/model.glb"] = [Answer.Bytes(glb, "model/gltf-binary")],
        });
        var asked = new AskLog();
        var result = await Tool(stub).ExecuteAsync(Args(new { prompt = "A low-poly treasure chest" }), ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, asked),
            CancellationToken.None);

        var file = _root["generated/3d/a-low-poly-treasure-chest.glb"];
        Assert.True(File.Exists(file), result.Output);
        Assert.Equal(glb, File.ReadAllBytes(file));
        Assert.Contains("Started Meshy task task-9 (latest, textured, glb).", result.Output, StringComparison.Ordinal);
        Assert.Contains("Progress: 50% → 100%", result.Output, StringComparison.Ordinal);
        Assert.Contains($"Saved the model to {Path.Combine("generated", "3d", "a-low-poly-treasure-chest.glb")} (11 bytes).", result.Output, StringComparison.Ordinal);
        Assert.EndsWith("Meshy credits used: 30.", result.Output, StringComparison.Ordinal);
        Assert.Equal(["a-low-poly-treasure-chest.glb"], result.Files.Select(f => Path.GetFileName(f.Path)));
        // Spending credits asks first, and says what it costs.
        var question = Assert.Single(asked.All);
        Assert.Equal("meshy_generate_3d", question.Name);
        Assert.Contains("30 Meshy credits", question.Detail, StringComparison.Ordinal);
        Assert.Contains("from “A low-poly treasure chest”", question.Detail, StringComparison.Ordinal);
        Assert.EndsWith($", and save it to {file}", question.Detail, StringComparison.Ordinal);
        // The key went to Meshy's API, not to the asset host.
        var asset = stub.Requests.Single(r => r.Url.Host == "assets.meshy.ai");
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        Assert.All(stub.Requests.Where(r => r.Url.Host == "api.meshy.ai"), r => Assert.Equal($"Bearer {MeshyKey}", r.Headers["Authorization"]));
        NoKeyAnywhere(result.Output);
    }

    [Fact]
    public async Task StartsNothingWhenTheUserSaysNoOrInPlanMode()
    {
        var stub = new IntegrationStub();
        var declined = await Tool(stub).ExecuteAsync(Args(new { prompt = "a chair" }), ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, new AskLog(allow: false)),
            CancellationToken.None);
        Assert.Equal("Error: the user declined. Don't try again — ask what they would like instead.", declined.Output);
        var planAsked = new AskLog();
        var plan = await Tool(stub).ExecuteAsync(Args(new { prompt = "a chair" }), ContextFor(_root.Path, PermissionPreset.Plan, planAsked), CancellationToken.None);
        Assert.Equal("Error: plan mode makes nothing and spends nothing. Put the 3D model in the plan instead.", plan.Output);
        Assert.Empty(planAsked.All);
        Assert.Empty(stub.Requests); // no task was started, no credits spent
    }

    [Fact]
    public async Task FullAccessDoesntAsk()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/text-to-3d"] = [Answer.Json(202, """{"id":"t"}""")],
            ["api.meshy.ai/openapi/v2/tasks/t"] = [Answer.Json(200, """{"id":"t","status":"SUCCEEDED","progress":100,"output":{"model_urls":{"glb":"https://assets.meshy.ai/t.glb"}}}""")],
            ["assets.meshy.ai/t.glb"] = [Answer.Bytes([1], "model/gltf-binary")],
        });
        var asked = new AskLog();
        var result = await Tool(stub).ExecuteAsync(Args(new { prompt = "a chair", texture = false }), ContextFor(_root.Path, PermissionPreset.FullAccess, asked),
            CancellationToken.None);
        Assert.Empty(asked.All);
        Assert.Contains("(latest, no texture, glb)", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("credits used", result.Output, StringComparison.Ordinal); // Meshy didn't say
        Assert.True(File.Exists(_root["generated/3d/a-chair.glb"]));
    }

    [Fact]
    public async Task SendsAProjectPictureAsADataUri()
    {
        File.WriteAllBytes(_root["sketch.png"], [0x89, 0x50, 0x4E, 0x47]);
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/image-to-3d"] = [Answer.Json(202, """{"id":"img-1"}""")],
            ["api.meshy.ai/openapi/v2/tasks/img-1"] = [Answer.Json(200, """{"id":"img-1","status":"FAILED","progress":0,"task_error":{"message":"no object found"}}""")],
        });
        var asked = new AskLog();
        var result = await Tool(stub).ExecuteAsync(Args(new { image = "sketch.png" }), ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, asked), CancellationToken.None);
        var create = stub.Requests.Single(r => r.Url.AbsolutePath.EndsWith("image-to-3d", StringComparison.Ordinal));
        Assert.Equal("data:image/png;base64,iVBORw==", (string?)IntegrationStub.Body(create)["image_url"]);
        Assert.Contains($"from {_root["sketch.png"]} (sent to Meshy)", asked.All.Single().Detail, StringComparison.Ordinal);
        Assert.Contains("Error: the Meshy task ended failed: no object found. Meshy refunds the credits of a failed task.", result.Output, StringComparison.Ordinal);
        Assert.Contains("refunds", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_root["generated"]));
        Assert.Empty(result.Files);
    }

    [Fact]
    public async Task RejectsWhatMeshyWouldRefuse()
    {
        var stub = new IntegrationStub();
        var tool = Tool(stub);
        var full = ContextFor(_root.Path, PermissionPreset.FullAccess);
        Assert.Equal("Error: text-to-3d needs a prompt describing the object.", (await tool.ExecuteAsync(Args(new { mode = "text-to-3d" }), full, CancellationToken.None)).Output);
        Assert.Equal("Error: image-to-3d needs image (a file path or an https URL).", (await tool.ExecuteAsync(Args(new { mode = "image" }), full, CancellationToken.None)).Output);
        Assert.Equal("Error: mode is text-to-3d or image-to-3d.", (await tool.ExecuteAsync(Args(new { mode = "sculpt", prompt = "x" }), full, CancellationToken.None)).Output);
        var http = await tool.ExecuteAsync(Args(new { image = "http://example.com/a.png" }), full, CancellationToken.None);
        Assert.Equal("Error: Meshy needs an https URL for a picture; http isn't accepted.", http.Output);
        var gif = await tool.ExecuteAsync(Args(new { image = "a.gif" }), full, CancellationToken.None);
        Assert.Equal("Error: Meshy takes jpg, png or webp pictures; a.gif is none of those.", gif.Output);
        var missing = await tool.ExecuteAsync(Args(new { image = "gone.jpg" }), full, CancellationToken.None);
        Assert.Equal($"Error: There's no file at {_root["gone.jpg"]}.", missing.Output);
        File.WriteAllBytes(_root["empty.webp"], []);
        Assert.Equal("Error: empty.webp couldn't be read.", (await tool.ExecuteAsync(Args(new { image = "empty.webp" }), full, CancellationToken.None)).Output);
        using (var big = File.Create(_root["huge.jpg"])) big.SetLength(MeshyGenerate3DTool.MaxPictureBytes + 1);
        Assert.Equal("Error: huge.jpg is over Meshy's 20 MB limit for a picture.", (await tool.ExecuteAsync(Args(new { image = "huge.jpg" }), full, CancellationToken.None)).Output);
        Assert.Empty(stub.Requests);
        var noKey = await new MeshyGenerate3DTool(Keys(meshy: false)).ExecuteAsync(Args(new { prompt = "x" }), full, CancellationToken.None);
        Assert.Equal("Error: no Meshy key is saved. Ask the user to add one in Settings › Integrations.", noKey.Output);

        Assert.Equal(MeshyGenerate3DTool.MaxTimeoutSeconds, MeshyGenerate3DTool.Timeout(Args(new { timeout_seconds = 99_999 })));
        Assert.Equal(600, MeshyGenerate3DTool.Timeout("{}"));
        Assert.Equal(60, MeshyGenerate3DTool.Timeout(Args(new { timeout_seconds = 5 })));
    }

    [Fact]
    public async Task PickingATaskUpAgainDoesNotStartANewOne()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/tasks/old-1"] = [Answer.Json(200, """{"id":"old-1","status":"SUCCEEDED","progress":100,"output":{"model_urls":{"usdz":"https://assets.meshy.ai/old.usdz"}}}""")],
            ["assets.meshy.ai/old.usdz"] = [Answer.Bytes([7], "model/vnd.usdz+zip")],
        });
        var asked = new AskLog();
        var result = await Tool(stub).ExecuteAsync(Args(new { task_id = "old-1", format = "usdz", path = "assets/ship.usdz" }),
            ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, asked), CancellationToken.None);
        Assert.True(File.Exists(_root["assets/ship.usdz"]), result.Output);
        Assert.StartsWith("Picking up Meshy task old-1.", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(stub.Requests, r => r.Method == HttpMethod.Post); // no new task
        Assert.Empty(asked.All); // picking up costs nothing, and the file goes inside the project

        // Picked up in Plan mode: only the write is asked about, as a download.
        var planAsked = new AskLog(allow: false);
        var plan = await Tool(stub).ExecuteAsync(Args(new { task_id = "old-1", format = "usdz" }), ContextFor(_root.Path, PermissionPreset.Plan, planAsked), CancellationToken.None);
        Assert.StartsWith("Error: the user declined", plan.Output, StringComparison.Ordinal);
        Assert.StartsWith("Download a Meshy model and save it to ", planAsked.All.Single().Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFormatTheTaskDidntMakeSaysWhichItHas()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/tasks/old-2"] =
                [Answer.Json(200, """{"id":"old-2","status":"SUCCEEDED","progress":100,"output":{"model_urls":{"glb":"https://a/x.glb","fbx":"https://a/x.fbx","mtl":"https://a/x.mtl","pre_remeshed_glb":"https://a/p.glb"}}}""")],
        });
        var result = await Tool(stub).ExecuteAsync(Args(new { task_id = "old-2", format = "stl" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.EndsWith("Error: the task made no .stl file (it has: fbx, glb). Call again with the same task_id and one of those formats.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnObjBringsItsMaterialsWithoutReplacingAFile()
    {
        _root.Write("generated/3d/a-lamp.mtl", "mine");
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/text-to-3d"] = [Answer.Json(202, """{"id":"o-1"}""")],
            ["api.meshy.ai/openapi/v2/tasks/o-1"] =
                [Answer.Json(200, """{"id":"o-1","status":"SUCCEEDED","progress":100,"output":{"model_urls":{"obj":"https://assets.meshy.ai/o.obj","mtl":"https://assets.meshy.ai/o.mtl"}}}""")],
            ["assets.meshy.ai/o.obj"] = [Answer.Bytes(Encoding.UTF8.GetBytes("v 0 0 0"), "text/plain")],
            ["assets.meshy.ai/o.mtl"] = [Answer.Bytes(Encoding.UTF8.GetBytes("newmtl x"), "text/plain")],
        });
        var result = await Tool(stub).ExecuteAsync(Args(new { prompt = "a lamp", format = "obj" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.Equal("mine", File.ReadAllText(_root["generated/3d/a-lamp.mtl"]));
        Assert.Equal("newmtl x", File.ReadAllText(_root["generated/3d/a-lamp-2.mtl"]));
        Assert.Contains($"and its materials to {Path.Combine("generated", "3d", "a-lamp-2.mtl")}.", result.Output, StringComparison.Ordinal);
        Assert.Equal(["a-lamp.obj", "a-lamp-2.mtl"], result.Files.Select(f => Path.GetFileName(f.Path)));
    }

    [Fact]
    public async Task ASlowAnswerToTheQuestionComesOutOfTheWait()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/text-to-3d"] = [Answer.Json(202, """{"id":"slow-1"}""")],
            ["api.meshy.ai/openapi/v2/tasks/slow-1"] = [Answer.Json(200, """{"id":"slow-1","status":"IN_PROGRESS","progress":20}""")],
        });
        // The user takes 100 of the call's 120 s to answer: the wait gets the 30 s floor, not 120 s.
        var asked = new AskLog { OnAsk = () => clock.Advance(TimeSpan.FromSeconds(100)) };
        var result = await Tool(stub, clock).ExecuteAsync(Args(new { prompt = "a boat", timeout_seconds = 120 }),
            ContextFor(_root.Path, PermissionPreset.WorkspaceWrite, asked), CancellationToken.None);
        Assert.Contains("Meshy task slow-1 wasn't finished after 30 s (20% done)", result.Output, StringComparison.Ordinal);
        Assert.Contains("task_id \"slow-1\"", result.Output, StringComparison.Ordinal);
        Assert.Contains("Progress: 20%", result.Output, StringComparison.Ordinal);
        Assert.StartsWith("Started Meshy task slow-1", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoppingTheWaitStillNamesTheTask()
    {
        using var cts = new CancellationTokenSource();
        var stub = new IntegrationStub(new()
        {
            ["api.meshy.ai/openapi/v2/text-to-3d"] = [Answer.Json(202, """{"id":"stop-1"}""")],
            ["api.meshy.ai/openapi/v2/tasks/stop-1"] = [Answer.Json(200, """{"id":"stop-1","status":"IN_PROGRESS","progress":5}""")],
        });
        var polls = 0;
        var tool = new MeshyGenerate3DTool(Keys(), stub.Handler, (_, ct) =>
        {
            if (++polls == 2) cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var result = await tool.ExecuteAsync(Args(new { prompt = "a boat" }), ContextFor(_root.Path, PermissionPreset.FullAccess), cts.Token);
        Assert.Equal("Started Meshy task stop-1 (latest, textured, glb).\nStopped waiting (cancelled). The task may still finish on Meshy's side: task_id stop-1.",
            result.Output);
    }

    [Fact]
    public async Task AModelLinkThatCantBeFetchedStillNamesTheTask()
    {
        // Meshy answers with a link HttpClient won't follow (not http or https): the answer says so and names the task to pick up.
        var handler = new FakeHttpHandler(request => request.RequestUri!.Scheme switch
        {
            "file" => throw new NotSupportedException("The 'file' scheme is not supported."),
            _ when request.RequestUri.AbsolutePath.EndsWith("/text-to-3d", StringComparison.Ordinal) => FakeHttpHandler.Json("""{"id":"f-1"}"""),
            _ => FakeHttpHandler.Json("""{"id":"f-1","status":"SUCCEEDED","progress":100,"output":{"model_urls":{"glb":"file:///etc/model.glb"}}}"""),
        });
        var result = await new MeshyGenerate3DTool(Keys(), handler, NoSleep())
            .ExecuteAsync(Args(new { prompt = "a cup" }), ContextFor(_root.Path, PermissionPreset.FullAccess), CancellationToken.None);
        Assert.EndsWith("Error: the model was made but couldn't be saved: Couldn't reach Meshy: The 'file' scheme is not supported. " +
                        "Call again with task_id f-1 to download it without paying again (Meshy keeps it for 3 days).", result.Output, StringComparison.Ordinal);
        Assert.Empty(result.Files);
    }

    [Fact]
    public void ALongWaitShowsEightStepsOfItsProgress()
    {
        var log = new MeshyGenerate3DTool.ProgressLog();
        Assert.Null(log.Line);
        foreach (var value in Enumerable.Range(0, 15)) log.Add(value * 5);
        Assert.Equal("Progress: 0% → 10% → 20% → 30% → 40% → 50% → 60% → 70%", log.Line);
        var few = new MeshyGenerate3DTool.ProgressLog();
        few.Add(0);
        few.Add(100);
        Assert.Equal("Progress: 0% → 100%", few.Line);
    }
}
