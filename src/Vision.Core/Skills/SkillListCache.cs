namespace Vision.Core;

// MARK: - Skill lists shared per project and revision (Vision for macOS 0.22/0.23 SlashSkillCache: 19efd83, 3266bab, 5d0e852)
//
// The "/" hints, an empty chat's openers, the composer's Skills popup and Settings › Skills list the skills a chat can use.
// Reading them means walking several folders and parsing every SKILL.md — on the UI thread that stalled the first "/" typed, and
// a list cached by revision alone showed one project's skills in a chat of another. Lists are kept per (project, skills revision,
// sources), read off the UI thread (a second ask while one is under way joins it), and shared by everything that asks; a list is
// good for 30 seconds, because a skill added on disk outside the app (the agent's own tools, another editor, a git pull) doesn't
// move the revision. An older revision's lists are stale for good and are dropped. The app's host owns one (AgentHost.SkillLists).

/// <summary>Skill lists read off the UI thread and shared per project, skills revision and sources. Thread-safe.</summary>
public sealed class SkillListCache
{
    /// <summary>How long a list stays good.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly record struct Key(string? Project, int Revision, SkillSources Sources);

    private sealed record Entry(IReadOnlyList<Skill> Skills, DateTimeOffset LoadedAt);

    private readonly object _lock = new();
    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly Dictionary<Key, Task<IReadOnlyList<Skill>>> _loading = new();
    private readonly Func<string?, SkillSources, IReadOnlyList<Skill>>? _read;

    /// <summary>A cache whose lists are read with <see cref="LoadAsync"/> (the skill locations given per call).</summary>
    public SkillListCache(Func<DateTimeOffset>? clock = null) => Clock = clock ?? (() => DateTimeOffset.Now);

    /// <summary>A cache whose lists are read by <paramref name="read"/> (a project's skills, null: no project), called off the UI
    /// thread by <see cref="GetAsync"/>.</summary>
    public SkillListCache(Func<string?, SkillSources, IReadOnlyList<Skill>> read, Func<DateTimeOffset>? clock = null) : this(clock) =>
        _read = read;

    /// <summary>The clock lists are timed on (tests move it).</summary>
    public Func<DateTimeOffset> Clock { get; set; }

    /// <summary>A project folder as a key: full, without a trailing separator, in one case (Windows paths ignore it).</summary>
    private static string? ProjectKey(string? project)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        try
        {
            project = Path.GetFullPath(project);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Kept as given.
        }
        return project.TrimEnd('\\', '/').ToUpperInvariant();
    }

    private static Key KeyOf(string? project, int revision, SkillSources sources) => new(ProjectKey(project), revision, sources);

    /// <summary>The list for this project, revision and sources if one was read less than <see cref="Lifetime"/> ago (as of
    /// <paramref name="now"/>); null otherwise.</summary>
    public IReadOnlyList<Skill>? Cached(string? project, int revision, SkillSources sources, DateTimeOffset? now = null)
    {
        var key = KeyOf(project, revision, sources);
        lock (_lock)
        {
            return _entries.TryGetValue(key, out var entry) && (now ?? Clock()) - entry.LoadedAt < Lifetime ? entry.Skills : null;
        }
    }

    /// <summary>The list, at once when a good one is cached (and <paramref name="fresh"/> isn't asked), otherwise read off the
    /// UI thread with the reader this cache was made with — joining a read of the same list already under way. A read that fails
    /// throws to the caller and isn't kept.</summary>
    public Task<IReadOnlyList<Skill>> GetAsync(string? project, int revision, SkillSources sources, bool fresh = false)
    {
        var read = _read ?? throw new InvalidOperationException("This skill list cache was made without a reader; use LoadAsync.");
        return Get(project, revision, sources, fresh, () => read(project, sources));
    }

    /// <summary>The list, from the cache or read off the calling thread from <paramref name="locations"/> (one read at a time per
    /// key: callers asking together share it). A folder that can't be read gives an empty list, which isn't kept.</summary>
    public async Task<IReadOnlyList<Skill>> LoadAsync(string? project, int revision, SkillSources sources, SkillLocations locations)
    {
        try
        {
            return await Get(project, revision, sources, fresh: false, () => SkillCatalog.LoadAll(project, locations, sources))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private Task<IReadOnlyList<Skill>> Get(string? project, int revision, SkillSources sources, bool fresh, Func<IReadOnlyList<Skill>> read)
    {
        var key = KeyOf(project, revision, sources);
        lock (_lock)
        {
            if (!fresh && _entries.TryGetValue(key, out var entry) && Clock() - entry.LoadedAt < Lifetime) return Task.FromResult(entry.Skills);
            if (_loading.TryGetValue(key, out var under)) return under;
            var reading = ReadAsync(key, read);
            // (A read that finished at once has already removed itself; it isn't left behind as "under way".)
            if (!reading.IsCompleted) _loading[key] = reading;
            return reading;
        }
    }

    private async Task<IReadOnlyList<Skill>> ReadAsync(Key key, Func<IReadOnlyList<Skill>> read)
    {
        try
        {
            var skills = await Task.Run(read).ConfigureAwait(false);
            lock (_lock)
            {
                // An older revision's lists are stale for good.
                foreach (var stale in _entries.Keys.Where(k => k.Revision != key.Revision).ToList()) _entries.Remove(stale);
                _entries[key] = new Entry(skills, Clock());
            }
            return skills;
        }
        finally
        {
            lock (_lock) _loading.Remove(key);
        }
    }

    /// <summary>Forget every list (the skill folders changed under the app in a way the revision doesn't show).</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }
}
