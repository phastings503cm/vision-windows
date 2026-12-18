using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Use worktree (per repository) and the archive's worktree clean-up
//
// The "Use worktree" choice is kept per repository — by its main checkout, so a project opened at one of its own worktrees
// shares it (AgentHost.AutoWorktree.cs works out the key) — and is off until turned on. Stored as "worktreeProjects", a sorted
// list, only while one is on; "cleanUpWorktreeWhenArchived" only when it is turned off. (Vision for macOS: WorktreePreferences,
// worktree.autoProjects.v1 and worktree.cleanUpWhenArchived.v1.)

public sealed partial class AppConfig
{
    /// <summary>Main checkouts (<see cref="ProjectKey"/>) whose new code chats each get their own worktree. Older builds ignore it.</summary>
    public HashSet<string> WorktreeProjects { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Settings › General › Git › Clean up a worktree when its chat is archived: a worktree chat's Archive takes its
    /// worktree and branch with it when they hold nothing that isn't merged. On by default.</summary>
    [ObservableProperty] private bool _cleanUpWorktreeWhenArchived = true;

    /// <summary>Raised when a repository's Use worktree choice changes.</summary>
    public event Action? WorktreeProjectsChanged;

    /// <summary>New code chats under <paramref name="key"/> (a main checkout) start in their own worktree.</summary>
    public bool UsesWorktrees(string? key)
    {
        var clean = ProjectKey(key);
        return clean.Length > 0 && WorktreeProjects.Contains(clean);
    }

    /// <summary>Turn Use worktree on or off for <paramref name="key"/> (a main checkout), and save it.</summary>
    public void SetUsesWorktrees(string? key, bool on)
    {
        var clean = ProjectKey(key);
        if (clean.Length == 0) return;
        if (!(on ? WorktreeProjects.Add(clean) : WorktreeProjects.Remove(clean))) return;
        Persist();
        WorktreeProjectsChanged?.Invoke();
    }

    /// <summary>What "worktreeProjects" holds: nothing while none is on, so the settings file only says it once one was.</summary>
    private List<string>? WorktreeProjectsToStore =>
        WorktreeProjects.Count == 0 ? null : WorktreeProjects.Order(StringComparer.OrdinalIgnoreCase).ToList();

    private void LoadWorktreeProjects(IEnumerable<string>? stored)
    {
        foreach (var project in stored ?? [])
            if (!string.IsNullOrWhiteSpace(project)) WorktreeProjects.Add(ProjectKey(project));
    }
}
