using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Runs of tool calls folded into one line (Vision for macOS 0.23)
//
// The transcript shows its window of rows through this projection: every run of finished tool calls is one quiet grey line —
// "Ran 2 commands, edited a file ›" — that opens to the calls, one line each; a call still running isn't drawn (the working line
// under the transcript names it and counts its time) and joins its run's line when it finishes; a skill and a call that
// captured pictures stand on their own. The rules are TranscriptFolding's (Vision.Core). The rows keep their identity — a
// message is itself, a line is the same ToolRunRow while its first call is the same — and Rows changes by the smallest edit
// (the rows before and after what changed stay put), so the virtualizing panel keeps its place, the row being read can be held
// while a page comes in, and a line the reader opened stays open as calls join it. A line known by its first call changes its
// identity only when that call leaves the window (pages start where runs start, TranscriptWindow.Folding.cs, so a page coming in
// above never does that).

/// <summary>A run of finished tool calls shown as one line ("Ran 2 commands, edited a file"), opening to each call.</summary>
public sealed partial class ToolRunRow : ObservableObject
{
    internal ToolRunRow(ToolEntryVM first)
    {
        First = first;
        Id = TranscriptFolding.GroupPrefix + first.Id;
    }

    /// <summary>"tools-" + the first call's id.</summary>
    public string Id { get; }

    /// <summary>The call the line is known by.</summary>
    internal ToolEntryVM First { get; }

    /// <summary>The calls on the line, in order.</summary>
    public ObservableCollection<ToolEntryVM> Calls { get; } = [];

    /// <summary>What the calls did, as a sentence: "Ran 2 commands, edited 3 files, 1 failed".</summary>
    [ObservableProperty] private string _summary = "";

    /// <summary>Opened to show each call.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShownCalls), nameof(ToolTip))] private bool _isExpanded;

    /// <summary>The space under the line: closer when another tool row follows.</summary>
    [ObservableProperty] private double _gapBelow = ToolEntryVM.TurnGap;

    /// <summary>The calls while the line is open (none are laid out while it is shut).</summary>
    public IEnumerable<ToolEntryVM>? ShownCalls => IsExpanded ? Calls : null;

    public string ToolTip => IsExpanded ? "Hide these tool calls" : "Show each tool call and its result";

    /// <summary>Make the line hold <paramref name="calls"/> (most often: one more at the end), and say what they did.</summary>
    internal void SetCalls(IReadOnlyList<ToolEntryVM> calls)
    {
        ToolRunFolder.Apply(Calls, calls);
        Summary = ToolRunFolder.SummaryOf(calls);
    }
}

/// <summary>The transcript's rows with every run of finished tool calls folded into one <see cref="ToolRunRow"/>. UI thread
/// only, like the rows it watches.</summary>
public sealed class ToolRunFolder : IDisposable
{
    private readonly ObservableCollection<ChatEntryVM> _source;
    private readonly bool _deferred;
    private bool _dirty;
    private bool _disposed;
    /// <summary>Each line, by its first call (an id can repeat across turns: "call-0"; the call itself can't).</summary>
    private readonly Dictionary<ToolEntryVM, ToolRunRow> _lines = new(ReferenceEqualityComparer.Instance);
    /// <summary>The first calls of lines the reader opened: a line made afresh for one of them (a page let go and brought back)
    /// opens again.</summary>
    private readonly HashSet<ToolEntryVM> _open = new(ReferenceEqualityComparer.Instance);
    /// <summary>Each row's place in <see cref="Rows"/>: itself, or the line it is folded into.</summary>
    private readonly Dictionary<ChatEntryVM, object> _rowOf = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ToolEntryVM> _watched = new(ReferenceEqualityComparer.Instance);

    /// <param name="source">The rows to fold (the transcript window's).</param>
    /// <param name="deferred">Fold only when <see cref="Flush"/> is called (the window says so once per page, jump or trim, rather
    /// than once per row it moves); a call finishing or capturing pictures still folds at once.</param>
    public ToolRunFolder(ObservableCollection<ChatEntryVM> source, bool deferred = false)
    {
        _source = source;
        _deferred = deferred;
        _source.CollectionChanged += OnSourceChanged;
        foreach (var row in _source) Watch(row);
        Refold();
    }

    /// <summary>What the transcript shows: rows as they are, and a <see cref="ToolRunRow"/> for each run of finished calls.</summary>
    public ObservableCollection<object> Rows { get; } = [];

    /// <summary>The row of <see cref="Rows"/> that shows <paramref name="entry"/>: itself, the line it is folded into (or, still
    /// running, the line of the run it sits in); null when it isn't shown.</summary>
    public object? RowFor(ChatEntryVM entry) => _rowOf.GetValueOrDefault(entry);

    /// <summary>The line <paramref name="entry"/> is folded into, if it is.</summary>
    public ToolRunRow? LineOf(ChatEntryVM entry) => RowFor(entry) as ToolRunRow;

    // MARK: The rules

    /// <summary>How a row takes part: a call with pictures or a clip stands alone; one still running hides; a skill stands alone; any
    /// other finished call folds; everything else breaks a run.</summary>
    public static TranscriptFolding.Fold FoldOf(ChatEntryVM row) => row switch
    {
        ToolEntryVM { Images.Count: > 0 } => TranscriptFolding.Fold.Tool,
        // (And one with a clip: record_video's card plays it. Vision for macOS 0.26.)
        ToolEntryVM { Clips.Count: > 0 } => TranscriptFolding.Fold.Tool,
        ToolEntryVM { IsRunning: true } => TranscriptFolding.Fold.InFlight,
        ToolEntryVM { IsSkill: true } => TranscriptFolding.Fold.Tool,
        ToolEntryVM => TranscriptFolding.Fold.Folds,
        _ => TranscriptFolding.Fold.Row,
    };

    /// <summary>For the transcript window: rows that fold into one line with their neighbours.</summary>
    public static bool InRun(ChatEntryVM row) => TranscriptFolding.InRun(FoldOf(row));

    /// <summary>For the transcript window: rows it never starts at — a to-do list (it moves to the end when it changes) and a
    /// message still waiting for the agent.</summary>
    public static bool FixedStart(ChatEntryVM row) => row is TodosEntryVM or MessageEntryVM { Steering: "sent" };

    /// <summary>What the transcript shows for <paramref name="entries"/>: rows and runs (the folding rules, for tests).</summary>
    public static IReadOnlyList<TranscriptFolding.Item<ChatEntryVM>> Layout(IEnumerable<ChatEntryVM> entries) =>
        TranscriptFolding.Items(entries, FoldOf, e => e.Id);

    /// <summary>"Ran 2 commands, edited 3 files, 1 failed".</summary>
    public static string SummaryOf(IEnumerable<ToolEntryVM> calls) =>
        ToolRunSummary.Sentence(calls.Select(c => (c.Name, c.Preview, c.IsOk != false)).ToList());

    // MARK: Folding

    /// <summary>Fold what changed since the last time (the window's change is complete).</summary>
    public void Flush()
    {
        if (_dirty) Refold();
    }

    private void OnSourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace
                or NotifyCollectionChangedAction.Move:
                foreach (var row in e.OldItems?.OfType<ChatEntryVM>() ?? []) Unwatch(row);
                foreach (var row in e.NewItems?.OfType<ChatEntryVM>() ?? []) Watch(row);
                break;
            default:
                foreach (var tool in _watched.ToList()) Unwatch(tool);
                foreach (var row in _source) Watch(row);
                break;
        }
        _dirty = true;
        if (!_deferred) Refold();
    }

    private void Watch(ChatEntryVM row)
    {
        if (row is not ToolEntryVM tool || !_watched.Add(tool)) return;
        tool.PropertyChanged += OnToolChanged;
        tool.Images.CollectionChanged += OnToolImages;
        tool.Clips.CollectionChanged += OnToolImages;
    }

    private void Unwatch(ChatEntryVM row)
    {
        if (row is not ToolEntryVM tool || !_watched.Remove(tool)) return;
        tool.PropertyChanged -= OnToolChanged;
        tool.Images.CollectionChanged -= OnToolImages;
        tool.Clips.CollectionChanged -= OnToolImages;
    }

    /// <summary>A call finished (it joins its run's line, worked or not): fold now.</summary>
    private void OnToolChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(ToolEntryVM.IsOk)) return;
        _dirty = true;
        Refold();
    }

    /// <summary>A call captured pictures or made a clip (it stands alone with them), or let them go.</summary>
    private void OnToolImages(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _dirty = true;
        Refold();
    }

    private void OnLineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ToolRunRow.IsExpanded) || sender is not ToolRunRow line) return;
        if (line.IsExpanded) _open.Add(line.First);
        else _open.Remove(line.First);
    }

    private void Refold()
    {
        if (_disposed) return;
        _dirty = false;
        var layout = Layout(_source);
        var next = new List<object>(layout.Count);
        var used = new HashSet<ToolEntryVM>(ReferenceEqualityComparer.Instance);
        _rowOf.Clear();
        for (var i = 0; i < layout.Count; i++)
        {
            var item = layout[i];
            // Tool rows of one run of work sit closer together than the turns of the conversation.
            var gap = i + 1 < layout.Count && layout[i + 1].Gap == TranscriptFolding.ToolGap ? TranscriptFolding.ToolGap : ToolEntryVM.TurnGap;
            if (item.Group is { } group)
            {
                var calls = group.Cast<ToolEntryVM>().ToList();
                var first = calls[0];
                if (!_lines.TryGetValue(first, out var line))
                {
                    line = new ToolRunRow(first) { IsExpanded = _open.Contains(first) };
                    line.PropertyChanged += OnLineChanged;
                    _lines[first] = line;
                }
                used.Add(first);
                line.SetCalls(calls);
                line.GapBelow = gap;
                foreach (var call in calls) _rowOf[call] = line;
                next.Add(line);
            }
            else if (item.Row is { } row)
            {
                if (row is ToolEntryVM tool) tool.GapBelow = gap;
                _rowOf[row] = row;
                next.Add(row);
            }
        }
        // A call still running sits in the line of the run it is in (Find, a jump to it).
        ToolRunRow? current = null;
        foreach (var row in _source)
        {
            switch (FoldOf(row))
            {
                case TranscriptFolding.Fold.Folds:
                    current = _rowOf.GetValueOrDefault(row) as ToolRunRow;
                    break;
                case TranscriptFolding.Fold.InFlight:
                    if (current is not null) _rowOf[row] = current;
                    break;
                default:
                    current = null;
                    break;
            }
        }
        foreach (var gone in _lines.Keys.Where(first => !used.Contains(first)).ToList())
        {
            _lines[gone].PropertyChanged -= OnLineChanged;
            _lines.Remove(gone);
        }
        Apply(Rows, next);
    }

    /// <summary>Make <paramref name="target"/> equal <paramref name="next"/> by the smallest edit: the rows the two start and end
    /// with stay where they are, and only the middle is replaced.</summary>
    internal static void Apply<T>(ObservableCollection<T> target, IReadOnlyList<T> next) where T : class
    {
        var prefix = 0;
        while (prefix < target.Count && prefix < next.Count && ReferenceEquals(target[prefix], next[prefix])) prefix++;
        var suffix = 0;
        while (suffix < target.Count - prefix && suffix < next.Count - prefix
               && ReferenceEquals(target[target.Count - 1 - suffix], next[next.Count - 1 - suffix]))
            suffix++;
        for (var i = target.Count - suffix - 1; i >= prefix; i--) target.RemoveAt(i);
        for (var i = prefix; i < next.Count - suffix; i++) target.Insert(i, next[i]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source.CollectionChanged -= OnSourceChanged;
        foreach (var tool in _watched.ToList()) Unwatch(tool);
        foreach (var line in _lines.Values) line.PropertyChanged -= OnLineChanged;
        _lines.Clear();
    }
}

/// <summary>A row's margin from the space under it: <c>Margin="{Binding GapBelow, Converter={StaticResource BottomGap},
/// ConverterParameter=28}"</c> is 28 on the left (the message text's gutter) and the gap below.</summary>
public sealed class BottomGapConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var left = parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var l) ? l : 0;
        return new Thickness(left, 0, 0, value is double gap ? gap : ToolEntryVM.TurnGap);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
