using System.IO;
using Vision.Core;

namespace Vision.App.Model;

/// <summary>Skills as a chat sees them, read once per project, skills revision and skill sources — the "/" list, an empty
/// chat's openers, the Skills popup and Settings › Skills all ask, and the read walks every skill folder and rule file on disk.
/// The read runs off the UI thread (a second ask while one is under way joins it). A list is good for <see cref="Lifetime"/>:
/// the revision moves only for changes made in the app, so a skill added on disk (by the agent's own tools, another editor, a
/// git pull) shows up once the list is this old. Lists of an older revision are dropped for good. Vision for macOS's
/// SlashSkillCache (19efd83, 3266bab). Safe from any thread.</summary>
public sealed class SkillListCache
{
    /// <summary>How long a list stays good.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly record struct Key(string Project, int Revision, int Sources);

    private sealed record Entry(IReadOnlyList<Skill> Skills, DateTimeOffset At);

    private readonly Func<string?, SkillSources, IReadOnlyList<Skill>> _read;
    private readonly Lock _lock = new();
    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly Dictionary<Key, Task<IReadOnlyList<Skill>>> _reading = new();

    /// <param name="read">Reads a project's skills (null: no project) from disk; called off the UI thread.</param>
    public SkillListCache(Func<string?, SkillSources, IReadOnlyList<Skill>> read) => _read = read;

    /// <summary>The clock lists are timed on (tests move it).</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>How many times the disk was read (tests).</summary>
    internal int Reads { get; private set; }

    private static Key KeyOf(string? project, int revision, SkillSources sources) =>
        new(project is null ? "" : Path.GetFullPath(project).TrimEnd('\\', '/').ToUpperInvariant(), revision, (int)sources);

    /// <summary>The list for this project, revision and sources when one is good now; null otherwise (ask <see cref="GetAsync"/>).</summary>
    public IReadOnlyList<Skill>? Cached(string? project, int revision, SkillSources sources)
    {
        var key = KeyOf(project, revision, sources);
        lock (_lock)
            return _entries.TryGetValue(key, out var entry) && Clock() - entry.At < Lifetime ? entry.Skills : null;
    }

    /// <summary>The list, at once when a good one is cached (and <paramref name="fresh"/> isn't asked), otherwise read off the
    /// UI thread — joining a read of the same list already under way.</summary>
    public Task<IReadOnlyList<Skill>> GetAsync(string? project, int revision, SkillSources sources, bool fresh = false)
    {
        var key = KeyOf(project, revision, sources);
        lock (_lock)
        {
            if (!fresh && _entries.TryGetValue(key, out var entry) && Clock() - entry.At < Lifetime) return Task.FromResult(entry.Skills);
            if (_reading.TryGetValue(key, out var under)) return under;
            var read = ReadAsync(key, project, sources);
            // (A read that finished at once has already removed itself; it isn't left behind as "under way".)
            if (!read.IsCompleted) _reading[key] = read;
            return read;
        }
    }

    private async Task<IReadOnlyList<Skill>> ReadAsync(Key key, string? project, SkillSources sources)
    {
        try
        {
            var skills = await Task.Run(() =>
            {
                lock (_lock) Reads++;
                return _read(project, sources);
            }).ConfigureAwait(false);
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
            lock (_lock) _reading.Remove(key);
        }
    }

    /// <summary>Forget every list (the skill folders changed under the app in a way the revision doesn't show).</summary>
    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }
}
