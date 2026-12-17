namespace Vision.Core;

public static partial class TextUtil
{
    /// <summary>The start and the end of <paramref name="text"/> with the middle cut out and the gap said in place — never
    /// the end alone, which dropped the top of a file or the first search hits without saying so. Unchanged when it fits in
    /// <paramref name="head"/> + <paramref name="tail"/> characters. A surrogate pair is never split.</summary>
    public static string MiddleOut(string text, int head, int tail, string hint = "ask for a narrower range to see it")
    {
        if (head < 0 || tail < 0 || text.Length <= head + tail) return text;
        var start = Prefix(text, head);
        var end = Suffix(text, tail);
        return start + $"\n… [{text.Length - start.Length - end.Length} characters omitted here — {hint}] …\n" + end;
    }
}
