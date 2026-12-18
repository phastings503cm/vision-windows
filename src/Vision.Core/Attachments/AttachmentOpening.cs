namespace Vision.Core;

// MARK: - Opening a file from an attachment card
//
// A click on a file's card in the composer, or under a sent message, opens the file the way Explorer would — it stands in for
// the Mac's Quick Look, which only ever looks. A file whose "open" runs something (a program, a script, an installer, a
// shortcut) is shown in Explorer instead: the card may name it from a line of text that came from anywhere (a recalled prompt,
// a paste, a chat made elsewhere), and looking at an attachment must never start a program.

public static class AttachmentOpening
{
    /// <summary>The kinds of file Windows runs, installs or follows when they are opened.</summary>
    private static readonly HashSet<string> Runs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".cpl", ".msc", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".ws", ".hta", ".sct", ".jar", ".msi", ".msp", ".mst", ".appx", ".appxbundle", ".msix", ".msixbundle",
        ".appinstaller", ".application", ".appref-ms", ".gadget", ".inf", ".reg", ".lnk", ".url", ".scf", ".library-ms",
        ".settingcontent-ms", ".search-ms", ".diagcab", ".chm", ".xll", ".website",
    };

    /// <summary>Whether opening <paramref name="path"/> would run, install or follow something rather than show it.</summary>
    public static bool RunsWhenOpened(string path)
    {
        var name = path.TrimEnd(' ', '.');
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot > name.LastIndexOfAny(['\\', '/']) && Runs.Contains(name[dot..]);
    }
}
