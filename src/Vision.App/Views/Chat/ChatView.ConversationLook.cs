using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - How the conversation looks (Vision for macOS 0.23)
//
// The transcript shows its window of rows folded (ToolRunFolder): every run of finished tool calls is one quiet grey line —
// "Ran 2 commands, edited a file ›" — that opens to the calls. The window's pages count those lines and start where a run
// starts (TranscriptWindow.Folding.cs), so a page coming in above never cuts a line in two. Find, the Prompts timeline's jumps and
// the row held in place while a page comes in all work through the line a call is folded into: a jump to a folded call opens
// its line and lands on the call.

public partial class ChatView
{
    private ToolRunFolder? _folder;

    /// <summary>Show <paramref name="window"/>'s rows folded. The folder folds once per change of the window (a page, a jump, a
    /// trim) rather than once per row it moves, and before the window tells anyone else it changed.</summary>
    private void AttachFolder(TranscriptWindow<ChatEntryVM> window)
    {
        _folder = new ToolRunFolder(window.Items, deferred: true);
        window.Changed += _folder.Flush;
        _rows.Collection = _folder.Rows;
    }

    private void DetachFolder(TranscriptWindow<ChatEntryVM> window)
    {
        if (_folder is null) return;
        window.Changed -= _folder.Flush;
        _folder.Dispose();
        _folder = null;
    }

    /// <summary>The row the transcript shows <paramref name="entry"/> in: itself, or the line it is folded into.</summary>
    private object? ShownRowFor(ChatEntryVM entry) => _folder?.RowFor(entry);

    /// <summary>The same, with a line opened so the call itself is on screen.</summary>
    private object? OpenedRowFor(ChatEntryVM entry)
    {
        var shown = ShownRowFor(entry);
        if (shown is ToolRunRow { IsExpanded: false } line)
        {
            line.IsExpanded = true;
            Transcript.UpdateLayout();
        }
        return shown;
    }

    /// <summary>A folded call's own line inside its opened run (<paramref name="container"/> is the run's row); null when
    /// <paramref name="row"/> isn't one.</summary>
    private static FrameworkElement? CallContainer(FrameworkElement container, ChatEntryVM row)
    {
        if (container is not ContentPresenter { Content: ToolRunRow } || row is not ToolEntryVM) return null;
        container.UpdateLayout();
        return FindDescendant<ItemsControl>(container, c => c.Name == "Calls") is { } calls
            ? calls.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement
            : null;
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found && match(found)) return found;
            if (FindDescendant(child, match) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>A run's line clicked: it opens to each call (or shuts). Growth a click causes is the reader's own: the follow
    /// rules keep what they opened in view (TranscriptScrollDriver).</summary>
    private void ToolRun_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ToolRunRow line) line.IsExpanded = !line.IsExpanded;
    }

    private void InitConversationLook()
    {
        // The turn footer leaves Review out while the Changed Files panel is open (it says it all).
        _files.ReviewOffered = !_model.ChangedFilesShown;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.ChangedFilesShown)) _files.ReviewOffered = !_model.ChangedFilesShown;
        };
    }

    /// <summary>The to-do list's line clicked: it opens to the items (or shuts).</summary>
    private void TodoLine_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TodosEntryVM list) list.IsExpanded = !list.IsExpanded;
    }

    // MARK: The turn footer: "4 files changed › · Review · 12 prompts ›"

    private void TurnFiles_Click(object sender, RoutedEventArgs e) => _files.FilesOpen = !_files.FilesOpen;

    private void TurnReview_Click(object sender, RoutedEventArgs e) => _model.ShowChangedFiles();

    private void TurnPrompts_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.ShowPrompts(session);
    }

    // MARK: The composer row (Vision for macOS 0.23)

    /// <summary>The permission preset as an icon: secondary for the usual Workspace write, the accent for Plan only, red for Full
    /// access; "Workspace write: Reads anywhere…" on hover, and "Permissions: Workspace write" to a screen reader.</summary>
    private void UpdatePresetIcon(PermissionPreset preset)
    {
        PresetGlyph.Text = Icons.ForPreset(preset);
        PresetGlyph.SetResourceReference(TextBlock.ForegroundProperty, PresetTint(preset));
        PresetInfo.ToolTip = PresetToolTip(preset);
        System.Windows.Automation.AutomationProperties.SetName(PresetInfo, PresetAccessibleName(preset));
    }

    internal static string PresetTint(PermissionPreset preset) => preset switch
    {
        PermissionPreset.FullAccess => "SystemFillColorCriticalBrush",
        PermissionPreset.Plan => "AccentTextFillColorPrimaryBrush",
        _ => "TextFillColorSecondaryBrush",
    };

    internal static string PresetToolTip(PermissionPreset preset) => $"{preset.Label()}: {preset.Detail()}";

    internal static string PresetAccessibleName(PermissionPreset preset) => $"Permissions: {preset.Label()}";

    /// <summary>The context meter's tooltip ends with the last turn's tokens (they used to sit in the row):
    /// "Last turn: 12,345 tokens in · 678 out."</summary>
    internal static string LastTurnLine(LlmUsage? usage) =>
        usage is { } u ? $"\nLast turn: {u.PromptTokens:N0} tokens in · {u.CompletionTokens:N0} out." : "";

    // MARK: Skill lists for "/" and the empty chat's openers (Vision for macOS 0.23 SlashSkillCache)

    /// <summary>The skills <paramref name="session"/>'s project offers, from the shared list (<see cref="SkillListCache"/>): what is
    /// cached for its project, revision and sources, or nothing yet — the list is then read off the UI thread and
    /// <paramref name="whenLoaded"/> runs (on the UI thread) if the same chat is still shown.</summary>
    private IReadOnlyList<Skill> CachedSkills(SessionVM session, Action whenLoaded)
    {
        var project = session.WorkspacePath;
        var revision = _model.Host.SkillsRevision;
        var sources = _model.Config.SkillSources;
        if (SkillListCache.Shared.Cached(project, revision, sources) is { } skills) return skills;
        _ = LoadSkillsAsync(session, project, revision, sources, whenLoaded);
        return [];
    }

    private async Task LoadSkillsAsync(SessionVM session, string? project, int revision, SkillSources sources, Action whenLoaded)
    {
        await SkillListCache.Shared.LoadAsync(project, revision, sources, _model.Host.SkillLocations);
        // Back on the UI thread: still this chat, and the list it asked for is the one now in the cache.
        if (ReferenceEquals(_session, session) && SkillListCache.Shared.Cached(project, revision, sources) is not null) whenLoaded();
    }

    // MARK: Self-test

    internal ToolRunFolder? SelfTestFolder => _folder;
    internal TurnFooter SelfTestTurnFooter => _files;
}

// MARK: - The working line (Vision for macOS 0.23)
//
// While the agent works between replies — a tool running, thinking, a retry — one steady row under the transcript says what it is
// doing, instead of spinners that come and go with each call: "Stopping…", the retry line, what the app is doing ("Waiting for
// the mouse…", a compaction), the call running ("Run dotnet test", and how long once it has run 5 seconds: "Run dotnet test · 2m
// 10s"), "Thinking… 12s", else "Working…". The running call's card isn't drawn (the transcript folds it into its run's line once
// it finishes), and the line above the composer that named it is gone; the jump pill names it while the reader is away.

public sealed partial class ThinkingFooter
{
    /// <summary>A call runs this long before the line counts its time.</summary>
    public const int ClockAfterSeconds = 5;
    /// <summary>The most of a call's preview the line shows, cut in the middle (the end of a command or path is what tells it).</summary>
    public const int PreviewLength = 100;

    /// <summary>The headline wraps (a retry's countdown); every other one is a single line.</summary>
    [ObservableProperty] private bool _wraps;

    /// <summary>"Run dotnet test", "Run dotnet test · 2m 10s" (once it has run <see cref="ClockAfterSeconds"/> s); a skill reads as the
    /// skill ("Using the pdf skill").</summary>
    public static string ToolLine(ToolEntryVM tool, DateTimeOffset now)
    {
        var line = tool.IsSkill ? tool.Label : $"{tool.Label} {MiddleTrim(tool.Preview.Replace('\r', ' ').Replace('\n', ' ').Trim(), PreviewLength)}".TrimEnd();
        var seconds = (int)(now - tool.At).TotalSeconds;
        return seconds >= ClockAfterSeconds ? $"{line} · {ToolRunSummary.Elapsed(seconds)}" : line;
    }

    /// <summary><paramref name="text"/> cut to <paramref name="max"/> characters with "…" in the middle.</summary>
    internal static string MiddleTrim(string text, int max)
    {
        if (text.Length <= max) return text;
        var head = (max - 1) * 3 / 5;
        return TextUtil.Prefix(text, head) + "…" + TextUtil.Suffix(text, max - 1 - head);
    }
}
