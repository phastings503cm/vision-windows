namespace Vision.Core;

/// <summary>What the Changed Files panel's diff shows for one file: its lines, or a sentence saying why there are none.</summary>
public abstract record FileDiffResult
{
    public sealed record Lines(IReadOnlyList<string> Text) : FileDiffResult;

    public sealed record Message(string Text) : FileDiffResult;
}

/// <summary>What changed in one file: from the turns' checkpoints where they have it, before and after. For any other, git is asked
/// (Vision for macOS's ChangedFileDiff): its <c>git diff</c> against HEAD — or, for a file git doesn't track yet, the whole file as
/// new. Reads the store and runs git several times: call it off the UI thread.</summary>
public static class ChangedFileDiff
{
    /// <summary>The most lines the diff shows.</summary>
    public const int MaxLines = 4_000;

    public const string NotInRepository = "This file isn't in a git repository, so there's no diff to show.";
    public const string NoDifference = "No difference from the last commit — the change may already be committed.";

    /// <summary>What a row of the panel stands for: what the chat did to the file, and nothing anybody else did — also outside a git
    /// repository, and once it is committed. <paramref name="root"/>: the folder its path is shown relative to.</summary>
    public static async Task<FileDiffResult> LoadAsync(ChangedFile file, CheckpointStore store, string? root, GitSync.Runner? run = null,
                                                     CancellationToken cancellationToken = default)
    {
        if (file.Recorded is not { } recorded) return await LoadAsync(file.Path, run, cancellationToken).ConfigureAwait(false);
        var diff = CheckpointRewind.Diff(store, recorded, root, maxLines: int.MaxValue); // (the lines shown are few all the same)
        if (diff.StartsWith("--- ", StringComparison.Ordinal)) return new FileDiffResult.Lines(Trimmed(diff));
        if (IsKept(store, recorded)) return new FileDiffResult.Message(diff);
        // Its contents weren't kept (too large, say): git may still have something to compare it with.
        return await LoadAsync(file.Path, run, cancellationToken).ConfigureAwait(false) is FileDiffResult.Lines lines ? lines : new FileDiffResult.Message(diff);
    }

    private static bool IsKept(CheckpointStore store, CheckpointFile file) =>
        (file.Before is null ? file.Skipped is null : store.Has(file.Before))
        && (file.IsLate ? file.Skipped is null : file.After is null || store.Has(file.After));

    public static async Task<FileDiffResult> LoadAsync(string path, GitSync.Runner? run = null,
                                                     CancellationToken cancellationToken = default)
    {
        run ??= GitSync.ProcessRunner();
        // Run from the nearest folder that still exists (a deleted file's own folder may be gone too).
        var folder = Path.GetDirectoryName(path);
        while (folder is { Length: > 0 } && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        if (string.IsNullOrEmpty(folder)) return new FileDiffResult.Message(NotInRepository);
        var top = await run(folder, ["rev-parse", "--show-toplevel"], 10, cancellationToken).ConfigureAwait(false);
        if (top.Code != 0) return new FileDiffResult.Message(NotInRepository);
        var tracked = await run(folder, ["diff", "--no-color", "HEAD", "--", path], 15, cancellationToken).ConfigureAwait(false);
        if (tracked.Code == 0 && tracked.Output.Trim().Length > 0) return new FileDiffResult.Lines(Trimmed(tracked.Output));
        if (File.Exists(path) && (await run(folder, ["ls-files", "--error-unmatch", "--", path], 10, cancellationToken).ConfigureAwait(false)).Code != 0)
        {
            // Untracked: the whole file is new. (`--no-index` exits 1 when the files differ; git reads /dev/null on Windows too.)
            var fresh = await run(folder, ["diff", "--no-color", "--no-index", "--", "/dev/null", path], 15, cancellationToken).ConfigureAwait(false);
            if (fresh.Output.Contains("@@", StringComparison.Ordinal)) return new FileDiffResult.Lines(Trimmed(fresh.Output));
        }
        return new FileDiffResult.Message(NoDifference);
    }

    /// <summary>git's output as lines (CR LF read as one break, no empty last line), at most <see cref="MaxLines"/> and then
    /// "… N more lines".</summary>
    public static IReadOnlyList<string> Trimmed(string output)
    {
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count > MaxLines)
        {
            var more = lines.Count - MaxLines;
            lines = [.. lines.Take(MaxLines), $"… {more} more lines"];
        }
        return lines;
    }
}
