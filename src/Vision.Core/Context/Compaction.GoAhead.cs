namespace Vision.Core;

public static partial class Compaction
{
    /// <summary>The same as <see cref="IsGoAhead(LlmMessage)"/> for a message's words as the user typed them ("continue": the plan the
    /// last turn worked on goes on).</summary>
    public static bool IsGoAhead(string text) => IsGoAhead(LlmMessage.User(text));
}
