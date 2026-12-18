namespace Vision.Core.Tests;

/// <summary>Ported from ChatMetaTests.swift: a row stored without a time has none — never a made-up one.</summary>
public sealed class TranscriptStampTests
{
    [Fact]
    public void UnknownTimesAreNone()
    {
        var date = DateTimeOffset.FromUnixTimeSeconds(1_797_374_460); // 2026-12-15 22:41:00 UTC
        Assert.Null(TranscriptStamp.Known(TranscriptStamp.Unknown));
        Assert.Null(TranscriptStamp.Known(null));
        Assert.Null(TranscriptStamp.Known(default(DateTimeOffset))); // what a missing date reads as
        Assert.Equal(date, TranscriptStamp.Known(date));
    }
}
