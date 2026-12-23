namespace Vision.Core;

// MARK: - What the tools ask
//
// Before a tool changes a file it asks the claims (WorkspaceClaims) whether another agent has it; a subagent has the file to
// itself from then on. A shell command is read for the files it evidently changes and for git commands that change the whole
// folder (TreeCommand). Without claims (a test, a context the app didn't give them) nothing is asked.

public static class ClaimGate
{
    /// <summary>Before a tool changes <paramref name="paths"/>: null when it may, else what to answer instead. A subagent has
    /// them for itself from then on.</summary>
    public static async Task<ToolResult?> RefusalAsync(this ToolContext context, IEnumerable<string> paths, CancellationToken cancellationToken,
                                                       string undone = "Nothing was written.")
    {
        if (context.Claims is null) return null;
        // A file's name can hold a credential's value (the call named it), which other agents must not be told.
        var secrets = context.Vault?.ValuesForRedaction() ?? [];
        // (A folder isn't written: the tool says so itself, and nobody is to be locked out of what is in it.)
        var files = paths.Where(p => !Directory.Exists(p) && !secrets.Any(s => s.Value.Length > 0 && p.Contains(s.Value, StringComparison.Ordinal)))
            .Select(p => ClaimPath.Of(p, context.Workspace)).ToList();
        return await context.RefusalAsync(files, undone, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same for files, folders and globs already in the form claims have.</summary>
    public static async Task<ToolResult?> RefusalAsync(this ToolContext context, IReadOnlyList<ClaimPath> paths, string undone,
                                                       CancellationToken cancellationToken)
    {
        if (context.Claims is not { } claims || context.Claimant is not { } claimant || paths.Count == 0) return null;
        // (A command that removes the project's own folder, or one around it, must not lock everyone out of it.)
        var around = paths.Where(p => p.Contains(context.Workspace)).ToList();
        var conflicts = claims.Conflicts(around, claimant);
        if (conflicts.Count == 0)
            conflicts = await claims.TakeAsync(paths.Where(p => !around.Contains(p)).ToList(), claimant, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        // Stopped while it waited: the agent may be gone already, so nothing more is changed in its name.
        if (cancellationToken.IsCancellationRequested) return new ToolResult(ToolWatchdog.CancelledMessage);
        if (conflicts.Count == 0) return null;
        return new ToolResult(RefusalText(conflicts, claimant, undone)) { Refused = conflicts.Select(c => c.Refused).ToList() };
    }

    /// <summary>Before a whole file is written over: what to answer instead when a subagent that is done had it and this agent
    /// never looked at it, which would throw that work away without anybody noticing. (A file that isn't text can't be read, so
    /// that isn't asked for.)</summary>
    public static ToolResult? UnseenWork(this ToolContext context, string path)
    {
        if (context.Claims is not { } claims || context.Claimant is not { } claimant || context.Seen is not { } seen || seen.HasSeen(path)) return null;
        if (claims.LastHolder(path) is not { } other || other.Id == claimant.Id || FileText.Read(path) is null) return null;
        return new ToolResult($"Error: another agent, “{other.Name}”, worked on {Path.GetFileName(path)}, and you haven't opened it with read_file. " +
                              "Nothing was written. Read it first, then make your change to what is there now.");
    }

    /// <summary>Before a shell command runs in <paramref name="folder"/>: what to answer instead when it would change a file another
    /// agent has, or the whole folder under agents at work in it. Otherwise no refusal, perhaps with a note to add to its result.</summary>
    public static async Task<(ToolResult? Refusal, string? Note)> CommandRefusalAsync(this ToolContext context, string command, string folder,
                                                                                    CancellationToken cancellationToken)
    {
        if (context.Claims is not { } claims || context.Claimant is not { } claimant) return (null, null);
        var secrets = context.Vault?.ValuesForRedaction() ?? [];
        string? note = null;
        var paths = new List<ClaimPath>();
        void Add(string path)
        {
            if (secrets.Any(s => s.Value.Length > 0 && path.Contains(s.Value, StringComparison.Ordinal))) return;
            paths.Add(ClaimPath.Of(path, context.Workspace));
        }
        foreach (var tree in TreeCommand.Read(command, folder, context.Shell.Kind))
        {
            if (tree.Paths.Count > 0)
            {
                foreach (var path in tree.Paths) Add(path);
                continue;
            }
            var others = claims.OthersWorkingIn(claimant, tree.Folder);
            if (others.Count == 0) continue;
            if (claimant.IsSubagent || tree.IsDestructive) return (new ToolResult(TreeRefusalText(tree, others, claimant)), null);
            note = $"[Agents were at work in this folder when `{tree.Name}` ran: {Listed(others, claimant)}. It may have taken in, or changed, files they aren't done with.]";
        }
        foreach (var edit in ShellEdits.For(command, folder, context.Shell.Kind))
        {
            if (!FileEdits.IsWindowsRooted(edit.Path) && !edit.Path.StartsWith('/')) continue;
            // (`cp x folder` changes a file in the folder, which one isn't said: that is let through.)
            if (edit.Operation != FileEditOperation.Deleted && Directory.Exists(edit.Path)) continue;
            Add(edit.Path);
        }
        return (await context.RefusalAsync(paths, "The command was not run.", cancellationToken).ConfigureAwait(false), note);
    }

    /// <summary>"“UI”, “API layer” (in another chat)"</summary>
    private static string Listed(IReadOnlyList<Claimant> others, Claimant asker)
    {
        var names = others.Select(other =>
        {
            var elsewhere = other.Chat != asker.Chat;
            if (!other.IsSubagent) return elsewhere ? "the agent of another chat" : "the main agent";
            return $"“{other.Name}”" + (elsewhere ? " (in another chat)" : "");
        }).ToList();
        return string.Join(", ", names.Take(6)) + (names.Count > 6 ? $" and {names.Count - 6} more" : "");
    }

    internal static string RefusalText(IReadOnlyList<ClaimConflict> conflicts, Claimant asker, string undone)
    {
        // One sentence for each agent that has something.
        var holders = new List<Claimant>();
        var files = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var conflict in conflicts)
        {
            if (!files.TryGetValue(conflict.Holder.Id, out var list))
            {
                holders.Add(conflict.Holder);
                files[conflict.Holder.Id] = list = [];
            }
            list.Add(conflict.File.Shown);
        }
        var waiting = conflicts.Where(c => c.HolderWaits).Select(c => c.Holder.Id).ToHashSet(StringComparer.Ordinal);
        var who = string.Join("; ", holders.Select(holder =>
        {
            var names = files[holder.Id];
            var shown = string.Join(", ", names.Take(6)) + (names.Count > 6 ? $" and {names.Count - 6} more" : "");
            var whose = holder.Chat != asker.Chat ? "an agent in another chat" : asker.IsSubagent ? "another agent" : "your agent";
            return $"{shown} {(names.Count == 1 ? "is" : "are")} being changed by {whose}, “{holder.Name}”"
                   + (waiting.Contains(holder.Id) ? " (it is waiting for a model server)" : "");
        }));
        string advice;
        if (asker.IsSubagent)
            advice = "Leave it for now and do the rest of your task, then try again. If it is still taken, don't work around it: say in your report what should change there.";
        else if (holders.Any(h => h.Chat == asker.Chat))
            advice = "Wait for that agent (agent_status with wait_seconds) or stop it (agent_stop), or do something else first.";
        else
            advice = "Do something else first and try again, or tell the user.";
        return $"Error: {who}. {undone} {advice}";
    }

    private static string TreeRefusalText(TreeCommand tree, IReadOnlyList<Claimant> others, Claimant asker)
    {
        var who = Listed(others, asker);
        if (asker.IsSubagent)
            return $"Error: `{tree.Name}` changes the whole folder, and others are at work in it: {who}. The command was not run. Leave it to the main agent and say in your report that it is needed. For your own files name them, as in `git add <file>` and `git commit -m … -- <file>`.";
        // (It can only wait for, or stop, agents of its own chat.)
        var isOwn = others.Any(o => o.Chat == asker.Chat);
        var advice = isOwn ? "Wait for them (agent_status with wait_seconds) or stop them (agent_stop) first." : "Do something else first and try again, or tell the user.";
        return $"Error: `{tree.Name}` can throw away the work of agents still busy in this folder: {who}. The command was not run. {advice}";
    }
}
