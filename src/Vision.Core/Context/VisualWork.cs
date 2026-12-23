using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Work you can look at
//
// After each turn, and each round of a goal, the chat shows what the work looks like now, or offers to (GoalScreenshot). This decides
// whether there is anything to look at, from what was done rather than by asking a model: the files that changed (a page, a view, a
// scene, a picture), what was used to look at the work (a window, a web page), and, for a goal that is finished, its own words. A wrong
// yes costs one line above the prompt box or a needless picture; a wrong no only means nobody offers. A picture that is taken without
// asking is held to more than an offer is (ChangeOf, beside ReasonFor). A port of Vision for macOS's VisualWork.swift (0.26), with
// Windows paths and folders.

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

        /// <summary>The reason as a sentence, for the offer. (The offer comes after a plain message too, so it doesn't speak of a
        /// goal.)</summary>
        public string Line => this switch
        {
            Files { Names.Count: > 2 } => $"The agent changed {What} that affect what you see.",
            Files => $"The agent changed {What}.",
            Looked l => $"The agent worked with {l.Surface.Words()}.",
            _ => "This goal was about something you can see.",
        };

        /// <summary>What was changed, in a few words: "index.html and style.css".</summary>
        public string What => this switch
        {
            Files { Names.Count: 0 } => "something you can see",
            Files { Names.Count: 1 } f => f.Names[0],
            Files { Names.Count: 2 } f => $"{f.Names[0]} and {f.Names[1]}",
            Files f => $"{f.Names[0]} and {f.Names.Count - 1} other files",
            Looked l => $"something that shows in {l.Surface.Words()}",
            _ => "something you can see",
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
        var seen = files.Where(path => IsVisual(path, roots ?? [], contents)).ToList();
        if (seen.Count > 0) return new Reason.Files(NamesOf(seen));
        if (LastSurface(tools) is { } looked) return new Reason.Looked(looked);
        return DescribesSomethingVisible(goal) ? new Reason.Described() : null;
    }

    /// <summary>The files by name, each once.</summary>
    private static List<string> NamesOf(IEnumerable<string> paths)
    {
        var names = new List<string>();
        foreach (var path in paths)
        {
            var name = Plain(FileName(path));
            if (!names.Contains(name)) names.Add(name);
        }
        return names;
    }

    /// <summary>A file's name for a sentence, also one that a model reads: on one line, and no longer than a name needs to be.</summary>
    private static string Plain(string name)
    {
        var line = new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return line.Length > 80 ? line[..79] + "…" : line;
    }

    /// <summary>What was looked at last, which says best what the result is.</summary>
    private static Surface? LastSurface(IReadOnlyList<string> tools)
    {
        for (var i = tools.Count - 1; i >= 0; i--)
        {
            if (SurfaceOf(tools[i]) is { } seen) return seen;
        }
        return null;
    }

    // MARK: One turn, or one round of a goal

    /// <summary>What a turn or a round changed that a person can see.</summary>
    /// <param name="Files">The files that show it, by their whole path, the oldest change first. None when it only showed on
    /// <paramref name="Surface"/>: a server's code was changed, and then the page it makes was looked at.</param>
    /// <param name="Sources">The changed files behind it: Files, or the code when it only showed on Surface. A picture taken after the
    /// last of them was changed shows the work as it is now.</param>
    /// <param name="Surface">What the agent looked at last.</param>
    /// <param name="Moves">A picture would miss the point (see <see cref="MovementMatters"/>).</param>
    public sealed record Change(IReadOnlyList<string> Files, IReadOnlyList<string> Sources, Surface? Surface, bool Moves)
    {
        public Reason Reason => Files.Count == 0 ? new Reason.Looked(Surface ?? VisualWork.Surface.Screen) : new Reason.Files(NamesOf(Files));

        /// <summary>Whether one of its files has one of these extensions.</summary>
        internal bool Has(IReadOnlySet<string> extensions) => Files.Any(f => extensions.Contains(Extension(f)));
    }

    /// <summary>Whether a turn or a round changed something to look at. It takes more than <see cref="ReasonFor"/>, because a picture
    /// may be taken without asking: words alone don't count, and neither does looking around. A page looked something up on is not the
    /// result, nor are the notes written from it; code that was changed, and then looked at at work, is.</summary>
    /// <param name="request">What was asked for, which may say that it moves.</param>
    public static Change? ChangeOf(string request, IReadOnlyList<string> files, IReadOnlyList<string> tools, IReadOnlyList<string>? roots,
                                   Func<string, string?> contents)
    {
        roots ??= [];
        var seen = files.Where(path => IsVisual(path, roots, contents)).ToList();
        var looked = LastSurface(tools);
        IReadOnlyList<string> sources = seen;
        if (seen.Count == 0)
        {
            if (looked is null) return null;
            sources = files.Where(path => CodeExtensions.Contains(Extension(path)) && !IsTest(path, roots)).ToList();
            if (sources.Count == 0) return null;
        }
        var moves = MovementMatters(request, seen, roots, contents);
        return new Change(seen, sources, looked, moves);
    }

    /// <summary>Program code, which can change what someone sees without saying so.</summary>
    private static readonly HashSet<string> CodeExtensions = new(StringComparer.Ordinal)
    {
        "py", "rb", "go", "rs", "js", "mjs", "cjs", "ts", "java", "kt", "swift", "c", "cc", "cpp", "h", "hpp", "m", "mm",
        "cs", "fs", "ex", "exs", "dart", "lua", "scala", "clj", "pl", "zig", "sql", "graphql",
    };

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

    internal static string Extension(string path)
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

    /// <summary>Tools that change no file: a run that used only these and those that say which files they wrote has nothing to look
    /// for on disk (the same list as Vision for macOS's AgentTool.nonMutatingTools).</summary>
    public static readonly IReadOnlySet<string> NonMutatingTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "read_file", "read_many_files", "glob", "grep", "list_directory", "web_fetch", "todo_write", "exit_plan_mode",
        "use_skill", "vault_search", "memory_search", "memory_save", "memory_forget", "goal_complete",
        "goal_blocked", "queue_task", "propose_skill",
    };

    /// <summary>Whether one of these tools may have written files that no tool call names, as a command, a subagent or a plugin can:
    /// only then is it worth looking for them (<see cref="Made"/>).</summary>
    public static bool MayLeaveFiles(IReadOnlyList<string> tools) =>
        tools.Any(t => !NonMutatingTools.Contains(t) && !TellingTools.Contains(t));

    /// <summary>Tools that change no file, or say which.</summary>
    private static readonly IReadOnlySet<string> TellingTools = new HashSet<string>(ClosingReason.LookingTools.Concat(
        ["write_file", "edit", "process_read", "process_stop", "process_list", "agent_status", "agent_stop"]), StringComparer.Ordinal);

    /// <summary>The finished files in <paramref name="root"/> that were written at or after <paramref name="start"/>: what a script
    /// drew, rendered or exported, which no tool call names. Full paths, the newest <paramref name="limit"/> of them, the oldest
    /// change first. Tests and the folders of dependencies and build products are left out, hidden folders and links aren't gone
    /// into, and the look around is bounded (<see cref="WalkEntries"/>, <see cref="WalkTime"/>): it is only for a picture. Reads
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
        "screenshot" or "screen_watch" or RecordVideo.ToolName or "ui_tree" or "mouse" or "keyboard" or "focus_app" => Surface.Screen,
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

    public static bool DescribesSomethingVisible(string goal) => Matches(VisibleWords, goal);

    private static bool Matches(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    // MARK: Does it have to be seen moving?

    /// <summary>Whether a picture would miss the point: a game, an animation, a transition, a shader, something dragged. Then the work
    /// is shown with record_video, otherwise with a picture. The same sources as <see cref="ReasonFor"/>, in the same order: the files
    /// that were changed, then what was asked for.
    ///
    /// What is not taken for movement is a style sheet's <c>transition:</c>. Nearly every page has one, on its buttons, and each change
    /// to such a page would come with a video of a page standing still. Asked for in words, it counts.</summary>
    public static bool MovementMatters(string goal, IReadOnlyList<string> files, IReadOnlyList<string>? roots, Func<string, string?> contents)
    {
        if (files.Any(path => Moves(path, roots ?? [], contents))) return true;
        return Matches(MovingWords, goal);
    }

    public static bool Moves(string path, IReadOnlyList<string> roots, Func<string, string?> contents)
    {
        if (IsTest(path, roots)) return false;
        var ext = Extension(path);
        if (MovingExtensions.Contains(ext)) return true;
        if (!MovingMarkers.TryGetValue(ext, out var signs) || contents(path) is not { } text) return false;
        return signs.Any(sign => text.Contains(sign, StringComparison.Ordinal));
    }

    /// <summary>Game scenes, scripts and shaders, and files that are a moving picture themselves.</summary>
    private static readonly HashSet<string> MovingExtensions = new(StringComparer.Ordinal)
    {
        "tscn", "scn", "gd", "gdshader", "shader", "glsl", "hlsl", "wgsl", "frag", "vert", "unity", "prefab",
        "mp4", "mov", "m4v", "webm", "avi", "gif",
    };

    /// <summary>What in a file's text says that it moves.</summary>
    private static readonly Dictionary<string, string[]> MovingMarkers = BuildMovingMarkers();

    private static Dictionary<string, string[]> BuildMovingMarkers()
    {
        string[] style = ["@keyframes", "animation:", "animation-name:", "scroll-timeline", "view-transition"];
        string[] script = ["requestAnimationFrame", "getContext(", "from 'three'", "from \"three\"", "three.module", "phaser", "Phaser",
                           "pixi.js", "gsap", "framer-motion", "motion/react", "react-spring", "lottie", ".animate(",
                           "AnimatePresence", "startViewTransition", "<Transition", "<canvas", "dragstart", "onDrag", "useDraggable",
                           "Draggable"];
        string[] page = [.. style, .. script];
        string[] jvm = ["ObjectAnimator", "AnimatedVisibility", "animateFloatAsState", "Animatable(", "rememberInfiniteTransition",
                        "detectDragGestures", "com.badlogic"];
        string[] native = ["<SDL", "raylib.h", "<SFML", "<GLFW", "glfwSwapBuffers"];
        string[] apple = ["withAnimation", ".animation(", ".transition(", "matchedGeometryEffect", "TimelineView", "PhaseAnimator",
                          "keyframeAnimator", "import SpriteKit", "import SceneKit", "import RealityKit", "CADisplayLink",
                          "CABasicAnimation", "UIView.animate", "NSAnimationContext", "DragGesture", "MTKView"];
        return new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["css"] = style, ["scss"] = style, ["sass"] = style, ["less"] = style,
            ["js"] = script, ["mjs"] = script, ["ts"] = script,
            ["html"] = page, ["htm"] = page, ["jsx"] = page, ["tsx"] = page, ["vue"] = page, ["svelte"] = page, ["astro"] = page,
            ["swift"] = apple,
            ["kt"] = jvm, ["java"] = jvm,
            ["dart"] = ["AnimationController", "AnimatedContainer", "AnimatedBuilder", "Hero(", "Draggable", "package:flame/"],
            ["py"] = ["import pygame", "import arcade", "import pyglet", "import turtle", "from ursina", "FuncAnimation", "manim", "moviepy"],
            ["cs"] = ["using UnityEngine", "Microsoft.Xna", "DoubleAnimation", "using Godot"],
            ["c"] = native, ["cc"] = native, ["cpp"] = native, ["h"] = native, ["hpp"] = native,
            ["rs"] = ["bevy", "macroquad", "ggez"],
            ["go"] = ["ebiten"],
            ["lua"] = ["love."],
        };
    }

    /// <summary>Words that ask for something that moves. ("Slides" alone is a presentation, "motion" and "jump" have too many other
    /// meanings.)</summary>
    private static readonly Regex MovingWords = new(
        @"(?<![\w-])(?:" + string.Join("|",
            "games?", "gameplay", "animat(?:e|es|ed|ing|ions?)", "(?<!state )transitions?", "sprites?", "shaders?", "particles?",
            "physics", "parallax", "gifs?", "videos?", "fps", "frame ?rate", "spinners?", "carousels?", "confetti",
            "drag(?:s|ged|ging|gable)?", "swip(?:e|es|ing)", "bounc(?:e|es|ing|y)", "fad(?:e|es|ing)",
            "slid(?:e|es|ing) (?:in|out|up|down|over)", "player (?:moves?|movement|jumps?)", "enem(?:y|ies)") + @")(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
}

// MARK: - The picture of the work

/// <summary>How the agent is asked to show its work, and which of its captures to keep.
///
/// The agent takes the picture rather than the app, because only it knows how to bring the result up: the page may need its server,
/// the game its engine, the app a build. It is asked in one of two ways. A run that is about to end is asked by itself (ShowWork, in
/// ClosingAsk), for what the chat may do without a question. And the user can ask, by clicking the offer (<see cref="Request"/>): then
/// the run may look at the screen without asking again, since that is what the click is for.</summary>
public static class GoalScreenshot
{
    /// <summary>The user's bubble in the chat, when they took up the offer.</summary>
    public const string Prompt = "📸 Take a screenshot of the finished work";
    public const string VideoPrompt = "🎬 Record a video of the finished work";

    public static string Bubble(bool moves) => moves ? VideoPrompt : Prompt;
    public static bool IsPrompt(string text) => text == Prompt || text == VideoPrompt;

    /// <summary>The most pictures one card keeps.</summary>
    public const int Limit = 4;

    /// <summary>Which ways of taking a picture the chat has: this PC's own screen (<c>screenshot</c>), the user's browser
    /// (<c>browser_screenshot</c>), a phone or tablet (<c>device_screenshot</c>; none on Windows yet), picture files in the project
    /// (<c>view_image</c>; with the screen when not said, since the two tools come together).</summary>
    public sealed record Means
    {
        public Means(bool screen, bool browser, bool device, bool? files = null)
        {
            Screen = screen;
            Browser = browser;
            Device = device;
            Files = files ?? screen;
        }

        public bool Screen { get; init; }
        public bool Browser { get; init; }
        public bool Device { get; init; }
        public bool Files { get; init; }
        public bool Any => Screen || Browser || Device || Files;
        /// <summary>It can record what moves (record_video).</summary>
        public bool Records => Screen || Device;
        public static Means None { get; } = new(false, false, false);

        /// <summary>Whether one of these ways can show the change. A page needs the browser, an app its device, and a picture is
        /// opened as the file it is; the screen shows them all.</summary>
        public bool CanShow(VisualWork.Change change)
        {
            if (Screen) return true;
            if (Browser && (change.Surface == VisualWork.Surface.Web || change.Has(Pages))) return true;
            if (Device && (change.Surface == VisualWork.Surface.Device || change.Has(Apps))) return true;
            return Files && change.Has(Pictures);
        }

        /// <summary>What a browser shows, and what makes a page.</summary>
        private static readonly IReadOnlySet<string> Pages = new HashSet<string>(StringComparer.Ordinal)
        {
            "html", "htm", "css", "scss", "sass", "less", "js", "mjs", "ts", "jsx", "tsx", "vue", "svelte", "astro", "mdx",
            "ejs", "hbs", "pug", "erb", "cshtml", "razor", "php", "phtml", "twig", "liquid", "njk", "jinja", "j2",
            "svg", "pdf",
        };

        /// <summary>What makes a phone app.</summary>
        private static readonly IReadOnlySet<string> Apps = new HashSet<string>(StringComparer.Ordinal)
        {
            "swift", "storyboard", "xib", "m", "mm", "kt", "java", "xml", "dart", "js", "ts", "jsx", "tsx",
        };

        /// <summary>What view_image and record_video open as a file.</summary>
        private static readonly IReadOnlySet<string> Pictures = new HashSet<string>(StringComparer.Ordinal)
        {
            "png", "jpg", "jpeg", "gif", "webp", "heic", "tiff", "bmp", "mp4", "mov", "m4v",
        };
    }

    /// <summary>How to capture each kind of work with what the chat has, a line each.</summary>
    /// <param name="moves">The work has to be seen moving.</param>
    /// <param name="acts">The run may use the keyboard and the mouse without a question.</param>
    /// <param name="sees">The model is given the pictures. One that isn't has to make sure by other means that there is something on
    /// them.</param>
    public static string Ways(Means means, bool moves, bool acts, bool sees = true)
    {
        var ways = new List<string>();
        if (means.Browser)
            ways.Add("- A web page: open it in the browser from this PC (its localhost address, or the file itself) and use `browser_screenshot`.");
        if (means.Device) ways.Add("- A phone or tablet app: run it on its simulator, emulator or device and use `device_screenshot`.");
        if (means.Screen)
            ways.Add("- An app or a game: run it and use `screenshot` with `window` set to its name, so nothing else on the screen is in the picture.");
        if (means.Files)
            ways.Add("- A picture file you made (an icon, a chart, a render): use `view_image` on it. A video file: `record_video` with `file` set to it.");
        if (moves && means.Records)
        {
            var source = means.Screen ? (means.Device ? "`window` or `device`" : "`window`") : "`device`";
            var play = acts ? "Play it with `actions` if it only moves when played." : "Leave out `actions`: they need the user's permission.";
            ways.Add($"- What moves (a game, an animation, a drag): a still says little, so record a few seconds of it with `record_video` instead, with {source} set to its name. {play}");
        }
        if (means.Screen || means.Browser || means.Device)
            ways.Add("- What has to keep running for it (a server, an app, a game): start it with `process_start` and end it with `process_stop`. Never with `run_shell_command`, which waits until it ends.");
        if (!sees) ways.Add($"- To make sure that it is up without seeing it: {TextLooks(means)}.");
        return string.Join("\n", ways);
    }

    /// <summary>How a model that isn't given pictures finds out what is up.</summary>
    public static string TextLooks(Means means)
    {
        var looks = new List<string>();
        if (means.Browser) looks.Add("`browser_snapshot` for a page");
        if (means.Device) looks.Add("`device_ui` for a device");
        if (means.Screen) looks.Add("`ui_tree` for an app");
        looks.Add("`process_read` for what it printed");
        return string.Join(", ", looks);
    }

    /// <summary>What the user's click on the offer asks for. (Compaction finds the goal in it.)</summary>
    public static string Request(string goal, Means means, bool moves = false, bool acts = false, bool sees = true)
    {
        var check = "Look at each capture. If it is blank, still loading, covered by something or not the finished work, put that " +
                    "right and capture it again.";
        var wrong = "If the capture shows something wrong, say so and leave it for the user to decide.";
        var say = "what it shows";
        if (!sees)
        {
            check = "You aren't given the pictures, only the user is. So before each capture, make sure by what you can read that " +
                    "the finished work is up and has finished loading.";
            wrong = "If you notice something wrong, say so and leave it for the user to decide.";
            say = "what you captured, not how it looks";
        }
        return
            $"{Compaction.PictureOpener} \"{(moves ? "Record Video" : "Take Screenshot")}\" to see the result. Their click allows you to capture it.\n\n" +
            $"FINISHED GOAL: {goal}\n\n" +
            "Bring the finished work up the way a user would see it, starting whatever it needs if it isn't running, and capture it:\n" +
            Ways(means, moves, acts, sees) + "\n\n" +
            $"{check} The user gets the newest capture of each window, page address or device, up to " +
            $"{Limit} in all, so leave each one showing the work at its best. One is usually enough. Capture the whole " +
            "window or what the tab shows, not a part of the screen and not a full-length page. Take the pictures " +
            "yourself, not through a subagent: only your own reach the user.\n\n" +
            $"Change none of the work itself. {wrong} Stop anything you started only for this. Then say in one or two " +
            $"sentences {say}. If there is no way to show the work, say why in one sentence.";
    }

    /// <summary>One capture the run made. <paramref name="Target"/>: what it was of — a window's name, a part of the screen
    /// ("x,y,w,h"), a page's address, a device, a file. <paramref name="Picture"/>: the picture; empty for a clip.</summary>
    public sealed record Capture(string Tool, string Target, MessageAttachment Picture)
    {
        /// <summary>The clip, when it is one: already kept on disk (record_video does), for the card to play.</summary>
        public RecordedClip? Clip { get; init; }
        /// <summary>A file the agent opened to show it, rather than a look at the work itself. (The only picture that comes from
        /// record_video is a GIF file.)</summary>
        public bool IsFile { get; init; } = Tool is "view_image" or RecordVideo.ToolName;
        /// <summary>When it was taken: what was changed after that isn't in it.</summary>
        public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;

        /// <summary>A clip the run recorded (or loaded): its picture is empty.</summary>
        public static Capture OfClip(string tool, string target, RecordedClip clip) =>
            new(tool, target, new MessageAttachment(AttachmentKind.File, clip.Name, [])) { Clip = clip, IsFile = clip.IsWorkFile };
    }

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

    /// <summary>The captures worth keeping (see <see cref="Newest"/>). The run's last one says which kind to go by: picture files the
    /// agent opened are the result when it ended on one (a render, or a page it could only draw to a file), and otherwise a mock-up it
    /// compared with. A part of the screen is a look at some detail, and counts only when nothing whole was captured. The whole screen
    /// beside a window of its own was a look at whether the work had come up, and shows the rest of the user's desktop: it counts only
    /// when no window was captured. A clip is a view of its own beside a picture of the same window.</summary>
    public static IReadOnlyList<Capture> Kept(IReadOnlyList<Capture> captures)
    {
        var files = captures.Count > 0 && captures[^1].IsFile;
        var sameKind = captures.Where(c => c.IsFile == files).ToList();
        var views = sameKind.Where(c => !IsPartOfScreen(c.Target)).ToList();
        if (views.Any(c => c.Tool is "screenshot" or RecordVideo.ToolName && !IsWholeScreen(c))) views.RemoveAll(IsWholeScreen);
        return Newest(views.Count == 0 ? sameKind : views, Limit);
    }

    /// <summary>The pictures of <see cref="Kept"/>.</summary>
    public static IReadOnlyList<MessageAttachment> Keep(IReadOnlyList<Capture> captures) =>
        Kept(captures).Where(c => c.Clip is null).Select(c => c.Picture).ToList();

    /// <summary>Whether a capture may go on a card that nobody asked for, as a picture of <paramref name="change"/>. The agent takes
    /// pictures for many reasons: of a page it read something up on, of a window of the user's, of their phone. So this says yes only
    /// where the work comes up, and a wrong no costs an offer at most. (What the user asked for with a click isn't held to it. Which
    /// picture files count, the app knows: the ones made meanwhile.)</summary>
    public static bool Shows(VisualWork.Change change, Capture capture)
    {
        if (capture.IsFile) return true;
        if (capture.Tool.StartsWith("browser_", StringComparison.Ordinal))
        {
            // A page from this PC or its network. (A web build of a game or a Flutter app is one too, which its files don't say. Those
            // of a desktop or phone app do say that it isn't.)
            var onlyNative = change.Files.Count > 0 && change.Files.All(f => NativeOnly.Contains(VisualWork.Extension(f)));
            return !onlyNative && BrowserPages.IsNearby(AddressOf(capture));
        }
        if (capture.Tool.StartsWith("device_", StringComparison.Ordinal))
        {
            if (change.Files.Count == 0) return change.Surface == VisualWork.Surface.Device;
            return change.Files.Any(f => !Documents.Contains(VisualWork.Extension(f)) || IsAsset(f));
        }
        // The screen: a window by its name, and not whatever else is open.
        return !IsWholeScreen(capture) && !IsPartOfScreen(capture.Target);
    }

    /// <summary>A picture that belongs to an app: its icon, a sprite.</summary>
    private static bool IsAsset(string path)
    {
        var lower = path.Replace('\\', '/').ToLowerInvariant();
        return lower.Contains(".xcassets/") || lower.Contains("/res/") || lower.Contains("/assets/");
    }

    /// <summary>What only a desktop app, a phone or a tablet shows.</summary>
    private static readonly IReadOnlySet<string> NativeOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        "swift", "storyboard", "xib", "m", "mm", "kt", "java", "xaml",
    };

    /// <summary>Pictures and documents, which are opened by themselves and not in an app that is being made.</summary>
    private static readonly IReadOnlySet<string> Documents = new HashSet<string>(StringComparer.Ordinal)
    {
        "png", "jpg", "jpeg", "gif", "webp", "avif", "heic", "icns", "ico", "bmp", "tiff", "svg", "psd", "ai", "eps",
        "pdf", "pptx", "potx", "odp", "key", "docx", "mp4", "mov", "webm", "m4v",
    };

    /// <summary>What the captures are of, for the card: a page's address, a window, a device, a file. Null without captures.</summary>
    public static string? SubjectOf(IReadOnlyList<Capture> captures)
    {
        var names = new List<string>();
        foreach (var capture in captures)
        {
            var name = Label(capture);
            if (!names.Contains(name)) names.Add(name);
        }
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    private static string Label(Capture capture)
    {
        var target = capture.Target.Trim();
        if (capture.IsFile) return Path.GetFileName(target.Replace('/', Path.DirectorySeparatorChar)) is { Length: > 0 } file ? file : target;
        if (capture.Tool.StartsWith("browser_", StringComparison.Ordinal)) return Page(target, capture.Tool == BrowserCatalog.Batch);
        if (capture.Tool.StartsWith("device_", StringComparison.Ordinal))
            return target is "" or "current" || target.StartsWith("device_", StringComparison.Ordinal) ? "the device" : target;
        if (IsPartOfScreen(target)) return "a part of the screen";
        return target.Length == 0 || target == capture.Tool ? "the screen" : target;
    }

    /// <summary>A page by its address, as short as it can be: "localhost:3000/cart", "index.html" for a file.
    /// <paramref name="numbered"/>: the picture's number in its batch comes after the address.</summary>
    private static string Page(string target, bool numbered)
    {
        var address = numbered ? WithoutNumber(target) : target;
        // Where going back or forward, or to another tab, led isn't known.
        if (address.StartsWith("back#", StringComparison.Ordinal) || address.StartsWith("forward#", StringComparison.Ordinal)
            || address.StartsWith("tab#", StringComparison.Ordinal))
            return "a web page";
        if (address.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            var slash = address.TrimEnd('/').LastIndexOf('/');
            return slash < 0 ? address : address[(slash + 1)..];
        }
        foreach (var scheme in new[] { "https://", "http://" })
        {
            if (address.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) address = address[scheme.Length..];
        }
        address = address.TrimEnd('/');
        // (No address at all: the browser was on the page already.)
        if (!address.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) && !address.Any(c => c is '.' or ':' or '/')) return "a web page";
        return address.Length > 60 ? address[..59] + "…" : address;
    }

    private static string AddressOf(Capture capture) => capture.Tool == BrowserCatalog.Batch ? WithoutNumber(capture.Target) : capture.Target;

    private static string WithoutNumber(string target)
    {
        var hash = target.LastIndexOf('#');
        return hash < 0 ? target : target[..hash];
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
