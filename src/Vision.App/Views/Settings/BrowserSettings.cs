using System.IO;
using System.Net.Http;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

/// <summary>Settings › General › Your browser: whether the agent may use the user's own Ludworks Browser (the browser_* tools),
/// and how the browser is right now.</summary>
internal static class BrowserSettings
{
    public static void AddTo(Panel page, AppModel model)
    {
        var config = model.Config;
        var state = Ui.Secondary("");
        page.Children.Add(Ui.Section("Your browser"));
        page.Children.Add(Ui.Row("Let the agent use my browser",
            "Drives your own Ludworks Browser; acting on a page asks once per site.",
            Ui.Toggle(config.BrowserToolsEnabled, on =>
            {
                config.BrowserToolsEnabled = on;
                ShowState();
            }), Icons.Globe, below: state).WithHelp(
            "The browser_* tools. The agent drives your own Ludworks Browser — its own tabs, your signed-in sites. Acting on a " +
            $"page asks once per site (plan mode asks every time). Needs Ludworks Browser with AI agent access on: {LudworksBrowser.AccessHint}."));
        ShowState();

        // Whether the browser is there and lets Vision in: asked off the UI thread (a file and a request to 127.0.0.1 that
        // answers at once). Nothing is started from here.
        async void ShowState()
        {
            if (!config.BrowserToolsEnabled)
            {
                state.Text = "Off: the agent has no browser tools.";
                return;
            }
            switch (model.Host.Browser)
            {
                case null:
                    state.Text = "Ludworks Browser isn't installed on this PC, so the agent has no browser tools.";
                    return;
                case LudworksBrowser ludworks:
                    state.Text = "Asking Ludworks Browser…";
                    try
                    {
                        var (_, text) = await Task.Run(() => ludworks.DescribeAsync());
                        if (config.BrowserToolsEnabled) state.Text = text;
                    }
                    catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
                    {
                        state.Text = $"Ludworks Browser didn't answer: {error.Message}";
                    }
                    return;
                default:
                    state.Text = "";
                    return;
            }
        }
    }
}
