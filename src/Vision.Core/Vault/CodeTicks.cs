namespace Vision.Core;

/// <summary>When a live one-time code is drawn again: just after each whole second, so the code shown changes the moment its
/// period ends (a timer started whenever Show was pressed could lag the real change by up to a second).</summary>
public static class CodeTicks
{
    /// <summary>How far past the second the tick lands, so the clock has surely moved on when the code is worked out.</summary>
    public const int MarginMilliseconds = 5;

    /// <summary>How long from <paramref name="now"/> until just after the next whole second.</summary>
    public static TimeSpan UntilNextSecond(DateTimeOffset now) =>
        TimeSpan.FromMilliseconds(1000 - now.Millisecond + MarginMilliseconds);
}
