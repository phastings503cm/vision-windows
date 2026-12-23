using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Which reply is still streaming (Read Aloud is offered only on finished replies)

public sealed partial class MessageEntryVM
{
    /// <summary>True while this reply is the one receiving streamed text; the speaker beside a reply, and its right-click Read
    /// Aloud, wait until it is finished (Vision for macOS: role == assistant and not streaming).</summary>
    [ObservableProperty] private bool _isStreaming;
}

public sealed partial class SessionVM
{
    private string? _streamingId;

    /// <summary>Moves the streaming mark from the bubble that was live to the one that is now (<see cref="StreamingId"/>'s
    /// setter): opened by AppendDelta, closed by EndStreaming and DropStreaming.</summary>
    private void SetStreaming(string? id)
    {
        if (_streamingId == id) return;
        var was = _streamingId;
        _streamingId = id;
        if (was is not null && FindMessage(was) is { } closed) closed.IsStreaming = false;
        if (id is not null && FindMessage(id) is { } live) live.IsStreaming = true;
        // The working line under the transcript says "Writing…" while a reply streams (ChatView's ThinkingFooter).
        OnPropertyChanged(nameof(StreamingId));
    }

    /// <summary>The message with <paramref name="id"/>, looked for from the end (the live bubble is the last or near it).</summary>
    private MessageEntryVM? FindMessage(string id)
    {
        for (var i = Entries.Count - 1; i >= 0; i--)
            if (Entries[i] is MessageEntryVM message && message.Id == id) return message;
        return null;
    }
}
