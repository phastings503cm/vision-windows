using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The local API server, kept in step with the app
//
// Settings › General › Local API server exposes the default model on 127.0.0.1 (default port 8337) for other programs on
// this PC — an OpenAI-shaped POST /v1/chat/completions, GET /v1/models and GET /health. It always serves whatever the main
// model currently is: change the model in the app and the next request follows. The socket is bound to loopback only,
// so nothing off this PC can reach it, and it needs no authentication.

public sealed partial class AgentHost
{
    private LocalApiServer? _api;

    /// <summary>The server, when it is running (null otherwise).</summary>
    public LocalApiServer? Api => _api;

    /// <summary>The port the setting names (default 8337).</summary>
    public int ApiPort => Config.ApiServerPort;

    /// <summary>
    /// Start the local API server on the configured port if the setting is on. Its model follows the app's primary live.
    /// Returns the bound port, or null when it isn't running (off, or it couldn't bind).
    /// </summary>
    public int? StartApiServer()
    {
        StopApiServer();
        if (!Config.ApiServerEnabled) return null;
        var server = new LocalApiServer(Config.ApiServerPort, () => ApiClient(), () => ApiModel());
        try
        {
            var port = server.Start();
            _api = server;
            return port;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Net.Sockets.SocketException)
        {
            ApiError = server.LastError ?? error.Message;
            return null;
        }
    }

    /// <summary>What the server last failed with (null after a good start).</summary>
    public string? ApiError { get; private set; }

    public void StopApiServer()
    {
        if (_api is null) return;
        _api.Stop();
        _api = null;
    }

    /// <summary>Apply a change to the setting: restart on a new port, or stop.</summary>
    public void RestartApiServer()
    {
        StartApiServer();
        ApiChanged?.Invoke();
    }

    /// <summary>Raised when the server starts or stops (the settings page shows the state).</summary>
    public event Action? ApiChanged;

    /// <summary>The client the server serves: the primary model's, resolved fresh, so a model change applies at once.</summary>
    private ILlmClient? ApiClient()
    {
        try
        {
            if (Config.ActiveProvider is not { } profile) return null;
            return new OpenAiClient(profile);
        }
        catch (Exception error) when (error is LlmException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private string ApiModel() => Config.ActiveProvider?.Model ?? "";
}
