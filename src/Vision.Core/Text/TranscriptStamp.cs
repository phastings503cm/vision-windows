namespace Vision.Core;

/// <summary>The times a transcript shows: under each prompt and reply, and beside each chat in the sidebar. A row stored
/// without a time (an older log) has none, and shows nothing rather than a made-up one — the same rule as Vision for
/// macOS's TranscriptStamp.</summary>
public static class TranscriptStamp
{
    /// <summary>What a stored row without a time carries in its date field. Never written back to disk. (It is also what
    /// System.Text.Json and <c>default</c> give a missing <see cref="DateTimeOffset"/>, so older code paths agree.)</summary>
    public static readonly DateTimeOffset Unknown = DateTimeOffset.MinValue;

    /// <summary>The date when it is a real one; null for <see cref="Unknown"/> (or anything within a second of it) and for null.</summary>
    public static DateTimeOffset? Known(DateTimeOffset? date) =>
        date is { } value && value > Unknown.AddSeconds(1) ? value : null;
}
