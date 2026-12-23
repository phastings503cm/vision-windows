using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Work you can look at
//
// When a /goal (or a task-list task) finishes, Vision offers a screenshot of the result if there is anything to look at. This
// decides whether there is, from what the goal did rather than by asking a model: the files it changed (a page, a view, a
// scene, a picture), what it used to look at its work (a window, a web page), and, last, the goal's own words. A wrong yes costs
// one line above the prompt box; a wrong no only means nobody offers. A port of Vision for macOS's VisualWork.swift (0.25),
// with Windows paths and folders.

public static class VisualWork
{
    /// <summary>Why the work is worth a picture.</summary>
    public abstract record Reason
    {
        /// <summary>Files that change what someone sees, by name, in the order they were changed.</summary>
        public sealed record Files(IReadOnlyList<string> Names) : Reason
        {
            public bool Equals(Files? other) => other is not null && Names.SequenceEqual(other.Names, StringComparer.Ordinal);
            public override int GetHashCode() => Names.Count;
        }

        /// <summary>Something the agent looked at while it worked.</summary>
        public sealed record Looked(Surface Surface) : Reason;

        /// <summary>The goal's own words were about something visible.</summary>
        public sealed record Described : Reason;

        /// <summary>The reason as a sentence, for the offer.</summary>
        public string Line => this switch
        {
            Files { Names.Count: 0 } => "This goal changed something you can see.",
            Files { Names.Count: 1 } f => $"This goal changed {f.Names[0]}.",
            Files { Names.Count: 2 } f => $"This goal changed {f.Names[0]} and {f.Names[1]}.",
            Files f => $"This goal changed {f.Names[0]} and {f.Names.Count - 1} other files that affect what you see.",
            Looked l => $"This goal worked with {l.Surface.Words()}.",
            _ => "This goal was about something you can see.",
        };
    }

    public enum Surface { Screen, Web, Device }

    /// <summary>"an app on your screen", "a web page", "an app on a phone or tablet".</summary>
    public static string Words(this Surface surface) => surface switch
    {
        Surface.Screen => "an app on your screen",
        Surface.Web => "a web page",
        _ => "an app on a phone or tablet",
    };

    /// <summary>Why a finished goal is worth a picture, or null when there is nothing to look at.</summary>
    /// <param name="goal">What the goal asked for.</param>
    /// <param name="files">The paths it changed, oldest first.</param>
    /// <param name="tools">The names of the tools it used.</param>
    /// <param name="roots">The folders it worked in, which say what a folder's name means: <c>Tests\</c> inside a project holds
    /// its tests, while a project that itself sits in a folder called "test" is a project like any other.</param>
    /// <param name="contents">The start of a file's text, for files whose name alone doesn't say (null: can't be read).</param>
    public static Reason? ReasonFor(string goal, IReadOnlyList<string> files, IReadOnlyList<string> tools,
                                    IReadOnlyList<string>? roots, Func<string, string?> contents)
    {
        var names = new List<string>();
        foreach (var path in files)
        {
            if (!IsVisual(path, roots ?? [], contents)) continue;
            var name = FileName(path);
            if (!names.Contains(name)) names.Add(name);
        }
        if (names.Count > 0) return new Reason.Files(names);
        // The one it used last says best what the result is.
        for (var i = tools.Count - 1; i >= 0; i--)
        {
            if (SurfaceOf(tools[i]) is { } seen) return new Reason.Looked(seen);
        }
        return DescribesSomethingVisible(goal) ? new Reason.Described() : null;
    }

    // MARK: Files

    /// <summary>Whether changing the file changes what someone sees. (<paramref name="roots"/>: see <see cref="ReasonFor"/>.)</summary>
    public static bool IsVisual(string path, IReadOnlyList<string> roots, Func<string, string?> contents)
    {
        if (IsTest(path, roots)) return false;
        var lower = path.Replace('\\', '/').ToLowerInvariant();
        if (lower.Contains(".xcassets/") || lower.Contains("/res/layout") || lower.Contains("/res/drawable")) return true;
        var ext = Extension(lower);
        if (VisualExtensions.Contains(ext)) return true;
        if (!Markers.TryGetValue(ext, out var signs) || contents(path) is not { } text) return false;
        return signs.Any(sign => text.Contains(sign, StringComparison.Ordinal));
    }

    /// <summary>Tests are about the interface without being one. Judged by the part of the path inside <paramref name="roots"/>;
    /// a file outside all of them (or with none given) is judged by its name alone, since the folders above it say nothing about
    /// it.</summary>
    public static bool IsTest(string path, IReadOnlyList<string> roots)
    {
        var inside = Relative(path, roots) ?? FileName(path);
        var parts = inside.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (parts.Take(parts.Length - 1).Any(IsTestFolder)) return true;
        var name = parts[^1];
        var lower = name.ToLowerInvariant();
        if (lower.Contains(".test.") || lower.Contains(".spec.") || lower.StartsWith("test_", StringComparison.Ordinal)) return true;
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("_tests", StringComparison.OrdinalIgnoreCase)
               || EndsInTestWord(stem);
    }

    private static bool IsTestFolder(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is "test" or "tests" or "spec" or "specs" or "__tests__" or "__snapshots__"
               || lower.EndsWith("_test", StringComparison.Ordinal) || lower.EndsWith("_tests", StringComparison.Ordinal)
               || lower.EndsWith("-test", StringComparison.Ordinal) || lower.EndsWith("-tests", StringComparison.Ordinal)
               || EndsInTestWord(name);
    }

    /// <summary>"AppTests", "androidTest": the word with its capital, right after a small letter or a digit. ("contests" and
    /// "latest" only end like it.)</summary>
    private static bool EndsInTestWord(string name)
    {
        foreach (var word in new[] { "Test", "Tests" })
        {
            if (!name.EndsWith(word, StringComparison.Ordinal) || name.Length == word.Length) continue;
            var before = name[name.Length - word.Length - 1];
            if (char.IsLower(before) || char.IsDigit(before)) return true;
        }
        return false;
    }

    /// <summary>The part of <paramref name="path"/> inside the deepest of <paramref name="roots"/> that holds it, or null when none
    /// does. (Compared the way Windows does: either slash, any case.)</summary>
    private static string? Relative(string path, IReadOnlyList<string> roots)
    {
        var full = Normal(path);
        string? deepest = null;
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root)) continue;
            var folder = Normal(root).TrimEnd('/');
            var prefix = folder + "/";
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = full[prefix.Length..];
            if (deepest is null || rest.Length < deepest.Length) deepest = rest;
        }
        return deepest;
    }

    private static string Normal(string path) => path.Replace('\\', '/');

    private static string FileName(string path)
    {
        var normal = Normal(path).TrimEnd('/');
        var slash = normal.LastIndexOf('/');
        return slash < 0 ? normal : normal[(slash + 1)..];
    }

    private static string Extension(string path)
    {
        var name = FileName(path);
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? "" : name[(dot + 1)..].ToLowerInvariant();
    }

    /// <summary>Kinds of file that are always something to look at: pages, their styles and templates, interface files, game
    /// scenes and shaders, pictures and diagrams, slides and documents, videos and 3D models. ("dot" isn't here: a Word template
    /// and a Graphviz graph share it.)</summary>
    private static readonly HashSet<string> VisualExtensions = new(StringComparer.Ordinal)
    {
        "html", "htm", "css", "scss", "sass", "less", "jsx", "tsx", "vue", "svelte", "astro", "mdx",
        "ejs", "hbs", "pug", "erb", "cshtml", "razor", "php", "phtml", "twig", "liquid", "njk", "jinja", "j2",
        "storyboard", "xib", "xaml", "axaml", "qml", "glade", "kv", "uxml", "uss",
        "tscn", "scn", "gd", "gdshader", "shader", "glsl", "hlsl", "unity", "prefab",
        "svg", "png", "jpg", "jpeg", "gif", "webp", "avif", "heic", "icns", "ico", "bmp", "tiff",
        "psd", "xcf", "sketch", "fig", "ai", "eps", "drawio", "mmd",
        "pdf", "pptx", "potx", "odp", "docx",
        "mp4", "mov", "webm", "m4v",
        "gltf", "glb", "blend", "fbx", "stl", "obj", "dae", "usd", "usda", "usdz",
    };

    /// <summary>Files that may or may not be something to look at: what in their text says they are.</summary>
    private static readonly Dictionary<string, string[]> Markers = BuildMarkers();

    private static Dictionary<string, string[]> BuildMarkers()
    {
        string[] web = ["from 'react'", "from \"react\"", "react-dom", "document.createElement", "document.querySelector",
                        "document.getElementById", "getContext('2d')", "getContext(\"2d\")", "requestAnimationFrame",
                        "from 'three'", "from \"three\"", "phaser", "pixi.js", "BrowserWindow"];
        string[] jvm = ["androidx.compose", "android.widget", "android.view", "javax.swing", "java.awt", "javafx"];
        string[] native = ["<SDL", "imgui", "<QWidget", "<QtWidgets", "<QMainWindow", "<GLFW", "<SFML", "raylib.h", "<gtk/"];
        string[] apple = ["<UIKit/", "<AppKit/", "<Cocoa/"];
        return new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["swift"] = ["import SwiftUI", "import AppKit", "import UIKit", "import SpriteKit", "import SceneKit", "import RealityKit"],
            ["kt"] = jvm, ["java"] = jvm,
            ["dart"] = ["package:flutter/"],
            ["js"] = web, ["mjs"] = web, ["ts"] = web,
            ["py"] = ["import tkinter", "from tkinter", "customtkinter", "PyQt", "PySide", "import pygame", "import turtle",
                      "import streamlit", "import gradio", "matplotlib", "plotly", "from kivy", "import arcade",
                      "import seaborn", "dearpygui", "bokeh", "altair", "pptx", "reportlab", "weasyprint", "fpdf",
                      "moviepy", "manim"],
            ["cs"] = ["using UnityEngine", "System.Windows", "Microsoft.Maui", "Avalonia"],
            ["c"] = native, ["cc"] = native, ["cpp"] = native, ["h"] = native, ["hpp"] = native,
            ["m"] = apple, ["mm"] = apple,
            ["rs"] = ["egui", "eframe", "bevy", "iced", "winit", "ratatui"],
            ["go"] = ["fyne.io", "ebiten", "gioui.org"],
            ["lua"] = ["love.graphics"],
            // Keynote slides, which are a zip archive, or somebody's private key.
            ["key"] = ["PK\u0003\u0004"],
        };
    }

    // MARK: Files a command made

    /// <summary>The finished files in <paramref name="root"/> that were written at or after <paramref name="start"/>: what a script
    /// drew, rendered or exported, which no tool call names. Full paths, the newest <paramref name="limit"/> of them, the oldest
    /// change first. Tests and the folders of dependencies and build products are left out, hidden folders and links aren't gone
    /// into, and the look around is bounded (<see cref="WalkEntries"/>, <see cref="WalkTime"/>): it is only for an offer. Reads
    /// the disk, so not for the UI thread.</summary>
    public static IReadOnlyList<string> Made(DateTimeOffset start, string root, int limit = 50) =>
        Made(start, root, limit, WalkEntries, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static IReadOnlyList<string> Made(DateTimeOffset start, string root, int limit, int entries, string home)
    {
        string folder;
        try
        {
            folder = Path.GetFullPath(root).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return [];
        }
        if (limit <= 0 || !MayWalk(folder, home) || !Directory.Exists(folder)) return [];
        var clock = Stopwatch.StartNew();
        var found = new List<(string Path, DateTimeOffset At)>();
        var seen = 0;
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = new DirectoryInfo(directory).EnumerateFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }
            try
            {
                foreach (var child in children)
                {
                    if (++seen > entries || clock.Elapsed > WalkTime) return Newest(found, limit);
                    var attributes = child.Attributes;
                    if ((attributes & FileAttributes.Hidden) != 0 || child.Name.StartsWith('.')) continue;
                    if (child is DirectoryInfo)
                    {
                        // A link to a folder isn't walked into.
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (SkippedFolders.Contains(child.Name) || IsTestFolder(child.Name)) continue;
                        pending.Push(child.FullName);
                        continue;
                    }
                    if (!FinishedExtensions.Contains(Extension(child.Name))) continue;
                    var at = new DateTimeOffset(child.LastWriteTimeUtc, TimeSpan.Zero);
                    if (at < start || IsTest(child.FullName, [folder])) continue;
                    found.Add((child.FullName, at));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // A folder that went away or turned out unreadable half way: what was found so far counts.
            }
        }
        return Newest(found, limit);
    }

    private static IReadOnlyList<string> Newest(List<(string Path, DateTimeOffset At)> found, int limit) =>
        found.OrderBy(f => f.At).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).TakeLast(limit).Select(f => f.Path).ToList();

    /// <summary>The most files and folders <see cref="Made"/> looks at, and the longest it takes.</summary>
    private const int WalkEntries = 20_000;
    private static readonly TimeSpan WalkTime = TimeSpan.FromSeconds(2);

    /// <summary>Whether <see cref="Made"/> may go through this folder: not a whole drive, the Users folder, the user's own folder
    /// or one above it, Windows itself or the programs' folders, nor the user's AppData — except inside one app's folder there
    /// (a chat without a project works in Vision's own, %APPDATA%\Vision).</summary>
    public static bool MayWalk(string path, string home)
    {
        string folder, own;
        try
        {
            folder = Path.GetFullPath(path).TrimEnd('\\', '/');
            own = Path.GetFullPath(home).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (folder.Length == 0) return false;
        bool Is(string other) => string.Equals(folder, other, StringComparison.OrdinalIgnoreCase);
        bool Inside(string parent) => parent.Length > 0 && folder.StartsWith(parent.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        // A drive's root ("C:\"), or a share's ("\\server\share").
        var rawRoot = Path.GetPathRoot(folder + Path.DirectorySeparatorChar) ?? "";
        if (rawRoot.Length == 0 || Is(rawRoot) || Is(rawRoot.TrimEnd('\\', '/'))) return false;
        foreach (var system in new[] { "Users", "Windows", "Program Files", "Program Files (x86)", "ProgramData" })
        {
            var place = Path.Combine(rawRoot, system);
            if (Is(place) || (system != "Users" && Inside(place))) return false;
        }
        if (Is(own) || own.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        var appData = Path.Combine(own, "AppData");
        if (Is(appData) || Inside(appData))
        {
            foreach (var kind in new[] { "Roaming", "Local" })
            {
                if (Inside(Path.Combine(appData, kind))) return true;
            }
            return false;
        }
        return true;
    }

    /// <summary>Dependencies, build products and reports about the code (compared in any case): what is in them isn't the
    /// result.</summary>
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "build", "dist", "out", "target", "deriveddata", "pods", "carthage", "vendor", "venv", "env",
        "__pycache__", "coverage", "htmlcov", "playwright-report", "test-results", "bin", "obj", "packages",
    };

    /// <summary>Kinds of file that are a result in themselves: pictures, pages, documents, videos and 3D models. No source files
    /// (styles, components, scenes): pulling from git writes those too, and what the agent wrote itself is already known.</summary>
    public static readonly IReadOnlySet<string> FinishedExtensions = new HashSet<string>(StringComparer.Ordinal)
    {
        "html", "htm", "pdf", "pptx", "potx", "odp", "key", "docx",
        "svg", "png", "jpg", "jpeg", "gif", "webp", "avif", "heic", "icns", "ico", "bmp", "tiff",
        "psd", "xcf", "sketch", "fig", "ai", "eps",
        "mp4", "mov", "webm", "m4v",
        "gltf", "glb", "blend", "fbx", "stl", "obj", "dae", "usd", "usda", "usdz",
    };

    // MARK: Tools

    /// <summary>What using a tool says the work was on. Acting on a web page (a click, typing, a form, a batch of steps) or taking
    /// a picture of one counts. Opening, reading, searching and inspecting one doesn't: looking something up is not the result,
    /// and running script in a page is mostly a way of reading it.</summary>
    public static Surface? SurfaceOf(string tool) => tool switch
    {
        "screenshot" or "screen_watch" or "ui_tree" or "mouse" or "keyboard" or "focus_app" => Surface.Screen,
        "browser_screenshot" or "browser_click" or "browser_type" or "browser_fill_form" or "browser_select_option"
            or "browser_press_key" or "browser_drag" or "browser_file_upload" or "browser_batch" => Surface.Web,
        "device_launch" or "device_screenshot" or "device_ui" or "device_tap" or "device_swipe" or "device_type" => Surface.Device,
        _ => null,
    };

    // MARK: Words

    /// <summary>Words that are nearly always about something visible. "Window", "page", "design" and "graph" on their own are not
    /// here: a context window, a page of results, a schema's design and a dependency graph have nothing to show. Neither do the
    /// images that containers, disks and virtual machines start from, or the big picture.</summary>
    private static readonly Regex VisibleWords = new(
        @"(?<![\w-])(?:" + string.Join("|",
            "ui", "gui", "ux", "user interface", "screenshots?", "buttons?", "modals?", "pop-?ups?", "dialogs?", "toolbars?",
            "sidebars?", "tooltips?", "drop-?downs?", "web ?pages?", "web ?sites?",
            "(?:home|landing|login|settings|sign-?up) ?(?:pages?|screens?)", "css", "style ?sheets?", "layouts?",
            "(?:dark|light) mode", "animations?", "sprites?", "shaders?", "icons?", "logos?", "wallpapers?", "posters?",
            "mock-?ups?", "wireframes?", "dashboards?", "charts?", "colou?r schemes?", "fonts?", "games?",
            "visual(?:ly|s)?", "graphical", "graphics",
            "slides?", "slide ?decks?", "presentations?", "pdfs?", "videos?", "diagrams?", "flow ?charts?", "plots?",
            "photos?", "(?<!big )pictures?", "infographics?", "banners?", "thumbnails?", "qr codes?",
            "(?<!docker )(?<!container )(?<!base )(?<!disk )(?<!vm )(?<!system )images?") + @")(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    public static bool DescribesSomethingVisible(string goal)
    {
        try
        {
            return VisibleWords.IsMatch(goal);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

// MARK: - The screenshot of a finished goal

/// <summary>The agent's instructions for showing the finished work, and which of its captures to keep.
///
/// The agent takes the picture rather than the app, because only it knows how to bring the result up: the page may need its
/// server, the game its engine, the app a build. The user's click asks for exactly this, so the run may look at the screen
/// without asking again.</summary>
public static class GoalScreenshot
{
    /// <summary>The user's bubble in the chat.</summary>
    public const string Prompt = "📸 Take a screenshot of the finished work";

    /// <summary>The most pictures one card keeps.</summary>
    public const int Limit = 4;

    /// <summary>Which ways of taking a picture the chat has: this PC's own screen (<c>screenshot</c>, <c>view_image</c>), the
    /// user's browser (<c>browser_screenshot</c>), a phone or tablet (<c>device_screenshot</c>; none on Windows yet).</summary>
    public sealed record Means(bool Screen, bool Browser, bool Device)
    {
        public bool Any => Screen || Browser || Device;
        public static Means None { get; } = new(false, false, false);
    }

    public static string Request(string goal, Means means)
    {
        var ways = new List<string>();
        if (means.Browser) ways.Add("- A web page: open it in the browser and use `browser_screenshot`.");
        if (means.Device) ways.Add("- A phone or tablet app: run it on its simulator, emulator or device and use `device_screenshot`.");
        if (means.Screen)
        {
            ways.Add("- An app or a game: run it and use `screenshot` with `window` set to its name, so nothing else on the screen is in the picture.");
            ways.Add("- A picture file you made (an icon, a chart, a render): use `view_image` on it.");
        }
        return
            $"{Compaction.PictureOpener} \"Take Screenshot\" to see the result. Their click allows you to capture it.\n\n" +
            $"FINISHED GOAL: {goal}\n\n" +
            "Bring the finished work up the way a user would see it, starting whatever it needs if it isn't running, and capture it:\n" +
            string.Join("\n", ways) + "\n\n" +
            "Look at each capture. If it is blank, still loading, covered by something or not the finished work, put that right and " +
            "capture it again. The user gets the newest capture of each window, page address or device, up to " +
            $"{Limit} in all, so leave each one showing the work at its best. One is usually enough. Capture the whole window or what " +
            "the tab shows, not a part of the screen and not a full-length page. Take the pictures yourself, not through a subagent: " +
            "only your own reach the user.\n\n" +
            "Change none of the work itself. If the picture shows something wrong, say so and leave it for the user to decide. Stop " +
            "anything you started only for this. Then say in one or two sentences what the picture shows. If there is no way to show " +
            "the work, say why in one sentence.";
    }

    /// <summary>One capture the run made. <paramref name="Target"/>: what it was of — a window's name, a part of the screen
    /// ("x,y,w,h"), a page's address, a device, a file.</summary>
    public sealed record Capture(string Tool, string Target, MessageAttachment Picture);

    /// <summary>The newest capture of each view, newest <paramref name="limit"/> of them, in the order they were taken: an earlier
    /// try at the same thing was blank, or still loading.</summary>
    public static IReadOnlyList<Capture> Newest(IReadOnlyList<Capture> captures, int limit)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<Capture>();
        for (var i = captures.Count - 1; i >= 0 && kept.Count < limit; i--)
        {
            if (seen.Add(captures[i].Tool + "\0" + captures[i].Target)) kept.Add(captures[i]);
        }
        kept.Reverse();
        return kept;
    }

    /// <summary>The captures worth keeping (see <see cref="Newest"/>). The run's last one says which kind to go by: picture files
    /// the agent opened are the result when it ended on one (a render, or a page it could only draw to a file), and otherwise a
    /// mock-up it compared with. A part of the screen is a look at some detail, and counts only when nothing whole was captured.
    /// The whole screen beside a window of its own was a look at whether the work had come up, and shows the rest of the user's
    /// desktop: it counts only when no window was captured.</summary>
    public static IReadOnlyList<MessageAttachment> Keep(IReadOnlyList<Capture> captures)
    {
        var files = captures.Count > 0 && captures[^1].Tool == "view_image";
        var sameKind = captures.Where(c => (c.Tool == "view_image") == files).ToList();
        var views = sameKind.Where(c => !IsPartOfScreen(c.Target)).ToList();
        if (views.Any(c => c.Tool == "screenshot" && !IsWholeScreen(c))) views.RemoveAll(IsWholeScreen);
        return Newest(views.Count == 0 ? sameKind : views, Limit).Select(c => c.Picture).ToList();
    }

    /// <summary>Whether a capture is of the whole screen: a screen tool given neither a window nor an area, which leaves its own
    /// name as the target.</summary>
    private static bool IsWholeScreen(Capture capture) =>
        capture.Tool is "screenshot" or "screen_watch" && (capture.Target.Length == 0 || capture.Target == capture.Tool);

    /// <summary>Whether a capture's target is an area of the screen ("100, 200, 800, 600").</summary>
    public static bool IsPartOfScreen(string target)
    {
        var parts = target.Split(',');
        return parts.Length == 4 && parts.All(p => double.TryParse(p.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _));
    }
}
