using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Vision.Core;

// MARK: - A run that goes in circles
//
// A chat turn has no step cap unless the user set one (Settings › General › Cap how long a turn can run), so something has to
// end a model that sends the same failing call for ever (an edit that never matches, a command that can't work), with or
// without the same look at the file in between — or that only looks at the same few things again and again. StallTracker
// catches the short loops early (the same call eight times within its window); this is the backstop for the long ones it can't
// see, which the step cap used to end: a cycle of a dozen different failing calls, or the same twenty files read over and over.
// What counts is a result seen before, exactly: the same call with the same answer. Anything new — another argument, another
// result — starts the count again. The same rules and numbers as Vision for macOS (CircleWatch.swift).

/// <summary>Tells a run that goes in circles from one that is getting somewhere.
///
/// Two counts, kept apart:
/// <list type="bullet">
/// <item>Failures that only repeat earlier ones. Calls that work in between, and give nothing new, don't reset them.</item>
/// <item>Successes of the tools that answer at once from this PC (<see cref="InstantTools"/>): their answer can't change by
/// waiting, so the same one again is a circle. Any other tool starts this count again, because a build or a server is waited for
/// with exactly that: a sleep, then the same glob that finds nothing yet. A success of any other tool is never counted.</item>
/// </list>
/// A goal hands the watch of a round that used up its steps to the next one (<see cref="RunResult.Circles"/>), so a circle is
/// noticed across rounds too.</summary>
public sealed class CircleWatch
{
    /// <summary>How many repeats, with nothing new in between, end the run.</summary>
    public const int Limit = 30;

    /// <summary>The same for a failure whose numbers are different each time: that can be a hopeless command saying how long it
    /// took, or a wait that is getting somewhere (45%, then 46%; a check still pending after another minute).</summary>
    public const int MovingLimit = 4 * Limit;

    /// <summary>The instant calls must also have come back this often each, on average: reading 35 different files once more
    /// (after a compaction, say) is 35 repeats and no circle.</summary>
    public const int PerResult = 3;

    /// <summary>Tools that answer at once and only from what is already here.</summary>
    public static readonly IReadOnlySet<string> InstantTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "read_file", "read_many_files", "grep", "glob", "list_directory", "todo_write", "use_skill",
    };

    /// <summary>What a run stopped by the watch tells the user (and a subagent's caller).</summary>
    public const string StopText =
        "Stopped: the same calls kept giving the same result, with nothing new in between. Say what to try instead, or \u201Ccontinue\u201D to let it try again.";

    private readonly HashSet<ulong> _seen = [];
    /// <summary>Failures as they were, numbers and all.</summary>
    private readonly HashSet<ulong> _seenExactly = [];
    private ulong? _lastFailure;
    /// <summary>How often each instant call has given the same result, since anything new happened or another tool ran.</summary>
    private readonly Dictionary<ulong, int> _instantResults = [];
    /// <summary>How many of those only repeated an earlier one.</summary>
    private int _instantRepeats;
    /// <summary>Failures that were the same but for their numbers.</summary>
    private int _movingRepeats;

    /// <summary>How often the last call has failed the same way back to back; 0 when it worked.</summary>
    public int SameFailureInARow { get; private set; }

    /// <summary>Failures that only repeated earlier ones to the letter, since anything new happened.</summary>
    public int Repeats { get; private set; }

    /// <summary>How often the last call, an instant one that worked, has given this same result with nothing changed in between;
    /// 0 for any other call.</summary>
    public int SameResultTimes { get; private set; }

    public bool IsStuck =>
        Repeats >= Limit || Repeats + _movingRepeats >= MovingLimit
        || (_instantRepeats >= Limit && _instantRepeats >= PerResult * _instantResults.Count);

    /// <summary>The user has said something: what failed before may be worth another try.</summary>
    public void StartOver()
    {
        _seen.Clear();
        _seenExactly.Clear();
        _lastFailure = null;
        _instantResults.Clear();
        _instantRepeats = 0;
        _movingRepeats = 0;
        SameFailureInARow = 0;
        Repeats = 0;
        SameResultTimes = 0;
    }

    /// <summary>A copy that counts on from here without touching this one (the run that carries on with the same work).</summary>
    public CircleWatch Copy()
    {
        var copy = new CircleWatch
        {
            _lastFailure = _lastFailure,
            _instantRepeats = _instantRepeats,
            _movingRepeats = _movingRepeats,
            SameFailureInARow = SameFailureInARow,
            Repeats = Repeats,
            SameResultTimes = SameResultTimes,
        };
        copy._seen.UnionWith(_seen);
        copy._seenExactly.UnionWith(_seenExactly);
        foreach (var (key, count) in _instantResults) copy._instantResults[key] = count;
        return copy;
    }

    /// <summary>Record one finished call: its tool, its arguments as the model wrote them, what it answered, and whether that
    /// was a failure.</summary>
    public void Note(string tool, string arguments, string output, bool failed)
    {
        // A failure's timings and counters ("failed in 3.21s") change each time without making it another failure. The arguments
        // are taken as they are (spacing aside): another line number is another call.
        var result = failed ? WithoutDigits(output) : output;
        var normalized = StallTracker.Normalize(arguments);
        var signature = Hash(tool, normalized, failed ? "1" : "0", result);
        var isNew = _seen.Add(signature);

        if (failed)
        {
            SameFailureInARow = signature == _lastFailure ? SameFailureInARow + 1 : 1;
            _lastFailure = signature;
        }
        else
        {
            SameFailureInARow = 0;
            _lastFailure = null;
        }
        if (isNew)
        {
            Repeats = 0;
            _movingRepeats = 0;
        }
        if (failed)
        {
            var isNewExactly = _seenExactly.Add(Hash(signature.ToString(System.Globalization.CultureInfo.InvariantCulture), output));
            if (!isNew)
            {
                if (isNewExactly) _movingRepeats++;
                else Repeats++;
            }
        }

        var instant = InstantTools.Contains(tool);
        if (isNew || !instant)
        {
            _instantResults.Clear();
            _instantRepeats = 0;
        }
        SameResultTimes = 0;
        if (instant && !failed)
        {
            SameResultTimes = _instantResults.GetValueOrDefault(signature) + 1;
            _instantResults[signature] = SameResultTimes;
            if (!isNew) _instantRepeats++;
        }
    }

    /// <summary><paramref name="text"/> without its ASCII digits.</summary>
    public static string WithoutDigits(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is < '0' or > '9') builder.Append(c);
        }
        return builder.Length == text.Length ? text : builder.ToString();
    }

    private static ulong Hash(params string[] parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            sha.AppendData(length);
            sha.AppendData(bytes);
        }
        Span<byte> digest = stackalloc byte[32];
        sha.GetHashAndReset(digest);
        return BinaryPrimitives.ReadUInt64LittleEndian(digest);
    }
}
