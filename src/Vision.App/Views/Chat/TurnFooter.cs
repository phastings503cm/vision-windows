using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

/// <summary>One quiet line under a finished turn (Vision for macOS 0.23): "4 files changed › · Review · 12 prompts ›". The files
/// open as chips under it (each opens in the editor); Review opens the Changed Files panel (Ctrl+Shift+G) and is left out while
/// it is open; the prompts open in the Prompts panel (Ctrl+Shift+H). Shown only while the chat is idle, so the bottom of the
/// transcript doesn't shift as files change mid-turn, and only when there is something to say: a changed file, or more than one
/// prompt.</summary>
public sealed partial class TurnFooter : ObservableObject
{
    public const string ReviewToolTip = "Open the changed files, with what git says changed (Ctrl+Shift+G)";
    public const string PromptsToolTip = "This chat's prompts: how each one went, copy one out, add it to the box or jump to it (Ctrl+Shift+H)";

    private SessionVM? _session;

    /// <summary>The files this chat's tools touched, newest first, as chips (shown when <see cref="FilesOpen"/>).</summary>
    public ObservableCollection<ChangedFileChip> Files { get; } = [];

    [ObservableProperty] private bool _isVisible;

    /// <summary>The chips are shown (closed for each chat at first; they appear on demand).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsChips), nameof(FilesToolTip))] private bool _filesOpen;

    /// <summary>"4 files changed".</summary>
    [ObservableProperty] private string _filesLabel = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrompts), nameof(PromptsLabel), nameof(ShowsPromptsSeparator))]
    private int _promptCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsChips), nameof(ShowsReview), nameof(ShowsPromptsSeparator))]
    private bool _hasFiles;

    /// <summary>False while the Changed Files panel is open: it says it all, with what git says changed.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsReview))] private bool _reviewOffered = true;

    public bool HasPrompts => PromptCount > 1;
    /// <summary>"12 prompts".</summary>
    public string PromptsLabel => $"{PromptCount} prompts";
    public bool ShowsChips => FilesOpen && HasFiles;
    public bool ShowsReview => HasFiles && ReviewOffered;
    public bool ShowsPromptsSeparator => HasFiles && HasPrompts;
    public string FilesToolTip => FilesOpen ? "Hide the files" : "Show the files this chat's tools touched";

    public SessionVM? Session
    {
        get => _session;
        set
        {
            if (_session is not null)
            {
                _session.ChangedFiles.CollectionChanged -= OnFilesChanged;
                _session.PropertyChanged -= OnSessionChanged;
                _session.PromptsChanged -= Refresh;
            }
            _session = value;
            FilesOpen = false;
            if (_session is not null)
            {
                _session.ChangedFiles.CollectionChanged += OnFilesChanged;
                _session.PropertyChanged += OnSessionChanged;
                _session.PromptsChanged += Refresh;
            }
            Rebuild();
        }
    }

    private void OnFilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // (The prompt history is a plain list: a turn ending is when its count is read again.)
        if (e.PropertyName is nameof(SessionVM.Running) or nameof(SessionVM.Cwd)) Rebuild();
    }

    /// <summary>"1 file changed", "4 files changed".</summary>
    public static string FilesChanged(int count) => $"{count} file{(count == 1 ? "" : "s")} changed";

    private void Rebuild()
    {
        Files.Clear();
        if (_session is { } session)
        {
            foreach (var change in session.ChangedFiles)
            {
                var name = session.WorkspacePath is { } root && change.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? Path.GetRelativePath(root, change.Path)
                    : Path.GetFileName(change.Path);
                var (key, fallback, label) = change.Kind switch
                {
                    FileChangeKind.Created => ("SystemFillColorSuccessBrush", Colors.SeaGreen, "created"),
                    FileChangeKind.Deleted => ("SystemFillColorCriticalBrush", Colors.IndianRed, "deleted"),
                    _ => ("SystemFillColorCautionBrush", Colors.DarkOrange, "modified"),
                };
                Files.Add(new ChangedFileChip(change.Path, name, ThemeService.Brush(key, fallback), $"{change.Path} — {label}"));
            }
        }
        HasFiles = Files.Count > 0;
        FilesLabel = FilesChanged(Files.Count);
        Refresh();
    }

    private void Refresh()
    {
        PromptCount = _session?.PromptHistory.Count ?? 0;
        IsVisible = _session is { Running: false } && (HasFiles || HasPrompts);
    }
}
