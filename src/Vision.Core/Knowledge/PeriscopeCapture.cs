using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Periscope capture
//
// With the setting on, every chat turn answered by an open model is recorded for Periscope
// (github.com/gnubyte/periscope): the conversation the model saw, its answer, and — once the person reacts — whether they
// accepted it or corrected it, and in what words. Periscope reads these files (`periscope.trace/1` JSONL, one turn per
// line), runs the moments of acceptance through the model with its hooks on, and learns a weight change ("strand") from
// them. The point at which the person accepted the answer is the training signal: an answer they said was right is a
// target, one they corrected followed by the one they then accepted is a preference pair. Vision for macOS's
// PeriscopeCapture.swift, line for line; the files are the same on both.

/// <summary>How the person took an answer.</summary>
public enum PeriscopeVerdict { Accepted, Corrected, Rejected, Unrated }

/// <summary>What the verdict rests on: the person said so (explicit), their next message read as one (followup), they went
/// on to something else without complaint (moved_on, a weak accept), or a <c>/goal</c> ended complete.</summary>
public enum PeriscopeSignal { Explicit, Followup, MovedOn, GoalComplete }

/// <summary>One message of the conversation the model saw.</summary>
public sealed record PeriscopeMessage(string Role, string Content, string? Name = null, IReadOnlyList<PeriscopeMessage.Call>? ToolCalls = null)
{
    public sealed record Call(string Name, string Arguments);
}

/// <summary>One turn: what the model saw, what it answered, and how the person took it.</summary>
public sealed record PeriscopeEpisode
{
    public string Format { get; init; } = PeriscopeCapture.Format;
    public string Chat { get; init; } = "";
    public string Title { get; init; } = "";
    public string Model { get; init; } = "";
    public string Route { get; init; } = "";
    public int Turn { get; init; }
    public DateTimeOffset Time { get; init; }
    /// <summary>The conversation up to and including this turn's user message.</summary>
    public IReadOnlyList<PeriscopeMessage> Messages { get; init; } = [];
    /// <summary>The tool calls and results this turn made on the way to its answer (kept for analysis; not a target).</summary>
    public IReadOnlyList<PeriscopeMessage> Steps { get; init; } = [];
    /// <summary>The answer the person judged.</summary>
    public string Response { get; init; } = "";
    public PeriscopeVerdict Verdict { get; set; } = PeriscopeVerdict.Unrated;
    public PeriscopeSignal? Signal { get; set; }
    /// <summary>The person's words that accepted or corrected it.</summary>
    public string? Feedback { get; set; }
    /// <summary>When the person accepted (or corrected) it.</summary>
    public DateTimeOffset? AcceptedAt { get; set; }
    /// <summary>The earlier turn this one was asked to fix (that turn was corrected).</summary>
    public int? CorrectionOf { get; init; }
}

public static class PeriscopeCapture
{
    public const string Format = "periscope.trace/1";
    /// <summary>The folder name captures go in inside Vision's data folder (where Periscope looks).</summary>
    public const string FolderName = "periscope-captures";
    /// <summary>Where captures go unless the setting names another folder: inside Vision's data folder.</summary>
    public static string DefaultFolder => Path.Combine(AppPaths.Root, FolderName);
    /// <summary>The longest a message (a big tool result) is kept in a capture.</summary>
    public const int MaxMessageLength = 6_000;
    /// <summary>The most of the conversation one turn keeps as its context: the latest messages, up to this many characters
    /// (a long chat's every turn would otherwise carry the whole chat, and the file would grow with its square).</summary>
    public const int MaxContextLength = 48_000;
    public const int MaxContextMessages = 40;

    // MARK: Which models

    /// <summary>Families whose weights are published, so Periscope can open them and put a strand back into them.</summary>
    internal static readonly string[] OpenFamilies =
    [
        "qwen", "qwq", "gemma", "llama", "mistral", "mixtral", "ministral", "codestral", "devstral", "deepseek", "glm", "kimi",
        "minimax", "granite", "phi", "gpt-oss", "olmo", "nemotron", "hermes", "yi-", "falcon", "smollm", "internlm", "baichuan",
        "ernie", "seed-oss", "magistral",
    ];
    internal static readonly string[] ClosedFamilies = ["claude", "gemini", "grok", "gpt-4", "gpt-5", "o1", "o3", "o4", "command-r"];

    /// <summary>Whether a chat on this model counts as an open model: a private server (the Spark, a local or LAN server),
    /// or a model whose family publishes its weights — never a closed hosted one.</summary>
    public static bool IsOpenModel(string model, bool privateRoute)
    {
        var id = model.ToLowerInvariant();
        if (ClosedFamilies.Any(f => id.StartsWith(f, StringComparison.Ordinal) || id.Contains("/" + f, StringComparison.Ordinal))
            && !id.Contains("gpt-oss", StringComparison.Ordinal)) return false;
        return privateRoute || OpenFamilies.Any(f => id.Contains(f, StringComparison.Ordinal));
    }

    // MARK: Reading the person's reaction

    internal static readonly string[] AcceptWords =
    [
        "thanks", "thank you", "thx", "ty", "perfect", "great", "awesome", "nice", "excellent", "brilliant", "beautiful", "exactly",
        "looks good", "look good", "lgtm", "that works", "it works", "works now", "works great", "works!", "that's it", "thats it",
        "that's right", "that is right", "correct", "yes", "yep", "yeah", "good job", "great job", "well done", "nailed it",
        "love it", "ship it", "sweet", "cool", "ok great", "okay great", "much better", "this is great", "👍", "✅", "🙏", "🔥", "💯",
    ];
    internal static readonly string[] CorrectWords =
    [
        "no", "nope", "wrong", "incorrect", "that's not", "that is not", "thats not", "not what i", "not quite", "doesn't work",
        "does not work", "didn't work", "did not work", "still broken", "still fails", "still failing", "still not", "still doesn't",
        "still wrong", "broke", "broken", "you missed", "you forgot", "you didn't", "you did not", "why did you", "undo", "revert",
        "roll back", "rollback", "try again", "fix it", "fix this", "that's wrong", "thats wrong", "not right", "instead", "actually,",
        "hmm, no", "👎", "❌",
    ];

    /// <summary>How a message the person sends after an answer reads: accepted (with its words), corrected, or neither (they
    /// moved on). Only the start of the message counts — "thanks, now add tests" accepts, "add tests instead of mocks" further
    /// on doesn't correct.</summary>
    public static (PeriscopeVerdict Verdict, PeriscopeSignal Signal) Classify(string text)
    {
        var head = TextUtil.Prefix(text.Trim().ToLowerInvariant(), 60);
        if (StartsWith(head, CorrectWords)) return (PeriscopeVerdict.Corrected, PeriscopeSignal.Followup);
        if (StartsWith(head, AcceptWords)) return (PeriscopeVerdict.Accepted, PeriscopeSignal.Followup);
        return (PeriscopeVerdict.Accepted, PeriscopeSignal.MovedOn);
    }

    private static bool StartsWith(string head, IEnumerable<string> words) => words.Any(w =>
    {
        if (!head.StartsWith(w, StringComparison.Ordinal)) return false;
        // A whole word: "no" must not match "now", "yes" not "yesterday".
        if (head.Length == w.Length) return true;
        var next = Rune.GetRuneAt(head, w.Length);
        return !(Rune.IsLetter(next) || Rune.IsNumber(next)) || w.EnumerateRunes().Any(r => !(Rune.IsLetter(r) || Rune.IsNumber(r)));
    });

    // MARK: From a transcript

    /// <summary>The conversation as Periscope messages: user and assistant text, tool calls written out, tool results cut to
    /// <see cref="MaxMessageLength"/>. Automatic messages the harness adds (step-limit, empty-reply nudges) are left out;
    /// what the person sent while the agent worked ("steering") is theirs, so it stays.</summary>
    public static List<PeriscopeMessage> Messages(IEnumerable<LlmMessage> transcript)
    {
        var output = new List<PeriscopeMessage>();
        foreach (var m in transcript)
        {
            if (m.Role == MessageRole.User && m.ImageSource is { } source && source is not ("user" or "steering")) continue;
            var text = Clip(m.Content ?? "");
            switch (m.Role)
            {
                case MessageRole.User:
                    output.Add(new PeriscopeMessage("user", text));
                    break;
                case MessageRole.Assistant:
                {
                    var calls = (m.ToolCalls ?? []).Select(c => new PeriscopeMessage.Call(c.Name, Clip(c.Arguments, 1_500))).ToList();
                    if (text.Length == 0 && calls.Count == 0) break;
                    output.Add(new PeriscopeMessage("assistant", text, ToolCalls: calls.Count == 0 ? null : calls));
                    break;
                }
                case MessageRole.Tool:
                    output.Add(new PeriscopeMessage("tool", text, m.Name));
                    break;
            }
        }
        return output;
    }

    internal static string Clip(string s, int limit = MaxMessageLength)
    {
        if (s.Length <= limit) return s;
        var cut = (s.Length - limit).ToString("N0", CultureInfo.InvariantCulture);
        return TextUtil.Prefix(s, limit / 2) + $"\n…[{cut} characters cut]…\n" + TextUtil.Suffix(s, limit / 2);
    }

    /// <summary>Split a finished turn's transcript into what the model saw (up to the last user message) and the steps it took
    /// after it.</summary>
    public static (List<PeriscopeMessage> Context, List<PeriscopeMessage> Steps) Split(IEnumerable<LlmMessage> transcript)
    {
        var all = Messages(transcript);
        var lastUser = all.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0) return (all, []);
        var after = all.Skip(lastUser + 1).ToList();
        // The final answer itself is the response, not a step.
        var steps = after.Count > 0 && after[^1] is { Role: "assistant", ToolCalls: null } ? after.Take(after.Count - 1).ToList() : after;
        // The latest stretch of the conversation, within the budget (the turn's own question always kept).
        var context = new List<PeriscopeMessage>();
        var size = 0;
        for (var i = lastUser; i >= 0; i--)
        {
            var m = all[i];
            var cost = m.Content.Length + (m.ToolCalls ?? []).Sum(c => c.Arguments.Length);
            if (context.Count > 0 && (size + cost > MaxContextLength || context.Count >= MaxContextMessages)) break;
            context.Insert(0, m);
            size += cost;
        }
        return (context, steps);
    }

    // MARK: Files

    internal static string Raw(PeriscopeVerdict verdict) => verdict switch
    {
        PeriscopeVerdict.Accepted => "accepted",
        PeriscopeVerdict.Corrected => "corrected",
        PeriscopeVerdict.Rejected => "rejected",
        _ => "unrated",
    };

    internal static string Raw(PeriscopeSignal signal) => signal switch
    {
        PeriscopeSignal.Explicit => "explicit",
        PeriscopeSignal.Followup => "followup",
        PeriscopeSignal.MovedOn => "moved_on",
        _ => "goal_complete",
    };

    private static PeriscopeVerdict? VerdictFrom(string? raw) => raw switch
    {
        "accepted" => PeriscopeVerdict.Accepted,
        "corrected" => PeriscopeVerdict.Corrected,
        "rejected" => PeriscopeVerdict.Rejected,
        "unrated" => PeriscopeVerdict.Unrated,
        _ => null,
    };

    private static PeriscopeSignal? SignalFrom(string? raw) => raw switch
    {
        "explicit" => PeriscopeSignal.Explicit,
        "followup" => PeriscopeSignal.Followup,
        "moved_on" => PeriscopeSignal.MovedOn,
        "goal_complete" => PeriscopeSignal.GoalComplete,
        _ => null,
    };

    private static JsonObject Json(PeriscopeMessage m)
    {
        var obj = new JsonObject { ["role"] = m.Role, ["content"] = m.Content };
        if (m.Name is not null) obj["name"] = m.Name;
        if (m.ToolCalls is { } calls)
            obj["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments }).ToArray());
        return obj;
    }

    private static JsonObject Json(PeriscopeEpisode e)
    {
        var obj = new JsonObject
        {
            ["format"] = e.Format,
            ["chat"] = e.Chat,
            ["title"] = e.Title,
            ["model"] = e.Model,
            ["route"] = e.Route,
            ["turn"] = e.Turn,
            ["time"] = KnowledgeJson.Iso(e.Time),
            ["messages"] = new JsonArray(e.Messages.Select(m => (JsonNode)Json(m)).ToArray()),
            ["steps"] = new JsonArray(e.Steps.Select(m => (JsonNode)Json(m)).ToArray()),
            ["response"] = e.Response,
            ["verdict"] = Raw(e.Verdict),
        };
        // Like Swift's synthesized Codable: a value that isn't there is left out, not written as null.
        if (e.Signal is { } signal) obj["signal"] = Raw(signal);
        if (e.Feedback is { } feedback) obj["feedback"] = feedback;
        if (e.AcceptedAt is { } at) obj["accepted_at"] = KnowledgeJson.Iso(at);
        if (e.CorrectionOf is { } of) obj["correction_of"] = of;
        return obj;
    }

    public static string Encode(IReadOnlyList<PeriscopeEpisode> episodes) =>
        episodes.Count == 0 ? "" : string.Join("\n", episodes.Select(e => KnowledgeJson.Write(Json(e)))) + "\n";

    private static PeriscopeMessage? Message(JsonNode? node)
    {
        if (node is not JsonObject obj || KnowledgeJson.StrOrNull(obj, "role") is not { } role || KnowledgeJson.StrOrNull(obj, "content") is not { } content)
            return null;
        List<PeriscopeMessage.Call>? calls = null;
        if (obj["tool_calls"] is JsonArray array)
        {
            calls = [];
            foreach (var item in array)
            {
                if (item is not JsonObject call || KnowledgeJson.StrOrNull(call, "name") is not { } name
                    || KnowledgeJson.StrOrNull(call, "arguments") is not { } arguments) return null;
                calls.Add(new PeriscopeMessage.Call(name, arguments));
            }
        }
        return new PeriscopeMessage(role, content, KnowledgeJson.StrOrNull(obj, "name"), calls);
    }

    private static List<PeriscopeMessage>? MessageList(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        var list = new List<PeriscopeMessage>();
        foreach (var item in array)
        {
            if (Message(item) is not { } m) return null;
            list.Add(m);
        }
        return list;
    }

    private static PeriscopeEpisode? Episode(string line)
    {
        if (KnowledgeJson.Object(line) is not { } obj) return null;
        // Every field the format requires, as Swift's decoder requires it: a line missing one is skipped, not half-read.
        if (KnowledgeJson.StrOrNull(obj, "format") is not { } format || KnowledgeJson.StrOrNull(obj, "chat") is not { } chat
            || KnowledgeJson.StrOrNull(obj, "title") is not { } title || KnowledgeJson.StrOrNull(obj, "model") is not { } model
            || KnowledgeJson.StrOrNull(obj, "route") is not { } route || KnowledgeJson.Int(obj, "turn") is not { } turn
            || KnowledgeJson.ParseIso(KnowledgeJson.StrOrNull(obj, "time")) is not { } time
            || MessageList(obj["messages"]) is not { } messages || MessageList(obj["steps"]) is not { } steps
            || KnowledgeJson.StrOrNull(obj, "response") is not { } response
            || VerdictFrom(KnowledgeJson.StrOrNull(obj, "verdict")) is not { } verdict) return null;
        return new PeriscopeEpisode
        {
            Format = format, Chat = chat, Title = title, Model = model, Route = route, Turn = turn, Time = time,
            Messages = messages, Steps = steps, Response = response, Verdict = verdict,
            Signal = SignalFrom(KnowledgeJson.StrOrNull(obj, "signal")),
            Feedback = KnowledgeJson.StrOrNull(obj, "feedback"),
            AcceptedAt = KnowledgeJson.ParseIso(KnowledgeJson.StrOrNull(obj, "accepted_at")),
            CorrectionOf = KnowledgeJson.Int(obj, "correction_of"),
        };
    }

    public static List<PeriscopeEpisode> Decode(string text) =>
        text.Split('\n').Where(l => l.Trim().Length > 0).Select(Episode).OfType<PeriscopeEpisode>().ToList();
}

/// <summary>One chat's capture: its turns in order, judged as the person reacts, written to <c>&lt;folder&gt;\&lt;chat id&gt;.jsonl</c>
/// after every change (the whole file, so a verdict reached later lands on its line). Thread-safe; the app runs its changes in
/// order off the UI thread (<see cref="Enqueue"/>), since each rewrites the file. The file already there is read on first use,
/// so making one costs nothing on the thread that asks for it.</summary>
public sealed class PeriscopeChatCapture
{
    private readonly Lock _lock = new();
    private List<PeriscopeEpisode>? _loaded;
    private readonly Lock _queueLock = new();
    private Task _tail = Task.CompletedTask;

    public string ChatId { get; }
    public string File { get; }

    public PeriscopeChatCapture(string chatId, string folder)
    {
        ChatId = chatId;
        File = Path.Combine(folder, chatId + ".jsonl");
    }

    /// <summary>The turns, read from the file the first time they are needed (a later run picks the file back up and keeps
    /// numbering turns). Called under the lock.</summary>
    private List<PeriscopeEpisode> Turns
    {
        get
        {
            if (_loaded is not null) return _loaded;
            try
            {
                _loaded = System.IO.File.Exists(File) ? PeriscopeCapture.Decode(System.IO.File.ReadAllText(File)) : [];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _loaded = [];
            }
            return _loaded;
        }
    }

    /// <summary>The folder the capture is written to.</summary>
    public string Folder => Path.GetDirectoryName(File)!;

    public IReadOnlyList<PeriscopeEpisode> Episodes
    {
        get
        {
            lock (_lock) return Turns.Select(e => e with { }).ToList();
        }
    }

    /// <summary>Run <paramref name="work"/> after every change queued before it, off the calling thread.</summary>
    public Task Enqueue(Action work)
    {
        lock (_queueLock)
        {
            _tail = _tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return _tail;
        }
    }

    /// <summary>Done when every change queued so far is written.</summary>
    public Task Flush()
    {
        lock (_queueLock) return _tail.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>A turn ended: record it, unjudged. A turn asked to fix the one before (the person corrected it) says so.</summary>
    public PeriscopeEpisode? Record(string title, string model, string route, IEnumerable<LlmMessage> transcript, string response,
                                   DateTimeOffset? now = null)
    {
        var answer = response.Trim();
        if (answer.Length == 0) return null;
        var (context, steps) = PeriscopeCapture.Split(transcript);
        lock (_lock)
        {
            var previous = Turns.Count > 0 ? Turns[^1] : null;
            var episode = new PeriscopeEpisode
            {
                Chat = ChatId, Title = title, Model = model, Route = route, Turn = (previous?.Turn ?? 0) + 1,
                Time = now ?? DateTimeOffset.UtcNow, Messages = context, Steps = steps, Response = answer,
                Verdict = PeriscopeVerdict.Unrated,
                CorrectionOf = previous?.Verdict == PeriscopeVerdict.Corrected ? previous.Turn : null,
            };
            Turns.Add(episode);
            Write();
            return episode with { };
        }
    }

    /// <summary>The person wrote again: their message judges the last unjudged turn.</summary>
    public void Heard(string text, DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            if (Turns.Count == 0 || Turns[^1].Verdict != PeriscopeVerdict.Unrated) return;
            var (verdict, signal) = PeriscopeCapture.Classify(text);
            var last = Turns[^1];
            last.Verdict = verdict;
            last.Signal = signal;
            last.Feedback = TextUtil.Prefix(text, 1_000);
            last.AcceptedAt = now ?? DateTimeOffset.UtcNow;
            Write();
        }
    }

    /// <summary>The person said so themselves (the reply's menu, <c>/periscope accept|reject</c>): judges the last turn, or the
    /// one whose answer is <paramref name="response"/>, even one already judged.</summary>
    public bool Mark(PeriscopeVerdict verdict, string? note = null, string? response = null, DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            int target;
            if (response is not null)
            {
                var wanted = response.Trim();
                target = Turns.FindLastIndex(e => e.Response == wanted);
            }
            else target = Turns.Count - 1;
            if (target < 0) return false;
            var episode = Turns[target];
            episode.Verdict = verdict;
            episode.Signal = PeriscopeSignal.Explicit;
            if (!string.IsNullOrEmpty(note)) episode.Feedback = note;
            episode.AcceptedAt = now ?? DateTimeOffset.UtcNow;
            Write();
            return true;
        }
    }

    /// <summary>A <c>/goal</c> ended complete: its last turn is accepted, unless the person already said otherwise.</summary>
    public void GoalCompleted(DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            if (Turns.Count == 0 || Turns[^1].Verdict != PeriscopeVerdict.Unrated) return;
            var last = Turns[^1];
            last.Verdict = PeriscopeVerdict.Accepted;
            last.Signal = PeriscopeSignal.GoalComplete;
            last.AcceptedAt = now ?? DateTimeOffset.UtcNow;
            Write();
        }
    }

    private void Write()
    {
        try
        {
            KnowledgeJson.AtomicWrite(File, PeriscopeCapture.Encode(Turns));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A folder that can't be written (a removed drive, no permission): the capture carries on in memory.
        }
    }
}
