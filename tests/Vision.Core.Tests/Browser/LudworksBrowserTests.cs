using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Ported from LudworksBrowserTests.swift: Vision's client for the user's own Ludworks Browser — where it finds the
/// browser, what each call sends, how answers and failures read, and that the access token never shows in any of them. Plus
/// what Windows adds: a restarted browser's new token, no redirects, any chat title, starting the browser.</summary>
public sealed class LudworksBrowserTests : IDisposable
{
    private const string Token = "lwb-7f3a-secret-token";
    private readonly TempDirectory _profile = new("vision-lwb");
    private readonly Lock _lock = new();
    private Dictionary<string, (int Code, string Body)> _answers = new();

    public void Dispose() => _profile.Dispose();

    private void WriteEndpoint(string text) => File.WriteAllText(Path.Combine(_profile.Path, LudworksBrowser.EndpointFile), text);

    private void WriteEndpoint(int port, string token = Token, long pid = 0) =>
        WriteEndpoint($$"""{"port":{{port}},"token":"{{token}}","pid":{{pid}}}""");

    private void Answer(Dictionary<string, (int, string)> answers)
    {
        lock (_lock) _answers = answers;
    }

    /// <summary>Answers the agent API from the table, by path; anything else is 404.</summary>
    private FakeHttpHandler Handler(Func<HttpRequestMessage, HttpResponseMessage?>? first = null) => new(request =>
    {
        if (first?.Invoke(request) is { } early) return early;
        (int Code, string Body) answer;
        lock (_lock) answer = _answers.GetValueOrDefault(request.RequestUri!.AbsolutePath, (404, """{"error":"no such route"}"""));
        return FakeHttpHandler.Json(answer.Body, (HttpStatusCode)answer.Code);
    });

    private LudworksBrowser Browser(FakeHttpHandler handler, bool alive = true, string? app = null, TimeSpan? launchWait = null,
                                    Action<string, IReadOnlyList<string>>? launcher = null) =>
        new(profile: _profile.Path, app: app, handler: handler, pidAlive: _ => alive, launchWait: launchWait, launcher: launcher);

    private static BrowserCall Navigate(BrowserChat chat) =>
        new(BrowserCatalog.Navigate, BrowserCatalog.Coerce(BrowserCatalog.Navigate, new JsonObject { ["url"] = "example.com" }), chat);

    [Fact]
    public async Task ACallCarriesTheTokenAndTheChatAndReadsTheResult()
    {
        WriteEndpoint(4242);
        Answer(new() { ["/v1/call"] = (200, """{"content":[{"type":"text","text":"Tab 3 — https://example.com/"},{"type":"image","data":"AQID","mimeType":"image/jpeg"}],"isError":false}""") });
        var handler = Handler();
        using var browser = Browser(handler);
        var result = await browser.CallAsync(Navigate(new BrowserChat("chat-7", "Fix the\nlogin page")), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("Tab 3 — https://example.com/", result.Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.Content[^1].Image);
        Assert.Equal("image/jpeg", result.Content[^1].MimeType);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:4242/v1/call", request.Url.ToString());
        Assert.Equal($"Bearer {Token}", request.Headers["Authorization"]);
        Assert.Equal("chat-7", request.Headers["X-Lwb-Session"]);
        Assert.Equal("Fix thelogin page", request.Headers["X-Lwb-Label"]); // a header is one line
        Assert.Equal("Vision", request.Headers["X-Lwb-Client"]);
        Assert.Equal("Vision", request.Headers["User-Agent"]);
        Assert.Equal("""{"args":{"url":"example.com"},"tool":"browser_navigate"}""", request.Body);
    }

    [Fact]
    public async Task RefusalsSayWhatHappenedAndNeverShowTheToken()
    {
        WriteEndpoint(4242);
        var chat = new BrowserChat("chat-1");
        (int, string, string)[] cases =
        [
            (401, """{"error":"unknown token"}""", "Ludworks Browser did not accept Vision's access token: unknown token"),
            (403, """{"error":"the user said no"}""", "Ludworks Browser refused the request: the user said no"),
            (500, "oops", "Ludworks Browser: oops (HTTP 500)"),
            (503, "", "Ludworks Browser: service unavailable (HTTP 503)"),
        ];
        foreach (var (code, body, message) in cases)
        {
            Answer(new() { ["/v1/call"] = (code, body) });
            using var browser = Browser(Handler());
            var result = await browser.CallAsync(Navigate(chat), CancellationToken.None);
            Assert.True(result.IsError);
            Assert.Equal(message, result.Text);
            Assert.DoesNotContain(Token, result.Text, StringComparison.Ordinal);
        }
        Answer(new() { ["/v1/call"] = (200, "<html>") });
        using var odd = Browser(Handler());
        Assert.Equal("Ludworks Browser gave an answer that isn't a tool result.", (await odd.CallAsync(Navigate(chat), CancellationToken.None)).Text);
        // A long page of an answer is cut.
        Answer(new() { ["/v1/call"] = (502, new string('x', 400)) });
        using var longer = Browser(Handler());
        Assert.Equal($"Ludworks Browser: {new string('x', 300)}… (HTTP 502)", (await longer.CallAsync(Navigate(chat), CancellationToken.None)).Text);
    }

    [Fact]
    public async Task WithoutItsEndpointFileTheBrowserIsNotRunning()
    {
        using var browser = Browser(Handler());
        var result = await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Equal("Ludworks Browser is not reachable: it is not running, or AI agent access is off. " +
                     "Start Ludworks Browser and turn on AI agent access: Ludworks Browser → Settings → AI agents.", result.Text);
        var described = await browser.DescribeAsync();
        Assert.False(described.Ready);
        Assert.StartsWith("Ludworks Browser is not reachable", described.Text, StringComparison.Ordinal);
        // With the browser installed, Settings says Vision will start it.
        using var installed = Browser(Handler(), app: Path.Combine(_profile.Path, LudworksBrowser.ExeName));
        Assert.Equal("Ludworks Browser isn't running. Vision starts it when the agent first uses the browser, and it asks you to let Vision in.",
                     (await installed.DescribeAsync()).Text);
    }

    [Fact]
    public void ADamagedOrLeftOverEndpointFileIsNotUsed()
    {
        using var browser = Browser(Handler());
        WriteEndpoint($$"""{"port":0,"token":"{{Token}}"}""");
        Assert.Null(browser.ReadEndpoint().Endpoint);
        Assert.Equal("its agent-endpoint.json is incomplete or damaged", browser.ReadEndpoint().Why);
        WriteEndpoint("""{"port":4242,"token":"has a space","pid":0}""");
        Assert.Null(browser.ReadEndpoint().Endpoint);
        WriteEndpoint("not json");
        Assert.Equal("its agent-endpoint.json is incomplete or damaged", browser.ReadEndpoint().Why);
        // A key written twice is damage too (not an error when the key is read).
        WriteEndpoint($$"""{"port":4242,"port":4243,"token":"{{Token}}","pid":0}""");
        Assert.Equal("its agent-endpoint.json is incomplete or damaged", browser.ReadEndpoint().Why);
        WriteEndpoint(4242, pid: 99);
        using var gone = Browser(Handler(), alive: false);
        Assert.Equal("it is not running (its agent-endpoint.json is left over)", gone.ReadEndpoint().Why);
        Assert.Equal(4242, browser.ReadEndpoint().Endpoint?.Port);
        // Windows tools often write a byte-order mark.
        WriteEndpoint("﻿" + $$"""{"port":4243,"token":"{{Token}}","pid":0}""");
        Assert.Equal(4243, browser.ReadEndpoint().Endpoint?.Port);
        // The token never shows when the endpoint is printed.
        Assert.DoesNotContain(Token, browser.ReadEndpoint().Endpoint!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsAsksTheBrowserHowItIs()
    {
        WriteEndpoint(4242);
        var handler = Handler();
        using var browser = Browser(handler);
        Answer(new() { ["/v1/status"] = (200, """{"ok":true,"access":false}""") });
        var off = await browser.DescribeAsync();
        Assert.False(off.Ready);
        Assert.Equal("Ludworks Browser is running, but AI agent access is off. Turn it on in Ludworks Browser → Settings → AI agents.", off.Text);
        Answer(new() { ["/v1/status"] = (200, """{"ok":true,"access":true}""") });
        var on = await browser.DescribeAsync();
        Assert.True(on.Ready);
        Assert.Equal("Ludworks Browser is running with AI agent access on. The first time, it asks you to allow Vision.", on.Text);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/v1/status", handler.Requests[0].Url.AbsolutePath);
        Answer(new() { ["/v1/status"] = (200, """{"hello":1}""") });
        Assert.Equal("Ludworks Browser is not reachable: it answered oddly. Start Ludworks Browser and turn on AI agent access: Ludworks Browser → Settings → AI agents.",
                     (await browser.DescribeAsync()).Text);
        Answer(new() { ["/v1/status"] = (200, """{"ok":true,"access":true,"access":false}""") });
        Assert.Equal("Ludworks Browser is not reachable: it answered oddly. Start Ludworks Browser and turn on AI agent access: Ludworks Browser → Settings → AI agents.",
                     (await browser.DescribeAsync()).Text);
    }

    [Fact]
    public async Task ThePageACallWouldUseComesFromTheTabList()
    {
        const string list = "Your tabs (* = current):\n* 3  Docs — https://docs.example.com/x (shown in the pane)\n  4  New tab — about:blank";
        Assert.Equal("https://docs.example.com/x", LudworksBrowser.TabUrl(list, null));
        Assert.Equal("about:blank", LudworksBrowser.TabUrl(list, 4));
        Assert.Null(LudworksBrowser.TabUrl(list, 9));
        Assert.Equal("about:blank", LudworksBrowser.TabUrl("You have no tabs. Open one with browser_navigate.", null));
        Assert.Equal("about:blank", LudworksBrowser.TabUrl("Your tabs (* = current):\n\nOther tabs", null));
        // No tab marked current: the newest.
        Assert.Equal("about:blank", LudworksBrowser.TabUrl("Your tabs:\n  3  Docs — https://docs.example.com/x\n  4  New tab — about:blank\n", null));

        WriteEndpoint(4242);
        var answer = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = list }) }.ToJsonString();
        Answer(new() { ["/v1/call"] = (200, answer) });
        var handler = Handler();
        using var browser = Browser(handler);
        Assert.Equal("https://docs.example.com/x", await browser.PageUrlAsync(new BrowserChat("c"), null, CancellationToken.None));
        Assert.Contains("\"tool\":\"browser_tabs\"", handler.Requests[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"action\":\"list\"", handler.Requests[0].Body, StringComparison.Ordinal);
        // A browser that refuses can't say which page: the call fails rather than guessing.
        Answer(new() { ["/v1/call"] = (403, """{"error":"no"}""") });
        var failure = await Assert.ThrowsAsync<BrowserFailure>(() => browser.PageUrlAsync(new BrowserChat("c"), null, CancellationToken.None));
        Assert.Equal("Ludworks Browser refused the request: no", failure.Message);
    }

    [Fact]
    public void HeadersAreOneShortLine()
    {
        Assert.Equal("Planthe trip", LudworksBrowser.Header("  Plan\tthe\u0007 trip  ", 100));
        Assert.Equal("abc", LudworksBrowser.Header("abcdef", 3));
        Assert.Equal("ab😀", LudworksBrowser.Header("ab😀cd", 3)); // never half an emoji
        Assert.Equal("ab", LudworksBrowser.Header("a​b", 10)); // format characters go too
    }

    [Fact]
    public void ResultsReadLikeMcp()
    {
        var parsed = LudworksBrowser.Parse("""{"content":[{"type":"image","data":"not base64!!"},{"type":"image","data":"AQ\nID"},{"type":"audio"}],"isError":true}""");
        Assert.True(parsed.IsError);
        Assert.Equal("(an image that could not be read)", parsed.Content[0].Text);
        var twice = LudworksBrowser.Parse("""{"content":[{"type":"text","text":"a","text":"b"}]}""");
        Assert.True(twice.IsError);
        Assert.Equal("Ludworks Browser gave an answer that isn't a tool result.", twice.Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed.Content[1].Image);
        Assert.Equal("image/png", parsed.Content[1].MimeType);
        Assert.Equal(2, parsed.Content.Count);
    }

    // MARK: What Windows adds

    [Fact]
    public async Task ARestartedBrowsersNewTokenIsTriedOnce()
    {
        WriteEndpoint(4242, token: "old-token");
        Answer(new() { ["/v1/call"] = (200, """{"content":[{"type":"text","text":"ok"}]}""") });
        var handler = Handler(request =>
        {
            if (request.Headers.Authorization?.Parameter != "old-token") return null;
            // The browser restarted with a new token meanwhile.
            WriteEndpoint(4242, token: "new-token");
            return FakeHttpHandler.Json("""{"error":"unknown token"}""", HttpStatusCode.Unauthorized);
        });
        using var browser = Browser(handler);
        var result = await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Equal("ok", result.Text);
        Assert.Equal(["Bearer old-token", "Bearer new-token"], handler.Requests.Select(r => r.Headers["Authorization"]));
        // A token that is simply wrong is not tried again.
        var refusing = Handler(_ => FakeHttpHandler.Json("""{"error":"unknown token"}""", HttpStatusCode.Unauthorized));
        using var again = Browser(refusing);
        Assert.StartsWith("Ludworks Browser did not accept Vision's access token", (await again.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None)).Text, StringComparison.Ordinal);
        Assert.Single(refusing.Requests);
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        await using var server = new TestHttpServer(request => request.Path == "/v1/call"
            ? new TestHttpServer.Response(302, "", Headers: new Dictionary<string, string> { ["Location"] = "http://example.com/steal" })
            : new TestHttpServer.Response(200, """{"content":[]}"""));
        WriteEndpoint(server.Port);
        using var browser = new LudworksBrowser(profile: _profile.Path, pidAlive: _ => true);
        var result = await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.EndsWith("(HTTP 302)", result.Text, StringComparison.Ordinal);
        var request = Assert.Single(server.Requests);
        Assert.Equal("/v1/call", request.Path);
    }

    [Fact]
    public async Task ANonAsciiChatTitleStillSends()
    {
        await using var server = new TestHttpServer(_ => new TestHttpServer.Response(200, """{"content":[{"type":"text","text":"done"}]}"""));
        WriteEndpoint(server.Port);
        using var browser = new LudworksBrowser(profile: _profile.Path, pidAlive: _ => true);
        var result = await browser.CallAsync(Navigate(new BrowserChat("c", "Café ☕ plan")), CancellationToken.None);
        Assert.False(result.IsError, result.Text);
        Assert.Equal("done", result.Text);
        // The test server reads header bytes as ASCII: é is two bytes and ☕ three, so the label went as UTF-8.
        Assert.Equal("Caf?? ??? plan", Assert.Single(server.Requests).Headers["X-Lwb-Label"]);
        Assert.Equal("application/json", server.Requests[0].Headers["Content-Type"]);
    }

    [Fact]
    public async Task NothingAnsweringIsTriedOnceThenSaysSo()
    {
        var port = FreePort.Get();
        WriteEndpoint(port);
        using var browser = new LudworksBrowser(profile: _profile.Path, pidAlive: _ => true);
        var result = await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Equal(LudworksBrowser.Unreachable($"nothing answers on 127.0.0.1:{port}"), result.Text);
        var described = await browser.DescribeAsync();
        Assert.Equal(LudworksBrowser.Unreachable($"nothing answers on 127.0.0.1:{port}"), described.Text);
    }

    [Fact]
    public async Task StartingTheBrowserAsksForVision()
    {
        var app = Path.Combine(_profile.Path, LudworksBrowser.ExeName);
        var launched = new List<(string App, IReadOnlyList<string> Arguments)>();
        Answer(new() { ["/v1/status"] = (403, """{"error":"Vision is not allowed"}""") });
        using var browser = Browser(Handler(), app: app, launchWait: TimeSpan.FromSeconds(1), launcher: (path, arguments) =>
        {
            lock (launched) launched.Add((path, arguments));
            WriteEndpoint(4242); // the browser comes up
        });
        var result = await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.Equal("Ludworks Browser refused Vision. Ask the user to allow it in Ludworks Browser → Settings → AI agents.", result.Text);
        var (started, startedWith) = Assert.Single(launched);
        Assert.Equal(app, started);
        Assert.Equal(["--agent-request=Vision", $"--user-data-dir={_profile.Path}"], startedWith);
    }

    [Fact]
    public async Task AStartedBrowserIsUsedOnceItAnswers()
    {
        var launches = 0;
        Answer(new()
        {
            ["/v1/status"] = (200, """{"ok":true,"access":true}"""),
            ["/v1/call"] = (200, """{"content":[{"type":"text","text":"opened"}]}"""),
        });
        var handler = Handler();
        using var browser = Browser(handler, app: "Ludworks Browser.exe", launchWait: TimeSpan.FromSeconds(5), launcher: (_, _) =>
        {
            Interlocked.Increment(ref launches);
            WriteEndpoint(4242);
        });
        var result = await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.Equal("opened", result.Text);
        // The next call finds it running.
        await browser.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None);
        Assert.Equal(1, launches);
        Assert.Equal(["/v1/status", "/v1/call", "/v1/call"], handler.Requests.Select(r => r.Url.AbsolutePath));
    }

    [Fact]
    public async Task ABrowserThatNeverComesUpOrCantStartSaysWhatToDo()
    {
        using var silent = Browser(Handler(), app: "Ludworks Browser.exe", launchWait: TimeSpan.FromSeconds(0.6), launcher: (_, _) => { });
        Assert.Equal("Ludworks Browser did not answer within 1 s. Ask the user to turn on AI agent access in Ludworks Browser → Settings → AI agents " +
                     "(and to allow \"Vision\" when the browser asks), then try again.",
                     (await silent.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None)).Text);

        using var broken = Browser(Handler(), app: "Ludworks Browser.exe", launcher: (_, _) => throw new InvalidOperationException("no such file"));
        Assert.Equal("Ludworks Browser is not reachable and could not be started (no such file). Start it yourself and turn on AI agent access: " +
                     "Ludworks Browser → Settings → AI agents.",
                     (await broken.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None)).Text);

        Answer(new() { ["/v1/status"] = (200, """{"ok":true,"access":false}""") });
        using var off = Browser(Handler(), app: "Ludworks Browser.exe", launchWait: TimeSpan.FromSeconds(0.6), launcher: (_, _) => WriteEndpoint(4242));
        Assert.Equal("Ludworks Browser is running, but AI agent access is off. Ask the user to turn it on in Ludworks Browser → Settings → AI agents, then try again.",
                     (await off.CallAsync(Navigate(new BrowserChat("c")), CancellationToken.None)).Text);
    }

    [Fact]
    public async Task TheCallersCancelStopsTheCall()
    {
        await using var server = new TestHttpServer(_ =>
        {
            Thread.Sleep(2_000);
            return new TestHttpServer.Response(200, """{"content":[]}""");
        });
        WriteEndpoint(server.Port);
        using var browser = new LudworksBrowser(profile: _profile.Path, pidAlive: _ => true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.CallAsync(Navigate(new BrowserChat("c")), cancel.Token));
    }
}

/// <summary>Where Vision looks for Ludworks Browser: LWB_PROFILE and LWB_BROWSER point it anywhere (process-wide variables,
/// so these run on their own).</summary>
[Collection(SerialStaticState.Name)]
public sealed class LudworksBrowserLocationTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-lwb-where");
    private readonly string? _profile = Environment.GetEnvironmentVariable("LWB_PROFILE");
    private readonly string? _browser = Environment.GetEnvironmentVariable("LWB_BROWSER");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LWB_PROFILE", _profile);
        Environment.SetEnvironmentVariable("LWB_BROWSER", _browser);
        _root.Dispose();
    }

    [Fact]
    public void DefaultProfileHonoursLwbProfile()
    {
        Environment.SetEnvironmentVariable("LWB_PROFILE", null);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ludworks Browser"), LudworksBrowser.DefaultProfile);
        Environment.SetEnvironmentVariable("LWB_PROFILE", _root.Path);
        Assert.Equal(_root.Path, LudworksBrowser.DefaultProfile);
        using var browser = new LudworksBrowser(app: "x.exe");
        Assert.Equal(_root.Path, browser.ProfileFolder);
    }

    [Fact]
    public async Task LwbBrowserNamesTheProgramToStartAndItsProfileGoesWithIt()
    {
        var exe = _root.Write("Ludworks Browser.exe", "");
        Environment.SetEnvironmentVariable("LWB_BROWSER", exe);
        Assert.Equal(exe, LudworksBrowser.InstalledApp);
        Environment.SetEnvironmentVariable("LWB_BROWSER", Path.Combine(_root.Path, "missing.exe"));
        Assert.NotEqual(Path.Combine(_root.Path, "missing.exe"), LudworksBrowser.InstalledApp);

        // A profile named by LWB_PROFILE is started with that profile.
        var profile = Path.Combine(_root.Path, "profile");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("LWB_PROFILE", profile);
        IReadOnlyList<string>? arguments = null;
        using var browser = new LudworksBrowser(app: exe, handler: new FakeHttpHandler(_ => FakeHttpHandler.Json("{}", HttpStatusCode.NotFound)),
            launchWait: TimeSpan.FromMilliseconds(100), launcher: (_, given) => arguments = given);
        await browser.CallAsync(new BrowserCall(BrowserCatalog.Downloads, new BrowserArgs(), new BrowserChat("c")), CancellationToken.None);
        Assert.Equal(["--agent-request=Vision", $"--user-data-dir={profile}"], arguments);
    }
}
