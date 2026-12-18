using System.Globalization;
using System.IO;

namespace Vision.Core.Tests.Soak;

// MARK: - The soak's switch and knobs
//
// The soak (tests/Vision.App.Tests/Soak) is opt-in: it runs only with VISION_SOAK=1, so CI and an ordinary `dotnet test`
// never start it. Everything else is read from the environment with the same names and defaults as Vision for macOS
// (Tests/VisionMacAppTests/Soak/SoakTests.swift). This file is shared: Vision.App.Tests compiles it in as a linked file.

/// <summary>VISION_SOAK and its knobs.</summary>
public static class SoakKnobs
{
    /// <summary>The variable that turns the soak on ("1").</summary>
    public const string Switch = "VISION_SOAK";

    /// <summary>Whether the soak was asked for.</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable(Switch) == "1";

    /// <summary>A number from the environment, read with the invariant culture (a comma never means a decimal point), or
    /// <paramref name="fallback"/> when it is missing or not a number.</summary>
    public static double Number(string key, double fallback) => Parse(Environment.GetEnvironmentVariable(key), fallback);

    /// <summary><see cref="Number"/>'s parsing, on its own (tests).</summary>
    public static double Parse(string? text, double fallback) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : fallback;

    /// <summary>VISION_SOAK_MINUTES: how long the concurrent soaks drive their chats (12).</summary>
    public static double Minutes => Number("VISION_SOAK_MINUTES", 12);

    /// <summary>VISION_SOAK_SESSIONS: how many chats run at once (20).</summary>
    public static int Sessions => Math.Max(1, (int)Number("VISION_SOAK_SESSIONS", 20));

    /// <summary>VISION_SOAK_TPS: tokens a second per stream (150).</summary>
    public static double TokensPerSecond => Number("VISION_SOAK_TPS", 150);

    /// <summary>VISION_SOAK_STALL: how long a stalled stream hangs, in seconds (90).</summary>
    public static double StallSeconds => Number("VISION_SOAK_STALL", 90);

    /// <summary>VISION_SOAK_TURNS: how many turns the long-history soak grows its chat to (300).</summary>
    public static int Turns => Math.Max(1, (int)Number("VISION_SOAK_TURNS", 300));

    /// <summary>VISION_SOAK_HOLD: seconds to keep the process alive at the end of each soak, for dotnet-counters, dotnet-dump
    /// or Process Explorer (0).</summary>
    public static double HoldSeconds => Math.Max(0, Number("VISION_SOAK_HOLD", 0));

    /// <summary>VISION_SOAK_OUT: the folder for soak-live.log and the CSV files (the temp folder).</summary>
    public static string OutputFolder =>
        Environment.GetEnvironmentVariable("VISION_SOAK_OUT") is { Length: > 0 } folder ? folder : Path.GetTempPath();
}

/// <summary>A soak test: skipped unless VISION_SOAK=1. (xunit 2 decides skips before a test runs, so it is decided here.)</summary>
public sealed class SoakFactAttribute : FactAttribute
{
    public SoakFactAttribute()
    {
        if (!SoakKnobs.Enabled) Skip = "Soak test: set VISION_SOAK=1 to run it.";
    }
}
