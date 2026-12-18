using System.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// The user's own browser: with Ludworks Browser installed and Settings › General › Your browser on, every chat gets the
// browser_* tools (sent to the browser's local agent API) and the "Using the browser" block in its prompt. Each chat drives
// the browser as a session of its own — its window and tabs, labelled with the chat's name, and the sites it was allowed to
// act on — kept across engine rebuilds and dropped with the chat.
public sealed partial class AgentHost
{
    private IBrowserBackend? _browser;
    private bool _browserChosen;
    private bool _browserSettingWatched;
    private readonly Dictionary<string, BrowserChat> _browserChats = new();

    /// <summary>The browser the browser_* tools drive: Ludworks Browser once it is installed (looked for until it is found),
    /// otherwise null. Tests set their own, or null, before the first message.</summary>
    public IBrowserBackend? Browser
    {
        get
        {
            if (!_browserChosen && _browser is null && LudworksBrowser.InstalledApp is not null)
            {
                _browser = new LudworksBrowser();
                // Installed while Vision runs: chats built without it get the tools from their next message.
                _engines.Clear();
            }
            return _browser;
        }
        set
        {
            _browser = value;
            _browserChosen = true;
        }
    }

    /// <summary>The browser_* tools are switched on and there is a browser to drive.</summary>
    public bool BrowserOn => Config.BrowserToolsEnabled && Browser is not null;

    /// <summary>Before each turn, while the tools are on and Ludworks Browser hasn't been found: looks again, so a browser
    /// installed while Vision runs reaches the chats already open (their engines are rebuilt with the tools).</summary>
    private void LookForBrowser()
    {
        if (Config.BrowserToolsEnabled) _ = Browser;
    }

    /// <summary>The "Using the browser" block of a chat's prompt, with its leading blank line; "" while the tools are off.</summary>
    private string BrowserPromptSection()
    {
        WatchBrowserSetting();
        return BrowserOn ? "\n\n" + BrowserRules.Ludworks : "";
    }

    /// <summary>The browser_* tools for the chat being built (none while they are off). They are built-ins, so a plugin can't
    /// take their names.</summary>
    private IReadOnlyList<IToolExecutor> BrowserToolsFor(SessionVM vm) =>
        BrowserOn && Browser is { } browser ? ToolRegistry.BrowserTools(browser, BrowserChatFor(vm)) : [];

    /// <summary>The chat as the browser sees it: made once per chat, so its tabs and the sites it was allowed to act on outlive
    /// engine rebuilds. Its name labels the chat's browser window and follows a rename.</summary>
    private BrowserChat BrowserChatFor(SessionVM vm)
    {
        if (_browserChats.TryGetValue(vm.Id, out var chat))
        {
            chat.Title = vm.Title;
            return chat;
        }
        chat = new BrowserChat(vm.Id, vm.Title);
        _browserChats[vm.Id] = chat;
        var named = chat;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionVM.Title)) named.Title = vm.Title;
        };
        return chat;
    }

    /// <summary>Whether the chat has used the browser since it was opened (for tests).</summary>
    internal bool HasBrowserChat(string sessionId) => _browserChats.ContainsKey(sessionId);

    /// <summary>Switching the browser tools on or off reaches every chat from its next message: their engines are rebuilt
    /// with or without the tools and the prompt block. Watched from the first engine on (before it, there is nothing to
    /// rebuild).</summary>
    private void WatchBrowserSetting()
    {
        if (_browserSettingWatched) return;
        _browserSettingWatched = true;
        Config.PropertyChanged += OnBrowserSettingChanged;
    }

    private void OnBrowserSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppConfig.BrowserToolsEnabled)) _engines.Clear();
    }
}
