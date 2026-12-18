using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Vision.Core.Tests.Soak;

namespace Vision.Core.Tests;

/// <summary>The soak's model server over a real loopback socket: the routes, chunked SSE on keep-alive connections, the turn
/// script, every injected fault, pacing and Stop. What the soak (tests/Vision.App.Tests/Soak) builds on, checked in every
/// core run.</summary>
public sealed class SoakModelServerTests : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 })
    {
        Timeout = TimeSpan.FromSeconds(60),
    };

    private readonly List<SoakModelServer> _servers = [];

    public void Dispose()
    {
        _http.Dispose();
        foreach (var server in _servers) server.Stop();
    }

    private SoakModelServer Server(SoakFaults? faults = null, SoakScript script = SoakScript.Mixed, double tokensPerSecond = 0)
    {
        var server = new SoakModelServer(faults ?? SoakFaults.None, script, tokensPerSecond, contextWindow: 64_000, shell: ShellKind.Bash);
        server.Start();
        _servers.Add(server);
        return server;
    }

    private const string Tail = ": check the workspace, run what is needed, and report.";

    /// <summary>The first "Turn n of chat c: …" prompt whose turn has <paramref name="rounds"/> tool rounds (mixed script).</summary>
    private static string PromptWithRounds(int rounds, int chat = 0)
    {
        for (var n = 0; ; n++)
        {
            var prompt = $"Turn {n} of chat {chat}{Tail}";
            if ((int)(SoakScripts.Fnv(prompt) % 5) == rounds) return prompt;
        }
    }

    private static string Body(bool tools, IEnumerable<(string Role, string Content)> messages)
    {
        var body = new JsonObject
        {
            ["model"] = "soak-model",
            ["stream"] = true,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
        };
        if (tools) body["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "read_file" } });
        return body.ToJsonString();
    }

    private sealed record Call(string Id, string Name, string Arguments);

    private sealed record Reply(HttpStatusCode Status, string Text, List<Call> Calls, string? Finish, JsonNode? Usage, bool Done, int Deltas,
                                HttpResponseMessage Response);

    private async Task<Reply> ChatAsync(SoakModelServer server, bool tools, params (string Role, string Content)[] messages)
    {
        var response = await _http.PostAsync(server.BaseUrl + "/chat/completions",
            new StringContent(Body(tools, messages), Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        string? finish = null;
        JsonNode? usage = null;
        var done = false;
        var deltas = 0;
        foreach (var block in body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!block.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var data = block["data: ".Length..];
            if (data == "[DONE]")
            {
                done = true;
                continue;
            }
            var json = JsonNode.Parse(data)!;
            usage ??= json["usage"];
            var choice = json["choices"]![0]!;
            finish ??= choice["finish_reason"]?.GetValue<string>();
            var delta = choice["delta"]!;
            if (delta["content"]?.GetValue<string>() is { } content)
            {
                text.Append(content);
                deltas++;
            }
            foreach (var piece in delta["tool_calls"]?.AsArray() ?? [])
            {
                var index = piece!["index"]!.GetValue<int>();
                if (!calls.TryGetValue(index, out var call)) calls[index] = call = ("", "", new StringBuilder());
                if (piece["id"]?.GetValue<string>() is { } id) call.Id = id;
                if (piece["function"]?["name"]?.GetValue<string>() is { } name) call.Name = name;
                call.Args.Append(piece["function"]?["arguments"]?.GetValue<string>() ?? "");
                calls[index] = call;
            }
        }
        return new Reply(response.StatusCode, text.ToString(), calls.Values.Select(c => new Call(c.Id, c.Name, c.Args.ToString())).ToList(),
                         finish, usage, done, deltas, response);
    }

    [Fact]
    public async Task ModelsReportTheContextWindowAndOtherRoutesAreNotFound()
    {
        var server = Server();
        var models = JsonNode.Parse(await _http.GetStringAsync(server.BaseUrl + "/models"))!;
        Assert.Equal("soak-model", models["data"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(64_000, models["data"]![0]!["max_model_len"]!.GetValue<int>());

        var missing = await _http.GetAsync(server.BaseUrl + "/embeddings");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(2, server.Stats.OtherRequests);
        Assert.StartsWith("http://127.0.0.1:", server.BaseUrl);
    }

    [Fact]
    public async Task ASideRequestStreamsTwelveWordsAsChunkedEventsOnOneKeepAliveConnection()
    {
        var server = Server();
        var first = await ChatAsync(server, tools: false, ("user", "Name this chat"));
        var second = await ChatAsync(server, tools: false, ("user", "Name this chat"));

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.True(first.Response.Headers.TransferEncodingChunked);
        Assert.Equal("text/event-stream", first.Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(12, first.Deltas);
        Assert.Equal("stop", first.Finish);
        Assert.True(first.Done);
        Assert.Equal(12, first.Usage!["completion_tokens"]!.GetValue<int>());
        // The same request, the same words.
        Assert.Equal(first.Text, second.Text);

        var stats = server.Stats;
        Assert.Equal(1, stats.ConnectionsAccepted);
        Assert.Equal(2, stats.ChatRequests);
        Assert.Equal(2, stats.SideRequests);
        Assert.Equal(2, stats.AnswersSent);
        Assert.True(stats.BytesOut > 0);
    }

    [Fact]
    public async Task ATurnRunsItsToolRoundsThenAnswers()
    {
        var server = Server();
        var prompt = PromptWithRounds(3);
        var turnSeed = SoakScripts.Fnv(prompt);
        var messages = new List<(string, string)> { ("system", "be useful"), ("user", prompt) };
        var calls = 0;
        for (var round = 0; round < 3; round++)
        {
            var reply = await ChatAsync(server, tools: true, [.. messages]);
            Assert.Equal("tool_calls", reply.Finish);
            Assert.Equal(30, reply.Deltas);
            var seed = SoakScripts.RequestSeed(turnSeed, round);
            Assert.Equal(SoakScripts.Parallel(seed) ? 2 : 1, reply.Calls.Count);
            for (var i = 0; i < reply.Calls.Count; i++)
            {
                var call = reply.Calls[i];
                Assert.Equal($"call_{seed % 1_000_000}_{i}", call.Id);
                Assert.Contains(call.Name, new[] { "run_shell_command", "write_file", "read_file", "list_directory" });
                // The three pieces make whole JSON again.
                Assert.IsType<JsonObject>(JsonNode.Parse(call.Arguments));
            }
            calls += reply.Calls.Count;
            messages.Add(("assistant", reply.Text));
            messages.Add(("tool", "ok"));
        }
        var answer = await ChatAsync(server, tools: true, [.. messages]);
        Assert.Equal("stop", answer.Finish);
        Assert.Empty(answer.Calls);
        var answerSeed = SoakScripts.RequestSeed(turnSeed, 3);
        Assert.Equal(150 + (int)(answerSeed % 250), answer.Deltas);
        Assert.Equal(answer.Deltas, answer.Usage!["completion_tokens"]!.GetValue<int>());

        var stats = server.Stats;
        Assert.Equal(calls, stats.ToolCallsSent);
        Assert.Equal(1, stats.AnswersSent);
        Assert.Equal(0, stats.SideRequests);
        Assert.True(stats.LargestRequestBytes >= stats.LastRequestBytes && stats.LastRequestBytes > 0);
    }

    [Fact]
    public async Task ATurnWithNoRoundsAnswersAtOnce()
    {
        var server = Server();
        var answer = await ChatAsync(server, tools: true, ("user", PromptWithRounds(0)));
        Assert.Equal("stop", answer.Finish);
        Assert.Empty(answer.Calls);
    }

    [Fact]
    public async Task ARateLimitSaysWhenToRetryAndNeverHitsASideRequest()
    {
        var server = Server(SoakFaults.None with { Rate429 = 1 });
        var refused = await ChatAsync(server, tools: true, ("user", PromptWithRounds(2)));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), refused.Response.Headers.RetryAfter?.Delta);
        Assert.Contains("Rate limit reached", await refused.Response.Content.ReadAsStringAsync());

        var side = await ChatAsync(server, tools: false, ("user", "Name this chat"));
        Assert.Equal(HttpStatusCode.OK, side.Status);
        Assert.Equal(1, server.Stats.Injected429);
        // The refusal kept the connection open for the next request.
        Assert.Equal(1, server.Stats.ConnectionsAccepted);
    }

    [Fact]
    public async Task AServerErrorIsAFiveHundred()
    {
        var server = Server(SoakFaults.None with { Rate500 = 1 });
        var failed = await ChatAsync(server, tools: true, ("user", PromptWithRounds(1)));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        Assert.Contains("upstream exploded", await failed.Response.Content.ReadAsStringAsync());
        Assert.Equal(1, server.Stats.Injected500);
    }

    [Fact]
    public async Task ADroppedConnectionEndsTheStreamBeforeItsEnd()
    {
        var server = Server(SoakFaults.None with { RateDrop = 1 });
        var complete = true;
        try
        {
            var reply = await ChatAsync(server, tools: true, ("user", PromptWithRounds(0)));
            complete = reply.Done;
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            complete = false;
        }
        Assert.False(complete);
        Assert.Equal(1, server.Stats.InjectedDrops);
    }

    [Fact]
    public async Task AStalledStreamHangsThenFinishes()
    {
        var server = Server(SoakFaults.None with { RateStall = 1, StallSeconds = 0.4 });
        var clock = Stopwatch.StartNew();
        var reply = await ChatAsync(server, tools: true, ("user", PromptWithRounds(0)));
        Assert.True(reply.Done);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(0.35), $"took {clock.Elapsed}");
        Assert.Equal(1, server.Stats.InjectedStalls);
    }

    [Fact]
    public async Task ABigAnswerIsFiftyThousandWordsInFiveHundredWordDeltas()
    {
        var server = Server(SoakFaults.None with { RateBigText = 1 });
        var reply = await ChatAsync(server, tools: true, ("user", PromptWithRounds(0)));
        Assert.Equal(100, reply.Deltas);
        Assert.True(reply.Text.Length > 200_000, $"{reply.Text.Length} chars");
        Assert.Equal(50_000, reply.Usage!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(1, server.Stats.BigTexts);
    }

    [Fact]
    public async Task AnswersArePacedAtTheirTokenRate()
    {
        var server = Server(tokensPerSecond: 400);
        var clock = Stopwatch.StartNew();
        var reply = await ChatAsync(server, tools: true, ("user", PromptWithRounds(0)));
        // At least 150 tokens at 400 a second: never faster than the clock allows.
        Assert.True(clock.Elapsed.TotalSeconds >= (reply.Deltas - 1) / 400.0 * 0.95, $"{reply.Deltas} deltas in {clock.Elapsed}");
    }

    [Fact]
    public async Task StopClosesAStreamInFlight()
    {
        var server = Server(SoakFaults.None with { RateStall = 1, StallSeconds = 60 });
        var response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Post, server.BaseUrl + "/chat/completions")
        {
            Content = new StringContent(Body(true, [("user", PromptWithRounds(0))]), Encoding.UTF8, "application/json"),
        }, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var clock = Stopwatch.StartNew();
        server.Stop();
        var ended = false;
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            ended = !body.Contains("[DONE]", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            ended = true;
        }
        Assert.True(ended);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task ThePtyScriptStartsReadsAndStopsWhatItsTurnStarted()
    {
        var server = Server(script: SoakScript.Pty);
        var commands = SoakCommands.Bash;

        // The first turn of every fifth chat leaves a watcher running.
        var watcher = await ChatAsync(server, tools: true, ("user", $"Turn 0 of chat 5{Tail}"));
        Assert.Equal("process_start", watcher.Calls.Single().Name);
        var arguments = JsonNode.Parse(watcher.Calls[0].Arguments)!;
        Assert.Equal(commands.Watcher, arguments["command"]!.GetValue<string>());
        Assert.Equal("watcher", arguments["description"]!.GetValue<string>());

        // A turn whose plan is start, read until "serving", stop.
        string prompt;
        var n = 1;
        do prompt = $"Turn {n++} of chat 1{Tail}";
        while ((SoakScripts.Fnv(prompt) >> 11) % 5 != 2);
        var messages = new List<(string, string)> { ("user", prompt) };
        var names = new List<string>();
        foreach (var result in new[] { "Started p3 (pid 4242): server", "serving", "Stopped p3" })
        {
            var reply = await ChatAsync(server, tools: true, [.. messages]);
            var call = reply.Calls.Single();
            names.Add(call.Name);
            if (call.Name != "process_start") Assert.Equal("p3", JsonNode.Parse(call.Arguments)!["id"]!.GetValue<string>());
            messages.Add(("assistant", reply.Text));
            messages.Add(("tool", result));
        }
        Assert.Equal(["process_start", "process_read", "process_stop"], names);
        Assert.Equal("stop", (await ChatAsync(server, tools: true, [.. messages])).Finish);

        var stats = server.Stats;
        Assert.Equal(2, stats.ProcessStarts);
        Assert.Equal(1, stats.ProcessLeftRunning);
        Assert.Equal(1, stats.ProcessReads);
        Assert.Equal(1, stats.ProcessStops);
    }
}
