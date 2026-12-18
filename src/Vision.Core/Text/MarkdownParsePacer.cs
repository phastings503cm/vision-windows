namespace Vision.Core;

/// <summary>When a streaming reply's Markdown may be parsed again, and which parse is still wanted (Vision for macOS 0.22,
/// 3b9d950). The text is parsed off the UI thread at most every <see cref="Interval"/>; a parse still in flight when the reply
/// is shown afresh (another row in a recycled control, the control going) is dropped by its <see cref="Generation"/>.
/// UI-thread only.</summary>
public sealed class MarkdownParsePacer
{
    /// <summary>The shortest time between two parses of a streaming reply.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(300);

    /// <summary>The newest text seen (a parse already waiting picks it up when it runs).</summary>
    public string Latest { get; set; } = "";

    /// <summary>A parse is scheduled or running.</summary>
    public bool Pending { get; set; }

    /// <summary>When the blocks on screen were last parsed.</summary>
    public DateTimeOffset LastParsedAt { get; set; } = DateTimeOffset.MinValue;

    /// <summary>Bumped to drop parses still in flight.</summary>
    public int Generation { get; private set; }

    /// <summary>How long to wait before the next parse, from <paramref name="now"/>.</summary>
    public TimeSpan Delay(DateTimeOffset now)
    {
        if (LastParsedAt == DateTimeOffset.MinValue) return TimeSpan.Zero;
        var since = now - LastParsedAt;
        return since >= Interval ? TimeSpan.Zero : Interval - since;
    }

    /// <summary>Drop any parse in flight.</summary>
    public void Cancel()
    {
        Generation++;
        Pending = false;
    }
}
