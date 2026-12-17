namespace Vision.Core.Tests;

/// <summary>Ported from BrowserAccessTests.swift: what the browser tools may do without asking, and the addresses they work
/// with.</summary>
public sealed class BrowserAccessTests
{
    [Fact]
    public void ReadingIsLookingAndActingAsTheUserIsActing()
    {
        foreach (var tool in new[] { BrowserCatalog.Navigate, BrowserCatalog.Snapshot, BrowserCatalog.Read, BrowserCatalog.Find,
                                     BrowserCatalog.Screenshot, BrowserCatalog.Scroll, BrowserCatalog.Hover, BrowserCatalog.WaitFor,
                                     BrowserCatalog.Console, BrowserCatalog.Tabs, BrowserCatalog.Network, BrowserCatalog.Downloads,
                                     BrowserCatalog.Resize })
            Assert.True(BrowserAccess.Of(tool) == BrowserAccessKind.Look, tool);
        foreach (var tool in new[] { BrowserCatalog.Click, BrowserCatalog.Type, BrowserCatalog.FillForm, BrowserCatalog.SelectOption,
                                     BrowserCatalog.PressKey, BrowserCatalog.Evaluate, BrowserCatalog.HandleDialog, BrowserCatalog.FillLogin,
                                     BrowserCatalog.Drag, BrowserCatalog.FileUpload })
            Assert.True(BrowserAccess.Of(tool) == BrowserAccessKind.Act, tool);
        Assert.Equal("fill in a form", BrowserAccess.Verb(BrowserCatalog.FillForm));
        Assert.Equal("sign in with a saved password", BrowserAccess.Verb(BrowserCatalog.FillLogin));
        Assert.Equal("use the page", BrowserAccess.Verb(BrowserCatalog.Navigate));
    }

    private static bool Proceeds(BrowserAccessKind access, string? url, PermissionPreset preset) =>
        BrowserAccess.Decision(access, url, preset).Verdict == PermissionVerdict.Proceed;

    [Fact]
    public void WhatAsksUnderEachPreset()
    {
        // Looking never asks.
        Assert.True(Proceeds(BrowserAccessKind.Look, "https://bank.example", PermissionPreset.Plan));
        // Full access never asks.
        Assert.True(Proceeds(BrowserAccessKind.Act, "https://bank.example", PermissionPreset.FullAccess));
        // Workspace-write: the project's own pages go ahead, other sites ask.
        Assert.True(Proceeds(BrowserAccessKind.Act, "http://localhost:3000/", PermissionPreset.WorkspaceWrite));
        Assert.True(Proceeds(BrowserAccessKind.Act, "file:///Users/ada/site/index.html", PermissionPreset.WorkspaceWrite));
        Assert.True(Proceeds(BrowserAccessKind.Act, "file:///C:/Users/ada/site/index.html", PermissionPreset.WorkspaceWrite));
        Assert.True(Proceeds(BrowserAccessKind.Act, "about:blank", PermissionPreset.WorkspaceWrite));
        Assert.False(Proceeds(BrowserAccessKind.Act, "https://github.com/", PermissionPreset.WorkspaceWrite));
        Assert.False(Proceeds(BrowserAccessKind.Act, null, PermissionPreset.WorkspaceWrite)); // an unknown page is not the project's
        // Plan mode asks every time, even on localhost.
        Assert.False(Proceeds(BrowserAccessKind.Act, "http://localhost:3000/", PermissionPreset.Plan));
    }

    [Fact]
    public void TheQuestionSaysWhereAndForHowLong()
    {
        var question = BrowserAccess.Question(BrowserCatalog.Click, "github.com", PermissionPreset.WorkspaceWrite);
        Assert.Contains("click on github.com", question, StringComparison.Ordinal);
        Assert.EndsWith("Allowing covers github.com for the rest of this chat.", question, StringComparison.Ordinal);
        Assert.StartsWith("Browser — the agent wants to click on github.com, acting as you there", question, StringComparison.Ordinal);
        var plan = BrowserAccess.Question(BrowserCatalog.Type, "", PermissionPreset.Plan);
        Assert.Contains("type on this page", plan, StringComparison.Ordinal);
        Assert.EndsWith("Plan mode asks before every action.", plan, StringComparison.Ordinal);
    }

    // MARK: Addresses

    [Fact]
    public void WhatIsTypedBecomesAnAddress()
    {
        Assert.Equal("https://example.com/docs", BrowserUrls.Fixup("example.com/docs"));
        Assert.Equal("http://localhost:3000", BrowserUrls.Fixup("localhost:3000"));
        Assert.Equal("http://192.168.1.20:8080/x", BrowserUrls.Fixup("192.168.1.20:8080/x"));
        Assert.Equal("https://example.com/a?b=c", BrowserUrls.Fixup("https://example.com/a?b=c"));
        Assert.Equal("about:blank", BrowserUrls.Fixup("about:blank"));
        Assert.Equal("https://duckduckgo.com/?q=swift%20concurrency", BrowserUrls.Fixup("swift concurrency"));
        Assert.Equal("https://duckduckgo.com/?q=javascript%3Aalert%281%29", BrowserUrls.Fixup("javascript:alert(1)"));
        Assert.Equal("http://[::1]:8080/x", BrowserUrls.Fixup("[::1]:8080/x"));
        Assert.Equal("https://duckduckgo.com/?q=readme", BrowserUrls.Fixup("readme"));
        Assert.Null(BrowserUrls.Fixup("   "));
        Assert.Null(BrowserUrls.Fixup(null));
    }

    [Fact]
    public void ScriptUrlsAndBrowserPagesAreBlocked()
    {
        Assert.True(BrowserUrls.IsBlocked("javascript:alert(1)"));
        Assert.True(BrowserUrls.IsBlocked(" Chrome://settings"));
        Assert.True(BrowserUrls.IsBlocked("view-source:https://example.com"));
        Assert.True(BrowserUrls.IsBlocked("edge://flags"));
        Assert.False(BrowserUrls.IsBlocked("https://example.com"));
        Assert.False(BrowserUrls.IsBlocked("file:///tmp/a.html"));
    }

    [Fact]
    public void LocalPagesAndSites()
    {
        Assert.True(BrowserUrls.IsLocal("http://127.0.0.1:8000/"));
        Assert.True(BrowserUrls.IsLocal("http://app.localhost/"));
        Assert.True(BrowserUrls.IsLocal("http://[::1]:5173/"));
        Assert.True(BrowserUrls.IsLocal("blob:http://localhost:3000/1234"));
        Assert.True(BrowserUrls.IsLocal("data:text/html,hi"));
        Assert.False(BrowserUrls.IsLocal("http://192.168.1.20/")); // another machine is not this one
        Assert.False(BrowserUrls.IsLocal("https://localhost.example.com/"));
        Assert.False(BrowserUrls.IsLocal("https://127.0.0.1.example.com/")); // a name, not this computer's address
        Assert.Equal("127.0.0.1.example.com", BrowserUrls.Site("https://127.0.0.1.example.com/login"));
        Assert.True(BrowserUrls.IsLocal("http://127.1:8080/")); // short for 127.0.0.1
        Assert.False(BrowserUrls.IsLocal(""));
        // A Windows path or a bare path is not an address (.NET would read either as a file).
        Assert.False(BrowserUrls.IsLocal(@"C:\Users\ada\site\index.html"));
        Assert.False(BrowserUrls.IsLocal("/Users/ada/site/index.html"));

        Assert.Equal("github.com", BrowserUrls.Site("https://www.GitHub.com/ada/vision"));
        Assert.Equal("docs.example.com", BrowserUrls.Site("https://docs.example.com:8443/x"));
        Assert.Equal("", BrowserUrls.Site("http://localhost:3000/"));
        Assert.Equal("", BrowserUrls.Site("file:///C:/Users/ada/site/index.html"));
        Assert.Equal("", BrowserUrls.Site(null));
    }
}
