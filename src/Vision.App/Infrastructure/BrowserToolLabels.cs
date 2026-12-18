namespace Vision.App.Infrastructure;

/// <summary>How the browser_* tool calls read in a chat (Vision for macOS's labels).</summary>
public static class BrowserToolLabels
{
    private static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["browser_navigate"] = "Browse",
        ["browser_snapshot"] = "Page snapshot",
        ["browser_find"] = "Find on page",
        ["browser_read"] = "Read page",
        ["browser_click"] = "Browser click",
        ["browser_type"] = "Browser type",
        ["browser_fill_form"] = "Fill form",
        ["browser_select_option"] = "Choose option",
        ["browser_press_key"] = "Browser key",
        ["browser_hover"] = "Browser hover",
        ["browser_scroll"] = "Browser scroll",
        ["browser_drag"] = "Browser drag",
        ["browser_screenshot"] = "Page screenshot",
        ["browser_wait_for"] = "Wait for page",
        ["browser_evaluate"] = "Run page script",
        ["browser_console_messages"] = "Page console",
        ["browser_network_requests"] = "Page network",
        ["browser_handle_dialog"] = "Answer dialog",
        ["browser_file_upload"] = "Upload file",
        ["browser_fill_login"] = "Browser sign-in",
        ["browser_tabs"] = "Browser tabs",
        ["browser_downloads"] = "Browser downloads",
        ["browser_resize"] = "Resize viewport",
        ["browser_batch"] = "Browser batch",
    };

    /// <summary>The label of a browser tool; null for any other tool.</summary>
    public static string? For(string name) => Labels.GetValueOrDefault(name);
}
