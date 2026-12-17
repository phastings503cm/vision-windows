using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The user's own Ludworks Browser
//
// Every browser_* call goes to the user's real browser, through the agent API it serves on 127.0.0.1 while AI agent access
// is on (desktop/src/main/agent/server.js). The address and a bearer token are in <profile>\agent-endpoint.json, which
// exists only while the server runs. Each chat is its own session there (its own window and tabs), labelled with the
// chat's title. Ludworks Browser asks the user before Vision may use it at all; the token is never logged, shown, or sent
// after a redirect. The same client as Vision for macOS (LudworksBrowser.swift).

public sealed class LudworksBrowser : IBrowserBackend, IDisposable
{
    public const string EndpointFile = "agent-endpoint.json";
    public const string AccessHint = "Ludworks Browser → Settings → AI agents";
    /// <summary>The name Ludworks Browser shows for Vision (it knows "vision").</summary>
    public const string Client = "Vision";
    /// <summary>The browser's program on Windows (electron-builder names it after the product).</summary>
    public const string ExeName = "Ludworks Browser.exe";

    /// <summary>How long one call may take: a page may take minutes, or the user may be deciding whether to allow Vision.</summary>
    private static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(1_800);
    /// <summary>GET /v1/status answers at once.</summary>
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions BodyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly IReadOnlySet<string> Offered =
        BrowserCatalog.Names.Where(n => n != BrowserCatalog.Batch).ToHashSet(StringComparer.Ordinal);

    /// <summary>Where the agent endpoint comes from. Its token is never part of what it prints.</summary>
    internal sealed record Endpoint(int Port, string Token, long Pid)
    {
        public override string ToString() => $"127.0.0.1:{Port}";
    }

    private sealed record Status(Endpoint Endpoint, bool? Access);

    private readonly string _file;
    /// <summary>The browser to start when it isn't running (null: never start it).</summary>
    private readonly string? _app;
    private readonly bool _explicitProfile;
    private readonly HttpClient _http;
    private readonly Func<long, bool> _pidAlive;
    private readonly TimeSpan _launchWait;
    private readonly Action<string, IReadOnlyList<string>> _launcher;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _launching = new(1, 1);
    private Endpoint? _endpoint;

    /// <param name="profile">The browser profile folder (default: LWB_PROFILE, else the browser's default profile).</param>
    /// <param name="app">The browser to start when it isn't running (default: the installed one, for the default profile).</param>
    /// <param name="handler">Tests answer the agent API themselves.</param>
    /// <param name="pidAlive">Whether the process that wrote the endpoint file still runs.</param>
    /// <param name="launchWait">How long a started browser has to answer (90 s).</param>
    /// <param name="launcher">Starts the browser with arguments (default: runs it).</param>
    public LudworksBrowser(string? profile = null, string? app = null, HttpMessageHandler? handler = null, Func<long, bool>? pidAlive = null,
                           TimeSpan? launchWait = null, Action<string, IReadOnlyList<string>>? launcher = null)
    {
        _explicitProfile = profile is not null || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LWB_PROFILE"));
        ProfileFolder = profile ?? DefaultProfile;
        _file = Path.Combine(ProfileFolder, EndpointFile);
        _app = app ?? (profile is null ? InstalledApp : null);
        _pidAlive = pidAlive ?? IsAlive;
        _launchWait = launchWait ?? TimeSpan.FromSeconds(90);
        _launcher = launcher ?? Open;
        // 127.0.0.1 only: never through a proxy, no cookies, and never a redirect (the token must not follow one anywhere).
        // A chat's title may hold any character: header values go as UTF-8 rather than failing the call.
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8,
        }, disposeHandler: handler is null)
        {
            // No overall limit of the client's own: each request carries its own.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _launching.Dispose();
    }

    /// <summary>The profile folder whose agent-endpoint.json this client reads.</summary>
    public string ProfileFolder { get; }

    /// <summary>Where the browser keeps its default profile (Electron's user data folder, %APPDATA%\Ludworks Browser);
    /// LWB_PROFILE overrides.</summary>
    public static string DefaultProfile =>
        Environment.GetEnvironmentVariable("LWB_PROFILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ludworks Browser");

    /// <summary>The installed browser: LWB_BROWSER, then the per-user install (%LOCALAPPDATA%\Programs\Ludworks Browser), the
    /// per-machine one (%ProgramFiles%\Ludworks Browser), then its App Paths entry; null when none is there.</summary>
    public static string? InstalledApp => AppCandidates().FirstOrDefault(File.Exists);

    private static IEnumerable<string> AppCandidates()
    {
        if (Environment.GetEnvironmentVariable("LWB_BROWSER") is { Length: > 0 } custom) yield return custom;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0) yield return Path.Combine(local, "Programs", "Ludworks Browser", ExeName);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (programFiles.Length > 0) yield return Path.Combine(programFiles, "Ludworks Browser", ExeName);
        foreach (var registered in AppPaths()) yield return registered;
    }

    /// <summary>The program Windows' App Paths list for Ludworks Browser (the current user's, then the machine's).</summary>
    private static IEnumerable<string> AppPaths()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            string? path = null;
            try
            {
                using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{ExeName}");
                path = (key?.GetValue(null) as string)?.Trim().Trim('"');
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Not readable: the other places still count.
            }
            if (!string.IsNullOrEmpty(path)) yield return Environment.ExpandEnvironmentVariables(path);
        }
    }

    public string Name => "Ludworks Browser";

    /// <summary>Every tool but browser_batch, which Vision splits into its steps itself.</summary>
    public IReadOnlySet<string> Tools => Offered;

    /// <summary>The browser may be starting, or asking the user whether Vision may use it (it waits three minutes).</summary>
    public int ExtraSeconds => 180;

    public async Task<BrowserResult> CallAsync(BrowserCall call, CancellationToken cancellationToken)
    {
        var body = Body(call.Tool, call.Args.Json);
        try
        {
            var answer = await RoundTripAsync(HttpMethod.Post, "/v1/call", body, call.Chat, launch: true, cancellationToken).ConfigureAwait(false);
            return answer.Code == 200 ? Parse(answer.Body) : BrowserResult.Fail(StatusText(answer.Code, answer.Body, answer.Reason));
        }
        catch (BrowserFailure failure)
        {
            return BrowserResult.Fail(failure.Message);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return BrowserResult.Fail($"Ludworks Browser: {error.Message}");
        }
    }

    /// <summary>The address of the tab a call would use, from browser_tabs: the one given, the current one (marked *), or
    /// the chat's newest.</summary>
    public async Task<string?> PageUrlAsync(BrowserChat chat, long? tab, CancellationToken cancellationToken)
    {
        var body = Body(BrowserCatalog.Tabs, new JsonObject { ["action"] = "list" });
        var answer = await RoundTripAsync(HttpMethod.Post, "/v1/call", body, chat, launch: true, cancellationToken).ConfigureAwait(false);
        if (answer.Code != 200) throw new BrowserFailure(StatusText(answer.Code, answer.Body, answer.Reason));
        return TabUrl(Parse(answer.Body).Text, tab);
    }

    private static string Body(string tool, JsonObject args) =>
        new JsonObject { ["args"] = args, ["tool"] = tool }.ToJsonString(BodyJson);

    /// <summary>The URL of a tab in browser_tabs' list ("* 12  Title — https://…"): the one given, else the chat's current
    /// one, else its newest; about:blank when the chat has no tab yet (a call opens one).</summary>
    internal static string? TabUrl(string list, long? tab)
    {
        var lines = list.Split('\n');
        string? pick;
        if (tab is { } wanted)
        {
            var prefix = $"{wanted.ToString(CultureInfo.InvariantCulture)}  ";
            pick = lines.FirstOrDefault(line => line.Length > 2 && line[2..].StartsWith(prefix, StringComparison.Ordinal)
                                                && line.Contains(" — ", StringComparison.Ordinal));
        }
        else
        {
            var start = Array.FindIndex(lines, line => line.StartsWith("Your tabs", StringComparison.Ordinal));
            if (start < 0) return "about:blank";
            var mine = new List<string>();
            foreach (var line in lines.Skip(start + 1))
            {
                if (line.Trim().Length == 0) break;
                mine.Add(line);
            }
            if (mine.Count == 0) return "about:blank";
            pick = mine.FirstOrDefault(line => line.StartsWith("* ", StringComparison.Ordinal)) ?? mine[^1];
        }
        if (pick is null) return null;
        var at = pick.LastIndexOf(" — ", StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = pick[(at + 3)..].Trim();
        var space = rest.IndexOf(' ');
        return space >= 0 ? rest[..space] : rest;
    }

    /// <summary>How the browser is, in a sentence for Settings (it answers at once; nothing is started): whether Vision can
    /// use it now, and if not, what to do.</summary>
    public async Task<(bool Ready, string Text)> DescribeAsync(CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(cancellationToken).ConfigureAwait(false);
        if (probe.Status is { } status)
        {
            if (status.Access == false)
                return (false, $"Ludworks Browser is running, but AI agent access is off. Turn it on in {AccessHint}.");
            return (true, "Ludworks Browser is running with AI agent access on. The first time, it asks you to allow Vision.");
        }
        if (probe.Code != 0) return (false, probe.Why);
        if (_app is not null)
            return (false, "Ludworks Browser isn't running. Vision starts it when the agent first uses the browser, and it asks you to let Vision in.");
        return (false, Unreachable(probe.Why));
    }

    // MARK: Talking to the browser

    internal static string Unreachable(string why) =>
        $"Ludworks Browser is not reachable: {why}. Start Ludworks Browser and turn on AI agent access: {AccessHint}.";

    private const string Damaged = "its agent-endpoint.json is incomplete or damaged";

    /// <summary>The endpoint file, or why there is none to use.</summary>
    internal (Endpoint? Endpoint, string Why) ReadEndpoint()
    {
        if (!File.Exists(_file)) return (null, "it is not running, or AI agent access is off");
        string text;
        try
        {
            text = File.ReadAllText(_file, Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (null, "its agent-endpoint.json can't be read");
        }
        if (text.StartsWith('﻿')) text = text[1..];
        if (ObjectOf(text) is not { } parsed) return (null, Damaged);
        var port = WholeNumber(parsed["port"]);
        var token = parsed["token"] is { } node && node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : "";
        var pid = WholeNumber(parsed["pid"]);
        var printable = token.All(c => c > 0x20 && c < 0x7F);
        if (port is < 1 or > 65_535 || token.Length == 0 || !printable) return (null, Damaged);
        if (pid > 0 && !_pidAlive(pid)) return (null, "it is not running (its agent-endpoint.json is left over)");
        return (new Endpoint((int)port, token, pid), "");
    }

    private static long WholeNumber(JsonNode? node)
    {
        if (node is null || node.GetValueKind() != JsonValueKind.Number) return 0;
        var value = BrowserCatalog.NumberOf(node);
        return double.IsFinite(value) ? (long)Math.Clamp(Math.Truncate(value), long.MinValue / 2.0, long.MaxValue / 2.0) : 0;
    }

    private async Task<Endpoint> CurrentAsync(bool launch, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_endpoint is { } known) return known;
        }
        var read = ReadEndpoint();
        if (read.Endpoint is { } found)
        {
            lock (_lock) _endpoint = found;
            return found;
        }
        if (!launch || _app is null) throw new BrowserFailure(Unreachable(read.Why));
        return await LaunchAndWaitAsync(_app, cancellationToken).ConfigureAwait(false);
    }

    private void Forget(Endpoint old)
    {
        lock (_lock)
        {
            if (_endpoint == old) _endpoint = null;
        }
    }

    /// <summary>Sends a request, starting the browser first when it isn't reachable (and <paramref name="launch"/> is set).
    /// When the browser quit or restarted in between, it looks it up again and tries once more.</summary>
    internal async Task<(int Code, string Body, string? Reason)> RoundTripAsync(HttpMethod method, string path, string? body, BrowserChat? chat,
                                                                                 bool launch, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            var target = await CurrentAsync(launch, cancellationToken).ConfigureAwait(false);
            try
            {
                var answer = await SendAsync(target, method, path, body, chat, null, cancellationToken).ConfigureAwait(false);
                if (answer.Code == 401 && attempt == 0 && ReadEndpoint().Endpoint is { } fresh && fresh.Token != target.Token)
                {
                    // A restarted browser has a new token, possibly on the same port.
                    Forget(target);
                    attempt++;
                    continue;
                }
                return answer;
            }
            catch (HttpRequestException error)
            {
                Forget(target);
                // Only a connection that never opened is tried again: a call that broke halfway may have clicked already.
                var neverOpened = NeverOpened(error);
                if (neverOpened && attempt == 0)
                {
                    attempt++;
                    continue;
                }
                if (neverOpened) throw new BrowserFailure(Unreachable($"nothing answers on 127.0.0.1:{target.Port}"));
                throw new BrowserFailure($"Lost the connection to Ludworks Browser: {Describe(error)}");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The request's own time limit, not the caller's: the browser took it and never answered.
                Forget(target);
                throw new BrowserFailure(Unreachable($"nothing answers on 127.0.0.1:{target.Port}"));
            }
        }
    }

    /// <summary>The connection was refused or the host not found: nothing was sent.</summary>
    private static bool NeverOpened(HttpRequestException error)
    {
        if (error.HttpRequestError == HttpRequestError.NameResolutionError) return true;
        for (Exception? inner = error; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound }) return true;
        }
        return false;
    }

    /// <summary>What went wrong, in the words of the innermost error that says something.</summary>
    private static string Describe(Exception error)
    {
        var message = error.Message;
        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner.Message.Length > 0) message = inner.Message;
        }
        return message;
    }

    private async Task<(int Code, string Body, string? Reason)> SendAsync(Endpoint target, HttpMethod method, string path, string? body,
                                                                          BrowserChat? chat, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{target.Port.ToString(CultureInfo.InvariantCulture)}{path}");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {target.Token}");
        request.Headers.TryAddWithoutValidation("X-Lwb-Client", Client);
        if (chat is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Lwb-Session", Header(chat.Id, 200));
            request.Headers.TryAddWithoutValidation("X-Lwb-Label", Header(chat.Title, 100));
        }
        request.Headers.TryAddWithoutValidation("User-Agent", Client);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? RequestLimit);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
        return ((int)response.StatusCode, text, response.ReasonPhrase);
    }

    /// <summary>A header value: one line, printable, short.</summary>
    internal static string Header(string value, int max)
    {
        var clean = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            clean.Append(rune.ToString());
        }
        return Cut(clean.ToString().Trim(), max);
    }

    /// <summary>The first <paramref name="max"/> characters as the user sees them (never half an emoji).</summary>
    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var info = new StringInfo(text);
        return info.LengthInTextElements <= max ? text : info.SubstringByTextElements(0, max);
    }

    /// <summary>Reads the endpoint file and asks GET /v1/status, which answers at once.</summary>
    private async Task<(Status? Status, string Why, int Code)> ProbeAsync(CancellationToken cancellationToken)
    {
        var read = ReadEndpoint();
        if (read.Endpoint is not { } target) return (null, read.Why, 0);
        try
        {
            var answer = await SendAsync(target, HttpMethod.Get, "/v1/status", null, null, ProbeLimit, cancellationToken).ConfigureAwait(false);
            if (answer.Code != 200) return (null, StatusText(answer.Code, answer.Body, answer.Reason), answer.Code);
            if (ObjectOf(answer.Body) is not { } parsed || parsed["ok"]?.GetValueKind() != JsonValueKind.True)
                return (null, "it answered oddly", 0);
            bool? access = parsed["access"]?.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
            return (new Status(target, access), "", 200);
        }
        catch (Exception error) when (error is HttpRequestException or IOException
                                      || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (null, $"nothing answers on 127.0.0.1:{target.Port}", 0);
        }
    }

    /// <summary>Starts the browser (a running one gets the request from its second instance, and asks the user to allow
    /// Vision) and waits until its agent server answers with access on. One start at a time.</summary>
    private async Task<Endpoint> LaunchAndWaitAsync(string app, CancellationToken cancellationToken)
    {
        await _launching.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A concurrent call may have brought it up meanwhile.
            lock (_lock)
            {
                if (_endpoint is { } known) return known;
            }
            if ((await ProbeAsync(cancellationToken).ConfigureAwait(false)).Status is { Access: not false } up)
            {
                lock (_lock) _endpoint = up.Endpoint;
                return up.Endpoint;
            }
            var arguments = new List<string> { $"--agent-request={Client}" };
            if (_explicitProfile) arguments.Add($"--user-data-dir={ProfileFolder}");
            try
            {
                _launcher(app, arguments);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new BrowserFailure($"Ludworks Browser is not reachable and could not be started ({error.Message}). Start it yourself and turn on AI agent access: {AccessHint}.");
            }
            var started = Stopwatch.StartNew();
            while (true)
            {
                var probe = await ProbeAsync(cancellationToken).ConfigureAwait(false);
                if (probe.Status is { Access: not false } status)
                {
                    lock (_lock) _endpoint = status.Endpoint;
                    return status.Endpoint;
                }
                if (probe.Code == 403)
                    throw new BrowserFailure($"Ludworks Browser refused Vision. Ask the user to allow it in {AccessHint}.");
                if (started.Elapsed >= _launchWait)
                {
                    if (probe.Status?.Access == false)
                        throw new BrowserFailure($"Ludworks Browser is running, but AI agent access is off. Ask the user to turn it on in {AccessHint}, then try again.");
                    throw new BrowserFailure($"Ludworks Browser did not answer within {(int)Math.Round(_launchWait.TotalSeconds)} s. Ask the user to turn on AI agent access in {AccessHint} (and to allow \"{Client}\" when the browser asks), then try again.");
                }
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _launching.Release();
        }
    }

    /// <summary>Runs the browser with the arguments. When it is already running, Electron hands them to the running browser
    /// (its second-instance event), which asks the user to allow Vision.</summary>
    private static void Open(string app, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(app) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app) ?? "" };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
    }

    private static bool IsAlive(long pid)
    {
        if (pid is <= 0 or > int.MaxValue) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // Another account's process: it exists.
            return true;
        }
    }

    // MARK: Answers

    /// <summary>An MCP tool result: {content: [{type: "text", text} | {type: "image", data, mimeType}], isError}.</summary>
    internal static BrowserResult Parse(string body)
    {
        if (ObjectOf(body) is not { } parsed)
            return BrowserResult.Fail("Ludworks Browser gave an answer that isn't a tool result.");
        var parts = new List<BrowserPart>();
        if (parsed["content"] is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                switch (Text(item["type"]))
                {
                    case "text":
                        parts.Add(new BrowserPart(Text(item["text"]) ?? ""));
                        break;
                    case "image":
                        if (Base64(Text(item["data"]) ?? "") is { Length: > 0 } bytes)
                        {
                            var mime = Text(item["mimeType"]) ?? "";
                            parts.Add(BrowserPart.Picture(bytes, mime.Length == 0 ? "image/png" : mime));
                        }
                        else
                        {
                            parts.Add(new BrowserPart("(an image that could not be read)"));
                        }
                        break;
                }
            }
        }
        return new BrowserResult(parts, parsed["isError"]?.GetValueKind() == JsonValueKind.True);
    }

    /// <summary>What the browser wrote (its endpoint file, an answer) as a JSON object; null when it is something else. A key
    /// written twice makes it something else here, rather than an error later, when the key is read.</summary>
    internal static JsonObject? ObjectOf(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: StrictJson) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    private static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    /// <summary>Base64 with anything that isn't base64 (line breaks, spaces) skipped; null when it doesn't decode.</summary>
    private static byte[]? Base64(string text)
    {
        var kept = new string(text.Where(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=').ToArray());
        var buffer = new byte[kept.Length * 3 / 4 + 3];
        return Convert.TryFromBase64String(kept, buffer, out var written) ? buffer[..written] : null;
    }

    /// <summary>What an answer other than 200 means; the browser explains it in {"error": "…"}.</summary>
    internal static string StatusText(int code, string body, string? reason = null)
    {
        var message = ObjectOf(body) is { } parsed ? Text(parsed["error"]) ?? "" : "";
        if (message.Length == 0)
        {
            var trimmed = body.Trim();
            var cut = Cut(trimmed, 300);
            message = cut.Length < trimmed.Length ? cut + "…" : trimmed;
        }
        if (message.Length == 0) message = ReasonPhrase(code, reason);
        return code switch
        {
            401 => $"Ludworks Browser did not accept Vision's access token: {message}",
            403 => $"Ludworks Browser refused the request: {message}",
            _ => $"Ludworks Browser: {message} (HTTP {code.ToString(CultureInfo.InvariantCulture)})",
        };
    }

    /// <summary>The status code in words ("not found"): the server's own, else the standard one.</summary>
    private static string ReasonPhrase(int code, string? reason)
    {
        if (!string.IsNullOrWhiteSpace(reason)) return reason.Trim().ToLowerInvariant();
        if (!Enum.IsDefined(typeof(HttpStatusCode), code)) return "unknown status";
        var name = ((HttpStatusCode)code).ToString();
        var words = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsUpper(c) && words.Length > 0) words.Append(' ');
            words.Append(char.ToLowerInvariant(c));
        }
        return words.ToString();
    }
}
