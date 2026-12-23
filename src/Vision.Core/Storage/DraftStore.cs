namespace Vision.Core;

// MARK: - Unsent prompts, kept on disk (Vision for macOS: AppTransport saveDraft / savedDraft / waitForDraftWrites)
//
// Each chat's unsent prompt is saved a moment after typing stops, to drafts\<chat id>.txt in the data folder, so a relaunch
// — or a crash — loses nothing typed. The files are written one at a time on a writer of their own, never on the UI thread
// (sending a message clears its chat's draft, and that write used to be part of the send). Until a write lands, Load answers
// from memory; each save is numbered, so a write that lands only forgets the copy in memory when nothing newer was asked for
// since (saving "a", "b", "a" never briefly reads back "b"). Quitting waits for the writer (Flush).
//
// The same writer keeps the other files in the folder — the messages sent into a running turn and not read yet
// (AgentHost.SteeringKept.cs) — so everything the drafts folder holds reaches the disk in the order it was asked for.

/// <summary>The composer's unsent drafts on disk, one file per chat, written off the calling thread in order.</summary>
public sealed class DraftStore
{
    /// <summary>The folder's name in the data folder.</summary>
    public const string FolderName = "drafts";

    private readonly Lock _lock = new();
    /// <summary>Drafts handed to the writer and not on disk yet, by chat, with the number of the save that asked for each.</summary>
    private readonly Dictionary<string, (string Text, long Generation)> _inFlight = new(StringComparer.Ordinal);
    /// <summary>What the files hold, by file name (<see cref="FileName"/>: a chat id that isn't a file name as it is reads back
    /// all the same), once <see cref="Preload"/> has read them (and every write since keeps it current); null until then, when
    /// <see cref="Load"/> reads the file.</summary>
    private Dictionary<string, string>? _onDisk;
    private long _generation;

    private readonly Lock _writerLock = new();
    private Task _writes = Task.CompletedTask;

    public DraftStore(string folder) => Folder = folder;

    public string Folder { get; }

    /// <summary>Raised (on the writer's thread) with the reason when a draft couldn't be written.</summary>
    public event Action<string>? SaveFailed;

    /// <summary>Tests: runs on the writer just before each draft is written (to hold a write back).</summary>
    public Action<string>? BeforeWriteForTesting { get; set; }

    /// <summary>A chat id as a file name: letters, digits, dash and underscore only.</summary>
    public static string FileName(string chatId) => PromptTimelineStore.SafeName(chatId) + ".txt";

    /// <summary>The file that keeps <paramref name="chatId"/>'s draft.</summary>
    public string PathFor(string chatId) => Path.Combine(Folder, FileName(chatId));

    /// <summary>Keep <paramref name="text"/> as the chat's unsent draft — exactly as given: trailing line breaks and spaces stay.
    /// An empty text deletes the file. Returns at once; the file is written on the writer.</summary>
    public void Save(string chatId, string text)
    {
        long generation;
        lock (_lock)
        {
            generation = ++_generation;
            _inFlight[chatId] = (text, generation);
        }
        var path = PathFor(chatId);
        Enqueue(() =>
        {
            string? failure = null;
            try
            {
                BeforeWriteForTesting?.Invoke(chatId);
                if (text.Length == 0)
                {
                    File.Delete(path);
                }
                else
                {
                    Directory.CreateDirectory(Folder);
                    var temp = path + ".tmp";
                    File.WriteAllText(temp, text, TextUtil.Utf8NoBom);
                    File.Move(temp, path, overwrite: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                failure = error.Message;
            }
            lock (_lock)
            {
                if (failure is null && _onDisk is { } disk)
                {
                    if (text.Length == 0) disk.Remove(FileName(chatId));
                    else disk[FileName(chatId)] = text;
                }
                // Only the newest save forgets the copy in memory: a failed one keeps it, so the box still gets it back.
                if (failure is null && _inFlight.TryGetValue(chatId, out var pending) && pending.Generation == generation) _inFlight.Remove(chatId);
            }
            if (failure is not null) SaveFailed?.Invoke(failure);
        });
    }

    /// <summary>The chat's unsent draft: what was last saved (written or not), else what its file holds, else "".</summary>
    public string Load(string chatId)
    {
        lock (_lock)
        {
            if (_inFlight.TryGetValue(chatId, out var pending)) return pending.Text;
            if (_onDisk is { } disk) return disk.GetValueOrDefault(FileName(chatId), "");
        }
        return ReadFile(PathFor(chatId));
    }

    /// <summary>When the chat's draft last changed (UTC): now while a save is on its way, else its file's time; long ago when there
    /// is none.</summary>
    public DateTime LastChanged(string chatId)
    {
        lock (_lock)
        {
            if (_inFlight.ContainsKey(chatId)) return DateTime.UtcNow;
        }
        try
        {
            var path = PathFor(chatId);
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>Forget the chat's draft (it was sent, cleared, or the chat was deleted).</summary>
    public void Clear(string chatId) => Save(chatId, "");

    /// <summary>Read every draft on disk into memory, so <see cref="Load"/> answers without touching the disk. Runs on the writer
    /// (after whatever was asked for before it, so nothing it reads is stale); returns at once.</summary>
    public void Preload() => Enqueue(ReadAll);

    private void ReadAll()
    {
        var read = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(Folder))
            {
                foreach (var file in Directory.EnumerateFiles(Folder, "*.txt"))
                {
                    var name = Path.GetFileName(file);
                    // Only "<chat id>.txt": the steering copies ("<chat id>.steer.txt") are not drafts.
                    if (name.IndexOf('.') != name.Length - 4) continue;
                    var text = ReadFile(file);
                    if (text.Length > 0) read[name] = text;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return; // Load reads each file itself, as before.
        }
        // Every write asked for before this one has landed; every one after keeps it current.
        lock (_lock) _onDisk ??= read;
    }

    /// <summary>Run <paramref name="write"/> on the writer, after everything asked for before it (the folder's other files).
    /// What it throws is its own business: the writer carries on.</summary>
    public void Enqueue(Action write)
    {
        lock (_writerLock)
        {
            _writes = _writes.ContinueWith(_ =>
            {
                try
                {
                    write();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Best effort: what it kept is still in memory.
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>Wait (a bounded while) until everything handed to the writer is on disk: the app quitting, and tests. False
    /// when it is still writing after <paramref name="timeout"/>.</summary>
    public bool Flush(TimeSpan? timeout = null)
    {
        Task pending;
        lock (_writerLock) pending = _writes;
        try
        {
            return pending.Wait(timeout ?? TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    private static string ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, TextUtil.Utf8NoBom) : "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }
}
