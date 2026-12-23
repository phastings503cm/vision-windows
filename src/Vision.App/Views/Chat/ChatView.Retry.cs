using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

// MARK: - Try Again and Edit and Resend under a failed turn (Vision for macOS 96efb28, 5d0e852, cc04358, 8224cea)
//
// When the chat isn't running and its last entry is an error, the error row shows two small buttons for the last prompt:
// Try Again sends it again — with the pictures it carried, read off the UI thread (what its lines name, as sending it from the box
// would, and the pictures its message kept) — and Edit and Resend puts it back in the box, the pictures and files it carried written as lines.

public partial class ChatView
{
    public const string TryAgainTooltip =
        "Send the same prompt again, with its pictures (a file you attached doesn't go again — Edit and Resend brings it back)";

    public const string EditAndResendTooltip = "Put the prompt back in the box to change it first";

    /// <summary>The error row that shows the buttons now.</summary>
    private MessageEntryVM? _retryEntry;

    private void OnEntriesChangedForRetry(object? sender, NotifyCollectionChangedEventArgs e) => UpdateRetry();

    private void OnSessionChangedForRetry(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionVM.Running)) UpdateRetry();
    }

    /// <summary>The buttons go under the chat's last entry when it is an error, nothing runs and there is a prompt to send again.</summary>
    private void UpdateRetry()
    {
        var entry = _session is { } session && _model.Host.RetryPromptOf(session) is not null ? session.Entries.LastOrDefault() as MessageEntryVM : null;
        if (ReferenceEquals(entry, _retryEntry)) return;
        if (_retryEntry is not null) _retryEntry.CanRetry = false;
        _retryEntry = entry;
        if (entry is not null) entry.CanRetry = true;
    }

    private async void TryAgain_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _model.Host.RetryPromptOf(session) is not { } retry) return;
        // What the composer sent, for when the failed turn kept no copy of its pictures (it failed before they were prepared).
        var remembered = _lastSent.TryGetValue(session.Id, out var last) && last.Text == retry.Text ? last.Attachments : null;
        if (_retryEntry is not null) _retryEntry.CanRetry = false;
        // The prompt goes again: the newest page, its end in view, following (ChatView.Follow.cs).
        JumpToLatest(sent: true);
        if (!await _model.Host.TryAgainAsync(session.Id, remembered)) UpdateRetry();
        ScrollIfPinned();
    }

    private void EditAndResend_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _model.Host.RetryPromptOf(session) is not { } retry) return;
        var carried = retry.Message?.Attachments ?? [];
        Composer.Text = _model.Host.RecallText(session.Id, retry.Text, carried);
        // Nothing it carried was kept (the turn failed before its attachments were prepared): what the composer sent comes back
        // as chips instead.
        if (!carried.Any(b => b.Preview is not null || b.Kept is not null) && _lastSent.TryGetValue(session.Id, out var last) && last.Text == retry.Text)
        {
            foreach (var attachment in last.Attachments) Add(attachment);
        }
        EndRecall();
        FocusComposer();
    }
}
