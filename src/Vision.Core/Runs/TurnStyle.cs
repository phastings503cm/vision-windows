namespace Vision.Core;

// MARK: - How much ceremony a turn gets (Vision for macOS 0.20, default restored in 0.23)
//
// A question or a small task is simply answered — text, tool calls, an answer — the way a chat assistant does. The Planning →
// Execution → Validation → Results card (and the plan panel opening by itself) is for planned work: the agent laid out a step
// list or proposed a plan, or it is a /goal or a task-list task. The phases still run under every turn: they time it and feed the
// Prompts timeline. Settings › General › Planning.

/// <summary>Whether a turn shows the plan card.</summary>
public enum TurnStyle
{
    /// <summary>Questions and small tasks are just answered; the card appears when the work is planned. The default.</summary>
    Automatic,
    /// <summary>Every turn gets the card.</summary>
    AlwaysPlan,
    /// <summary>No ordinary turn gets it (a /goal and a task-list task still do).</summary>
    Conversational,
}

public static class TurnStyles
{
    /// <summary>The setting's default.</summary>
    public const TurnStyle Default = TurnStyle.Automatic;

    public static IReadOnlyList<TurnStyle> All { get; } = [TurnStyle.Automatic, TurnStyle.AlwaysPlan, TurnStyle.Conversational];

    /// <summary>The stored value ("automatic", "alwaysPlan", "conversational" — the same as Vision for macOS).</summary>
    public static string Raw(this TurnStyle style) => style switch
    {
        TurnStyle.AlwaysPlan => "alwaysPlan",
        TurnStyle.Conversational => "conversational",
        _ => "automatic",
    };

    /// <summary>The style a stored value names; null for none or one this build doesn't know.</summary>
    public static TurnStyle? FromRaw(string? raw) => raw switch
    {
        "automatic" => TurnStyle.Automatic,
        "alwaysPlan" => TurnStyle.AlwaysPlan,
        "conversational" => TurnStyle.Conversational,
        _ => null,
    };

    public static string Label(this TurnStyle style) => style switch
    {
        TurnStyle.AlwaysPlan => "Always plan",
        TurnStyle.Conversational => "Just talk",
        _ => "Automatic",
    };

    public static string Detail(this TurnStyle style) => style switch
    {
        TurnStyle.AlwaysPlan => "Every turn shows Planning → Execution → Validation → Results.",
        TurnStyle.Conversational => "The agent talks, uses its tools and answers — no plan card. A /goal or a queue task still gets one.",
        _ => "Questions and small tasks are simply answered. The plan card appears when the agent lays out steps, or for a goal or a queue task.",
    };

    /// <summary>Whether a turn that just began shows the plan card from the start.</summary>
    public static bool PlannedFromTheStart(this TurnStyle style) => style == TurnStyle.AlwaysPlan;

    /// <summary>Whether work that turned out to be planned shows the card: always for a goal or a task-list task
    /// (<paramref name="longRunning"/>), and for a step list or a proposed plan unless the style is Just talk.</summary>
    public static bool ShowsPlannedWork(this TurnStyle style, bool longRunning) => longRunning || style != TurnStyle.Conversational;
}
