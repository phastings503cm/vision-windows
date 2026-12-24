using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - The checkpoint store
//
// Under the data folder, the same layout as Vision for macOS:
//   checkpoints\objects\<2 hex>\<sha-256 hex>     each version of a file once, however many turns keep it
//   checkpoints\turns\<chat id>\<turn id>.json    one record per turn that changed something, or changed it back
// Pruning drops records older than 30 days (and empty ones older than an hour), then the oldest while the contents they
// keep take more than 1 GB (never the newest), then every content no record — and no turn still recording — names.
// Contents written in the last hour are never removed: they may belong to a turn whose record isn't saved yet.

/// <summary>Where checkpoints live, and the pruning of them. Thread-safe.</summary>
public sealed partial class CheckpointStore
{
    public const string FolderName = "checkpoints";
    /// <summary>A file larger than this isn't kept: a turn that changes it can't rewind it.</summary>
    public const long MaxFileBytes = 16L * 1024 * 1024;
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(30);
    public const long DefaultMaxBytes = 1024L * 1024 * 1024;
    /// <summary>Contents and empty records younger than this are left alone by pruning.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Iso8601SecondsConverter() },
    };

    private readonly Lock _lock = new();
    /// <summary>Turns still recording: their contents are in use even before their record is saved.</summary>
    private readonly HashSet<TurnRecorder> _live = [];
    /// <summary>Full path → the turns that wrote there, and when, in that order.</summary>
    private readonly Dictionary<string, List<Written>> _writers = new(TurnRecorder.PathComparer);
    /// <summary>The commands at work now whose repository git is asked about, each with its turn, and whether another turn's has been at
    /// work there too meanwhile.</summary>
    private readonly Dictionary<ShellSnapshot, (string Turn, bool Shared)> _commands = [];
    /// <summary>Chats deleted while Vision runs: what still works for them (a program that takes a while to end) leaves nothing behind.</summary>
    private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);

    public string Root { get; }
    private string Objects => Path.Combine(Root, "objects");
    private string Turns => Path.Combine(Root, "turns");

    public CheckpointStore(string root) => Root = root;

    // MARK: Contents

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private string ObjectPath(string hash) => Path.Combine(Objects, hash[..2], hash);

    /// <summary>Keep <paramref name="bytes"/> (once, however often it is put) and return its SHA-256.</summary>
    public string Put(byte[] bytes)
    {
        var hash = Hash(bytes);
        var path = ObjectPath(hash);
        lock (_lock)
        {
            if (File.Exists(path)) return hash;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        return hash;
    }

    /// <summary>The bytes stored under <paramref name="hash"/>, or null when they were pruned (or never kept).</summary>
    public byte[]? Get(string hash)
    {
        if (hash.Length < 3) return null;
        try
        {
            return File.ReadAllBytes(ObjectPath(hash));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Has(string hash) => hash.Length > 2 && File.Exists(ObjectPath(hash));

    internal void Track(TurnRecorder recorder)
    {
        lock (_lock)
        {
            if (_live.Add(recorder)) _deleted.Remove(recorder.ChatId); // (a chat with a turn is there, or there again)
        }
    }

    /// <summary>A turn writes to a file (or has, by <paramref name="AtUtc"/>), which <paramref name="Held"/> something before that; null =
    /// nobody can say what.</summary>
    /// <param name="Sure">Its file tools did, or its command named the file; else it only changed while a command of the turn ran.</param>
    internal sealed record Written(string Turn, DateTime AtUtc, HeldFile? Held, bool Sure);

    /// <summary>A turn writes to a file: another chat's command at work in the same folder didn't.</summary>
    internal void NoteWriter(TurnRecorder recorder, string full, HeldFile? held, bool sure = true)
    {
        lock (_lock)
        {
            if (!_writers.TryGetValue(full, out var known)) _writers[full] = known = [];
            known.Add(new Written(recorder.Key, DateTime.UtcNow, held, sure));
        }
    }

    /// <summary>The first another turn is known to have written to a file since then, if any has — or, with <paramref name="sure"/> false,
    /// may have.</summary>
    internal Written? FirstWritten(string full, DateTime sinceUtc, TurnRecorder except, bool sure = true)
    {
        lock (_lock) return _writers.GetValueOrDefault(full)?.Find(w => w.AtUtc >= sinceUtc && w.Turn != except.Key && (w.Sure || !sure));
    }

    /// <summary>When another turn last wrote to a file for certain.</summary>
    internal DateTime? LastWritten(string full, TurnRecorder except)
    {
        lock (_lock) return _writers.GetValueOrDefault(full)?.FindLast(w => w.Turn != except.Key && w.Sure)?.AtUtc;
    }

    /// <summary>A command is about to run.</summary>
    internal void CommandBegins(TurnRecorder recorder, ShellSnapshot command)
    {
        lock (_lock)
        {
            var beside = _commands.Where(c => c.Value.Turn != recorder.Key && TurnRecorder.PathComparer.Equals(c.Key.RepoRoot, command.RepoRoot)).ToList();
            foreach (var (other, known) in beside) _commands[other] = known with { Shared = true };
            _commands[command] = (recorder.Key, beside.Count > 0);
        }
    }

    /// <summary>It is done, or won't run. Whether another turn's command was at work in its repository meanwhile.</summary>
    internal bool CommandEnds(ShellSnapshot command)
    {
        lock (_lock) return _commands.Remove(command, out var known) && known.Shared;
    }

    // MARK: Records

    /// <summary>A file name for an id (ids are GUIDs; anything else is reduced to letters, digits, '-', '_' and '.').</summary>
    private static string Safe(string id)
    {
        var safe = new string(id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        return safe.Length == 0 || safe.StartsWith('.') ? "_" + safe : safe;
    }

    private string RecordPath(string chatId, string turnId) => Path.Combine(Turns, Safe(chatId), Safe(turnId) + ".json");

    public void Save(TurnCheckpoint turn)
    {
        var path = RecordPath(turn.ChatId, turn.Id);
        var json = JsonSerializer.Serialize(turn, Json);
        lock (_lock)
        {
            if (_deleted.Contains(turn.ChatId)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>A turn is over. Its <paramref name="record"/> is made and saved in one step: a file that joins the turn meanwhile is in it,
    /// or finds it on disk (<see cref="AddLate"/>). False when there was nothing to save.</summary>
    internal bool End(TurnRecorder recorder, Func<TurnCheckpoint> record)
    {
        lock (_lock)
        {
            _live.Remove(recorder);
            if (record() is not { Files.Count: > 0 } turn) return false;
            Save(turn);
            return true;
        }
    }

    /// <summary>A file joins a turn that is over. The record as it is on disk stands, whatever became of it since (rewound, joined by
    /// others); <paramref name="turn"/> is saved when there is none, as the first file of a turn that had changed nothing.</summary>
    internal void AddLate(TurnCheckpoint turn, CheckpointFile file, DateTimeOffset at)
    {
        lock (_lock)
        {
            var record = Load(turn.ChatId, turn.Id) ?? turn;
            record.Files.RemoveAll(f => f.Unchanged && TurnRecorder.PathComparer.Equals(f.Path, file.Path)); // (it changed after all)
            if (record.Files.All(f => !TurnRecorder.PathComparer.Equals(f.Path, file.Path))) record.Files.Add(file.Clone());
            record.Files = [.. record.Files.OrderBy(f => f.Path, TurnRecorder.PathComparer)];
            record.UpdatedAt = at;
            Save(record);
        }
    }

    /// <summary>A turn was rewound: noted in its record as it is on disk (files may have joined it while the person decided).</summary>
    internal void MarkRewound(TurnCheckpoint turn, DateTimeOffset at)
    {
        lock (_lock)
        {
            var record = Load(turn.ChatId, turn.Id) ?? turn;
            record.RewoundAt = turn.RewoundAt = at;
            record.UpdatedAt = turn.UpdatedAt = at;
            Save(record);
        }
    }

    public TurnCheckpoint? Load(string chatId, string turnId) => Read(RecordPath(chatId, turnId));

    private static TurnCheckpoint? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<TurnCheckpoint>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>A chat's turns that changed files, newest first.</summary>
    public IReadOnlyList<TurnCheckpoint> List(string chatId) => Touched(chatId).Where(t => t.Changed.Count > 0).ToList();

    /// <summary>Those, and the turns that left every file they touched as they found it (a script written, run and deleted).</summary>
    internal IReadOnlyList<TurnCheckpoint> Touched(string chatId)
    {
        var folder = Path.Combine(Turns, Safe(chatId));
        if (!Directory.Exists(folder)) return [];
        var output = new List<TurnCheckpoint>();
        foreach (var file in SafeFiles(folder, "*.json"))
            if (Read(file) is { Files.Count: > 0 } turn) output.Add(turn);
        return output.OrderByDescending(t => t.StartedAt).ToList();
    }

    /// <summary>A deleted chat's records go with it (their contents go at the next prune).</summary>
    public void DeleteChat(string chatId)
    {
        var folder = Path.Combine(Turns, Safe(chatId));
        lock (_lock)
        {
            _deleted.Add(chatId);
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next prune takes it by age.
            }
        }
    }

    // MARK: Pruning

    /// <summary>What a prune removed, and what the contents still kept take.</summary>
    public sealed record PruneResult(int Records, int Objects, long BytesKept);

    /// <summary>See the top of the file. <paramref name="now"/> is for tests.</summary>
    public PruneResult Prune(TimeSpan? maxAge = null, long? maxBytes = null, DateTimeOffset? now = null)
    {
        var age = maxAge ?? DefaultMaxAge;
        var cap = maxBytes ?? DefaultMaxBytes;
        var at = now ?? DateTimeOffset.Now;
        lock (_lock)
        {
            var kept = new List<(string Path, TurnCheckpoint Turn)>();
            var removed = 0;
            foreach (var file in Directory.Exists(Turns) ? SafeFiles(Turns, "*.json", recursive: true) : [])
            {
                var turn = Read(file);
                var old = turn is null || at - turn.UpdatedAt > age || (turn.Files.Count == 0 && at - turn.UpdatedAt > Grace);
                if (old && TryDelete(file)) removed++;
                else if (!old) kept.Add((file, turn!));
            }
            var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
            var recent = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.Exists(Objects) ? SafeFiles(Objects, "*", recursive: true) : [])
            {
                if (file.EndsWith(".tmp", StringComparison.Ordinal)) continue;
                try
                {
                    var info = new FileInfo(file);
                    sizes[info.Name] = info.Length;
                    if (at - new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) < Grace) recent.Add(info.Name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Gone already.
                }
            }
            var inMemory = _live.Select(r => r.Snapshot).ToList();
            var held = _live.SelectMany(r => r.HeldHashes).ToHashSet(StringComparer.Ordinal);
            HashSet<string> Referenced(IEnumerable<TurnCheckpoint> turns) =>
                turns.Concat(inMemory).SelectMany(t => t.Files).SelectMany(f => new[] { f.Before, f.After }).OfType<string>().ToHashSet(StringComparer.Ordinal);
            // Newest first; the oldest go while over budget (the newest always stays).
            kept = kept.OrderByDescending(k => k.Turn.UpdatedAt).ToList();
            var live = Referenced(kept.Select(k => k.Turn));
            long Total(HashSet<string> hashes) => hashes.Sum(h => sizes.GetValueOrDefault(h));
            var total = Total(live);
            while (total > cap && kept.Count > 1)
            {
                var oldest = kept[^1];
                kept.RemoveAt(kept.Count - 1);
                if (TryDelete(oldest.Path)) removed++;
                live = Referenced(kept.Select(k => k.Turn));
                total = Total(live);
            }
            var objects = 0;
            foreach (var (hash, _) in sizes)
            {
                if (live.Contains(hash) || held.Contains(hash) || recent.Contains(hash) || hash.Length < 3) continue;
                if (TryDelete(ObjectPath(hash))) objects++;
            }
            return new PruneResult(removed, objects, total);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IEnumerable<string> SafeFiles(string folder, string pattern, bool recursive = false)
    {
        try
        {
            return Directory.EnumerateFiles(folder, pattern, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
