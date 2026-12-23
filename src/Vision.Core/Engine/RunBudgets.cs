namespace Vision.Core;

// MARK: - What one run may spend on its context window

/// <summary>How many more times a run may compact. Not a fixed count: a long run on a small window needs many compactions,
/// and each one that makes room is doing its job. What stops compaction is two in a row that didn't make room (the summary
/// is as big as what it replaced, or the server still overflows), or a ceiling far above what a working run needs. With
/// <see cref="EngineConfig.ContinueAfterLimit"/>, each segment between step-limit checkpoints gets a fresh budget.</summary>
internal sealed class CompactionBudget(int ceiling)
{
    /// <summary>Two compactions in a row that didn't make room end it.</summary>
    public const int FruitlessLimit = 2;

    /// <summary>The automatic ceiling for a run of <paramref name="steps"/> steps: a fifth of them, and never fewer than the
    /// four a run always had.</summary>
    public static int CeilingFor(int steps) => Math.Max(4, steps / 5);

    public int Ceiling { get; } = Math.Max(0, ceiling);
    public int Done { get; private set; }
    public int FruitlessInARow { get; private set; }
    /// <summary>A compaction happened and no model call has answered since.</summary>
    public bool Unanswered { get; private set; }

    public bool Allowed => Done < Ceiling && FruitlessInARow < FruitlessLimit;

    /// <summary>A compaction happened; <paramref name="madeRoom"/> says whether it made room (see
    /// <see cref="MadeRoom"/>).</summary>
    public void Record(bool madeRoom)
    {
        Done++;
        FruitlessInARow = madeRoom ? 0 : FruitlessInARow + 1;
        Unanswered = true;
    }

    /// <summary>A model call answered: whatever the last compaction left fit.</summary>
    public void Answered() => Unanswered = false;

    /// <summary>Whether a compaction made room: the transcript is back under the trigger, or it fits the window and the
    /// compaction freed a tenth of it. The second matters on a small window whose system prompt and tool list alone sit near
    /// the trigger: there no compaction gets under it, yet each one still buys steps. No window: always.</summary>
    public static bool MadeRoom(int? window, int before, int after)
    {
        if (window is not { } size || size <= 0) return true;
        if (after < (int)(size * Compaction.TriggerFraction)) return true;
        return after < size && before - after >= size / 10;
    }
}

/// <summary>The characters one tool result may keep (the start and the end, the middle cut): 40K, or about 12% of a small
/// window (at roughly four characters a token), so on a 32K route a single big result can't take a third of the window and
/// force a compaction every couple of steps. Never under 6K, which a useful result needs.
///
/// The results of one step (<c>calls</c> of them) stay together through a compaction, so together they must fit too: they share
/// 40% of the window, never under 2K each.</summary>
internal static class ToolResultBudget
{
    public const int Most = 40_000;
    public const int Least = 6_000;
    /// <summary>The least each of several results in one step keeps.</summary>
    public const int LeastShared = 2_000;

    public static (int Head, int Tail) For(int? contextWindow, int calls = 1)
    {
        var total = Most;
        if (contextWindow is > 0 and var window)
        {
            total = Math.Min(total, Math.Max(Least, (int)(window * 4 * 0.12)));
            if (calls > 1) total = Math.Min(total, Math.Max(LeastShared, (int)(window * 4 * 0.4) / calls));
        }
        var head = total * 13 / 20;
        return (head, total - head);
    }
}
