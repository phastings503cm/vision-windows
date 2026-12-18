namespace Vision.Core;

// MARK: - Skill lists shared per project and revision (Vision for macOS 0.23 SlashSkillCache)
//
// The "/" hints and an empty chat's openers list the skills a chat can use. Reading them means walking several folders and
// parsing every SKILL.md — on the UI thread that stalled the first "/" typed, and a list cached by revision alone showed one
// project's skills in a chat of another. Lists are kept per (project, skills revision, sources), read off the UI thread, and
// shared by everything that asks; a list is good for 30 seconds, because a skill added on disk outside the app (the agent's own
// tools, another editor, a git pull) doesn't move the revision. An older revision's lists are stale for good and are dropped.

/// <summary>Skill lists read off the UI thread and shared per project, skills revision and sources. Thread-safe.</summary>
public sealed class SkillListCache
{
    /// <summary>How long a list stays good.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>The one the app shares (the "/" hints, the empty chat's openers).</summary>
    public static SkillListCache Shared { get; } = new();

    private readonly record struct Key(string? Project, int Revision, SkillSources Sources);

    private sealed record Entry(IReadOnlyList<Skill> Skills, DateTimeOffset LoadedAt);

    private readonly object _lock = new();
    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly Dictionary<Key, Task<IReadOnlyList<Skill>>> _loading = new();
    private readonly Func<DateTimeOffset> _clock;

    public SkillListCache(Func<DateTimeOffset>? clock = null) => _clock = clock ?? (() => DateTimeOffset.Now);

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
            return _entries.TryGetValue(key, out var entry) && (now ?? _clock()) - entry.LoadedAt < Lifetime ? entry.Skills : null;
        }
    }

    /// <summary>The list, from the cache or read off the calling thread (one read at a time per key: callers asking together share
    /// it). A folder that can't be read gives an empty list, which isn't kept.</summary>
    public async Task<IReadOnlyList<Skill>> LoadAsync(string? project, int revision, SkillSources sources, SkillLocations locations)
    {
        if (Cached(project, revision, sources) is { } hit) return hit;
        var key = KeyOf(project, revision, sources);
        Task<IReadOnlyList<Skill>> pending;
        lock (_lock)
        {
            if (!_loading.TryGetValue(key, out pending!))
            {
                pending = Task.Run(() => SkillCatalog.LoadAll(project, locations, sources));
                _loading[key] = pending;
            }
        }
        try
        {
            var skills = await pending.ConfigureAwait(false);
            lock (_lock)
            {
                // An older revision's lists are stale for good.
                foreach (var old in _entries.Keys.Where(k => k.Revision != revision).ToList()) _entries.Remove(old);
                _entries[key] = new Entry(skills, _clock());
            }
            return skills;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        finally
        {
            lock (_lock)
            {
                if (_loading.TryGetValue(key, out var current) && ReferenceEquals(current, pending)) _loading.Remove(key);
            }
        }
    }

    /// <summary>Forget every list.</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }
}
