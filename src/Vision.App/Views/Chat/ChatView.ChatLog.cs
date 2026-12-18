using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

// MARK: - A chat whose timeline is still being read
//
// A long chat is read and replayed off the UI thread when it is opened (AgentHost.HydrateAsync) and arrives in one change. Until
// then it shows "Loading…" — not the starter a new chat shows, and not a blank pane. A chat brought on screen some other way than
// a click in the sidebar (Agent mode coming back to its thread, the chat after a deleted one, an automation's "Open its chat")
// is loaded too: what is shown is never left waiting on a read nobody started.

public partial class ChatView
{
    private TextBlock? _loadingNote;

    private void UpdateLoading()
    {
        var loading = _session is { Loaded: false, Entries.Count: 0 };
        if (_session is { Loaded: false } shown) LoadWhenShown(shown);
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

    /// <summary>The chat on screen isn't loaded: have it read (after whatever brought it here has finished — a click in the
    /// sidebar starts the read itself, and this then finds it under way).</summary>
    private void LoadWhenShown(SessionVM session) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!ReferenceEquals(_session, session) || session.Loaded || _model.Host.IsLoadingInBackground(session.Id)
                || _model.Host.Session(session.Id) is null) return;
            _model.Host.HydrateAsync(session);
        });
}
