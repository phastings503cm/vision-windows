using System.Text;

namespace Vision.Core;

// MARK: - What the browser tools may do without asking
//
// As in Vision for macOS: opening and reading pages is like web_fetch, it never asks. Acting on a page — clicking, typing,
// sending forms, running script — acts as the user wherever they are signed in, so it is treated like a shell command that
// changes things: under workspace-write it runs on the project's own pages (a localhost dev server, a local file) and asks
// the first time on any other site (the answer holds for that site in this chat); plan mode asks every time; full access
// never asks.

/// <summary>What a browser tool does to the page it works on.</summary>
public enum BrowserAccessKind
{
    /// <summary>Opens and reads pages: navigate, snapshot, read, find, screenshot, scroll, hover, wait, logs, tabs.</summary>
    Look,
    /// <summary>Acts as the user: clicks, types, fills and sends forms, presses keys, drags, runs script, uploads files,
    /// answers dialogs, signs in.</summary>
    Act,
}

public static class BrowserAccess
{
    public static BrowserAccessKind Of(string tool) => tool switch
    {
        BrowserCatalog.Click or BrowserCatalog.Type or BrowserCatalog.FillForm or BrowserCatalog.SelectOption
            or BrowserCatalog.PressKey or BrowserCatalog.Drag or BrowserCatalog.Evaluate or BrowserCatalog.HandleDialog
            or BrowserCatalog.FileUpload or BrowserCatalog.FillLogin => BrowserAccessKind.Act,
        _ => BrowserAccessKind.Look,
    };

    /// <summary>What an action does, in the words of the question the user is asked.</summary>
    public static string Verb(string tool) => tool switch
    {
        BrowserCatalog.Click => "click",
        BrowserCatalog.Type => "type",
        BrowserCatalog.FillForm => "fill in a form",
        BrowserCatalog.SelectOption => "choose an option",
        BrowserCatalog.PressKey => "press keys",
        BrowserCatalog.Drag => "drag",
        BrowserCatalog.Evaluate => "run JavaScript",
        BrowserCatalog.HandleDialog => "answer a dialog",
        BrowserCatalog.FileUpload => "upload files",
        BrowserCatalog.FillLogin => "sign in with a saved password",
        _ => "use the page",
    };

    /// <summary>The question for acting on a page: what, where, and what an approval covers.</summary>
    public static string Question(string tool, string site, PermissionPreset preset)
    {
        var place = site.Length == 0 ? "this page" : site;
        var what = $"Browser — the agent wants to {Verb(tool)} on {place}, acting as you there (clicks, typing and forms are sent as if you did them).";
        return preset == PermissionPreset.Plan
            ? what + " Plan mode asks before every action."
            : what + $" Allowing covers {place} for the rest of this chat.";
    }

    /// <summary>Whether a call on the page at <paramref name="url"/> may go ahead, or must ask, under <paramref name="preset"/>.</summary>
    public static PermissionDecision Decision(BrowserAccessKind access, string? url, PermissionPreset preset)
    {
        if (access == BrowserAccessKind.Look || preset == PermissionPreset.FullAccess) return PermissionDecision.Proceed;
        if (preset == PermissionPreset.Plan) return PermissionDecision.Ask;
        return BrowserUrls.IsLocal(url) ? PermissionDecision.Proceed : PermissionDecision.Ask;
    }
}

// MARK: - Addresses

public static class BrowserUrls
{
    private static readonly string[] BlockedPrefixes =
        ["edge:", "chrome:", "devtools:", "chrome-extension:", "chrome-untrusted:", "javascript:", "vbscript:", "view-source:"];

    /// <summary>Pages an agent may not open: script URLs and browsers' own pages.</summary>
    public static bool IsBlocked(string url)
    {
        var lower = url.Trim().ToLowerInvariant();
        return BlockedPrefixes.Any(prefix => lower.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>What was typed, as an address: a URL as it is, "example.com/x" with https:// (http:// for localhost and the
    /// local network), anything else as a web search. Null for nothing. Built as text, never normalized through
    /// <see cref="Uri"/> (which would add a slash to a bare host).</summary>
    public static string? Fixup(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) return null;
        if (Scheme(text) is { } scheme)
        {
            // "localhost:3000" / "example.com:8443/x" read as scheme "localhost" / "example.com": a port, not a scheme.
            var rest = text[(scheme.Length + 1)..];
            var digits = 0;
            while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
            var isPort = digits > 0 && (digits == rest.Length || "/?#".Contains(rest[digits]));
            if (!isPort)
            {
                if (scheme.Equals("javascript", StringComparison.OrdinalIgnoreCase)) return Search(text);
                return AsAddress(text) ?? Search(text);
            }
        }
        if (text.Any(char.IsWhiteSpace)) return Search(text);
        if (Host(text) is { } host && LooksLikeHost(host))
        {
            var proto = IsLocalNetwork(host) ? "http" : "https";
            return AsAddress($"{proto}://{text}") ?? Search(text);
        }
        return Search(text);
    }

    /// <summary>The text as an address, with characters an address can't hold percent-encoded; null when it isn't one.</summary>
    private static string? AsAddress(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out _)) return null;
        var output = new StringBuilder(text.Length);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii && rune.Value > 0x20 && rune.Value < 0x7F && !"\"<>\\^`{|}".Contains((char)rune.Value))
            {
                output.Append((char)rune.Value);
                continue;
            }
            var count = rune.EncodeToUtf8(bytes);
            for (var i = 0; i < count; i++) output.Append('%').Append(bytes[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return output.ToString();
    }

    /// <summary>A web search for the text: everything but A–Z, a–z, 0–9 and -._~ is percent-encoded.</summary>
    internal static string Search(string query)
    {
        var output = new StringBuilder("https://duckduckgo.com/?q=");
        foreach (var b in Encoding.UTF8.GetBytes(query))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~') output.Append(c);
            else output.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return output.ToString();
    }

    /// <summary>"https" of "https://x"; null when the text doesn't start with a scheme and a colon.</summary>
    internal static string? Scheme(string text)
    {
        var colon = text.IndexOf(':');
        if (colon <= 0) return null;
        var candidate = text[..colon];
        if (!char.IsAsciiLetter(candidate[0])) return null;
        return candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '.' or '-') ? candidate : null;
    }

    /// <summary>The host of "example.com/x", "localhost:3000", "[::1]:8080/x"; null when it isn't shaped like one.</summary>
    internal static string? Host(string text)
    {
        string host;
        string rest;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close < 0) return null;
            host = text[..(close + 1)];
            rest = text[(close + 1)..];
        }
        else
        {
            var end = text.IndexOfAny(['/', '?', '#', ':']);
            if (end < 0) end = text.Length;
            host = text[..end];
            rest = text[end..];
        }
        if (host.Length == 0) return null;
        if (rest.StartsWith(':'))
        {
            var port = 0;
            while (1 + port < rest.Length && char.IsAsciiDigit(rest[1 + port])) port++;
            if (port is < 1 or > 5) return null;
            rest = rest[(1 + port)..];
        }
        if (rest.Length > 0 && !"/?#".Contains(rest[0])) return null;
        return host;
    }

    internal static bool IsIPv4(string host)
    {
        var parts = host.Split('.');
        return parts.Length == 4 && parts.All(part =>
            part.Length is >= 1 and <= 3 && part.All(char.IsAsciiDigit) && int.Parse(part, System.Globalization.CultureInfo.InvariantCulture) <= 255);
    }

    internal static bool LooksLikeHost(string host)
    {
        var name = host.ToLowerInvariant().TrimEnd('.');
        if (name == "localhost" || name.EndsWith(".localhost", StringComparison.Ordinal) || IsIPv4(name)) return true;
        if (name.StartsWith('[') && name.EndsWith(']'))
            return name[1..^1].All(c => char.IsAsciiHexDigit(c) || c is ':' or '.');
        var labels = name.Split('.');
        if (labels.Length < 2) return false;
        foreach (var label in labels.Where(l => !l.StartsWith("xn--", StringComparison.Ordinal)))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-') return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        }
        // A top-level domain is letters (or an IDN); "readme.md" style names still pass, which is fine for an address box.
        var tld = labels[^1];
        return tld.StartsWith("xn--", StringComparison.Ordinal) || (tld.Length >= 2 && tld.All(char.IsAsciiLetter));
    }

    internal static bool IsLocalNetwork(string host)
    {
        var name = host.ToLowerInvariant();
        if (name == "localhost" || name.EndsWith(".localhost", StringComparison.Ordinal) || name == "[::1]") return true;
        if (!IsIPv4(name)) return false;
        var parts = name.Split('.').Select(p => int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        int a = parts[0], b = parts[1];
        return a == 127 || a == 10 || (a == 192 && b == 168) || (a == 172 && b is >= 16 and <= 31) || (a == 169 && b == 254);
    }

    /// <summary>The project's own pages: this computer (localhost, 127.x, ::1, *.localhost), local files, and pages without a
    /// site (about:blank, data:). Acting on them is like editing inside the project. An unknown address is not local.</summary>
    public static bool IsLocal(string? url)
    {
        var text = (url ?? "").Trim();
        if (text.Length == 0) return false;
        var lower = text.ToLowerInvariant();
        if (lower.StartsWith("about:", StringComparison.Ordinal) || lower.StartsWith("data:", StringComparison.Ordinal)) return true;
        if (lower.StartsWith("blob:", StringComparison.Ordinal)) text = text[5..];
        // Only a real address: .NET would read "C:\x" (and "/x" off Windows) as a file.
        if (Scheme(text) is not { } scheme) return false;
        if (scheme.Equals("file", StringComparison.OrdinalIgnoreCase)) return true;
        if (Parsed(text) is not { } parsed) return false;
        var host = HostName(parsed);
        // 127/8 only as an address: "127.0.0.1.example.com" is a site like any other.
        return host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host == "::1"
               || (host.StartsWith("127.", StringComparison.Ordinal) && IsIPv4(host));
    }

    /// <summary>The site a page belongs to, as the user knows it ("github.com"); "" for local pages.</summary>
    public static string Site(string? url)
    {
        if (url is null || url.Trim().Length == 0 || IsLocal(url)) return "";
        var text = url.Trim();
        if (text.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) text = text[5..];
        if (Scheme(text) is null || Parsed(text) is not { } parsed) return text;
        var host = HostName(parsed);
        if (host.Length == 0) return text;
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    /// <summary>The address as a URI with a scheme of its own (not a drive letter .NET took for a file path).</summary>
    private static Uri? Parsed(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var parsed) && !(parsed.IsFile && !text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            ? parsed
            : null;

    /// <summary>The host, lowercased, without IPv6 brackets.</summary>
    private static string HostName(Uri url)
    {
        var host = url.Host.ToLowerInvariant();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        return host;
    }
}
