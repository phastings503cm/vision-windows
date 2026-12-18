namespace Vision.Core;

/// <summary>Who wrote a note (<see cref="MemoryItem.Source"/>), where that decides what may change it.</summary>
public static class MemorySources
{
    public const string Agent = "agent";
    public const string User = "user";
    /// <summary>A compaction summary's key facts (<see cref="CompactionFacts"/>).</summary>
    public const string Compaction = CompactionFacts.Source;

    /// <summary>Written by a model — the agent's memory_save, or the key facts a compaction summary listed — rather than by the
    /// person, a file or an import. Such a note may fold into another model-written one (never into the person's own words), and
    /// the agent may take it back without asking.</summary>
    public static bool ModelWritten(string source) => source is Agent or Compaction;
}
