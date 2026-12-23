namespace Vision.App.Views.Chat;

// MARK: - A transcript pinned to an end that was never laid out is not blank (Vision for macOS 0.25)
//
// Following, the transcript is pinned to its end; when the virtualizing panel's guess at the rows it hasn't measured puts that end
// past every row it lays out (a chat opened just as its rows arrive), the driver finds the last row missing and the rows are built
// afresh here, as when the chat is first shown, then followed at their end again (TranscriptScrollDriver.End.cs).

public partial class ChatView
{
    private void InitTranscriptEnd()
    {
        // While rows are held in place for a page that came in above, the end isn't where the transcript is meant to be.
        _follow.HoldingRows = () => _rowHold.IsHolding;
        _follow.Rebuild = RebuildTranscript;
    }

    /// <summary>The rows built afresh (the panel's guesses at their heights go with them) and pinned once they are laid out: the
    /// driver looks for the end again after that pin.</summary>
    private void RebuildTranscript()
    {
        if (Transcript.ItemsSource is not { } source || !_follow.Following) return;
        Transcript.ItemsSource = null;
        Transcript.ItemsSource = source;
        PinWhileSettling();
    }
}
