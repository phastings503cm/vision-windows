using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Keeping git in sync before turns
//
// When the open project has a git remote, the harness keeps the working branch level with origin before turns: fetch,
// fast-forward when the tree is clean, push when ahead (creating the upstream on a first push), rebase a clean diverged
// branch and abort on the first conflict. It never forces, never resets, never touches uncommitted work — anything it
// refuses to guess at is reported into the chat instead. Throttled to one attempt per workspace every few minutes;
// Settings › General turns it off globally and `/git-sync off` per chat; a prompt that says "don't sync" / "without
// pulling" / "do not touch git" is honored automatically.
//
// The same behaviour and the same words as Vision for macOS (GitSync.swift and its app layer).

public sealed partial class AgentHost
{
    private readonly Dictionary<string, DateTimeOffset> _gitSyncAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _gitSyncOff = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gitSyncRunning = new(StringComparer.OrdinalIgnoreCase);
    private readonly GitSync _git = new();

    /// <summary>How long between attempts in one workspace (the fetch is the expensive part).</summary>
    public static readonly TimeSpan GitSyncInterval = TimeSpan.FromMinutes(4);

    /// <summary>Whether the chat has asked git to be left alone (`/git-sync off`).</summary>
    public bool GitSyncOffFor(string sessionId)
    {
        lock (_gitSyncOff) return _gitSyncOff.GetValueOrDefault(sessionId);
    }

    /// <summary>`/git-sync on|off`: set whether this chat syncs before turns.</summary>
    public void SetGitSyncFor(string sessionId, bool off)
    {
        lock (_gitSyncOff) _gitSyncOff[sessionId] = off;
    }

    /// <summary>`/git-sync [on|off]`: show or set whether this chat syncs before its turns.</summary>
    private void GitSyncCommand(string? argument, SessionVM vm)
    {
        switch (argument?.Trim().ToLowerInvariant())
        {
            case "on" or "yes" or "true":
                SetGitSyncFor(vm.Id, off: false);
                vm.Note("Git sync is on for this chat: before a turn, the branch is fetched and fast-forwarded, pushed or rebased " +
                        "(never forcing, never touching uncommitted work).");
                return;
            case "off" or "no" or "false":
                SetGitSyncFor(vm.Id, off: true);
                vm.Note("Git sync is off for this chat: turns leave git exactly as it is.");
                return;
            case null or "":
                var state = GitSyncOffFor(vm.Id) ? "off for this chat" : "on";
                var global = Config.GitSyncEnabled ? "" : " (the global switch in Settings › General is off, so nothing syncs)";
                vm.Note($"Git sync is {state}{global}. Change it with `/git-sync on` or `/git-sync off`.");
                return;
            default:
                vm.Note($"Unknown setting “{argument}”. Use `/git-sync on` or `/git-sync off`.", MessageRole.Error);
                return;
        }
    }

    /// <summary>
    /// Bring the project's branch level with origin before a turn, and say what happened in the chat. Never throws: a sync
    /// that can't run is a line of news, not a failed turn.
    /// </summary>
    public async Task GitSyncBeforeTurnAsync(SessionVM vm, string prompt, CancellationToken cancellationToken)
    {
        // A worktree's branch stays local until the chat is done with it: syncing would publish it to origin on the first turn.
        if (WorktreeFor(vm.Id) is not null) return;
        // Taking a picture of finished work leaves the work as it is: what to do with it is the user's to say.
        if (IsTakingScreenshot(vm.Id)) return;
        if (!Config.GitSyncEnabled) return;
        if (GitSyncOffFor(vm.Id)) return;
        if (GitSync.PromptDeclinesSync(prompt)) return;
        var workspace = vm.WorkingFolder;
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(Path.Combine(workspace, ".git"))
            && !File.Exists(Path.Combine(workspace, ".git"))) return;
        // One attempt per workspace every few minutes, and never two at once.
        var key = Path.GetFullPath(workspace);
        lock (_gitSyncAt)
        {
            if (_gitSyncRunning.Contains(key)) return;
            if (_gitSyncAt.TryGetValue(key, out var at) && DateTimeOffset.Now - at < GitSyncInterval) return;
            _gitSyncRunning.Add(key);
            _gitSyncAt[key] = DateTimeOffset.Now;
        }
        // "Syncing with origin…" while the turn waits on git, so a slow fetch doesn't look stuck (AgentHost.GitSyncStatus.cs).
        ShowSyncing(vm.Id);
        try
        {
            // Stop ends the sync at once (and never part-way through a rebase or merge); a stopped sync says nothing.
            var report = await (GitCheckForTesting ?? _git.CheckAsync)(workspace, cancellationToken).ConfigureAwait(false);
            // Nothing to say for the ordinary cases (not a repo, no remote, up to date).
            if (report.Notice is not { Length: > 0 } notice) return;
            cancellationToken.ThrowIfCancellationRequested();
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (Session(vm.Id) is not { } live) return;
                live.Note(notice);
                Log.RecordItem(vm.Id, "notice", notice);
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (Session(vm.Id) is not { } live) return;
                var notice = $"🔄 Git sync couldn't run: {error.Message}";
                live.Note(notice);
                Log.RecordItem(vm.Id, "notice", notice);
            });
        }
        finally
        {
            lock (_gitSyncAt) _gitSyncRunning.Remove(key);
            ClearSyncing(vm.Id);
        }
    }
}
