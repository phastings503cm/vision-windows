using System.Windows;
using System.Windows.Controls;

namespace Vision.App.Views.Chat;

// MARK: - A chat whose timeline is still being read
//
// A long chat is read and replayed off the UI thread when it is opened (AgentHost.HydrateAsync) and arrives in one change. Until
// then it shows "Loading…" — not the starter a new chat shows, and not a blank pane.

public partial class ChatView
{
    private TextBlock? _loadingNote;

    private void UpdateLoading()
    {
        var loading = _session is { Loaded: false, Entries.Count: 0 };
        if (_loadingNote is null)
        {
            if (!loading || Transcript.Parent is not Grid grid) return;
            _loadingNote = new TextBlock
            {
                Text = "Loading…",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            if (TryFindResource("MetaText") is Style meta) _loadingNote.Style = meta;
            Grid.SetRow(_loadingNote, Grid.GetRow(Transcript));
            grid.Children.Add(_loadingNote);
        }
        _loadingNote.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
    }
}
