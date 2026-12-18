using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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

    // MARK: Self-test

    internal ToolRunFolder? SelfTestFolder => _folder;
}
