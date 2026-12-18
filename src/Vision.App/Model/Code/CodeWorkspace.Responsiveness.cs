using System.IO;
using Vision.Core;

namespace Vision.App.Model.Code;

// MARK: - Code mode's disk work off the UI thread, for this project only (Vision for macOS 0.22: c527a57, 829869a)
//
// - Changes on disk count only when they are this project's: a chat working in another project no longer refreshes this tree.
//   Noise (node_modules, .git, bin/obj…) is judged inside the project, so a project that itself lives under a folder named
//   "build" or "dist" still reloads.
// - Open files are read again off the UI thread, once per burst, and touch the editor only when their contents changed. A save
//   or a reload from disk in the meantime wins over a read taken before it (EditorBuffer.DiskReadGeneration).
// - One tree refresh at a time: another asked for meanwhile runs once it is done. A file operation reads at once, and what it
//   reads wins over a read in flight.
// - Reopening a project reads only the active tab's file up front; the other tabs are read in the background and join in their
//   saved order.

public sealed partial class CodeWorkspace
{
    private bool _treeRefreshInFlight;
    private bool _treeRefreshAgain;

    /// <summary>How many times a change on disk asked for the tree to be refreshed (tests: another project's changes don't).</summary>
    internal int TreeRefreshRequests { get; private set; }

    /// <summary>Open files waiting to be read again, and whether a read is under way.</summary>
    private readonly HashSet<CodeDocument> _diskChecks = [];
    private bool _checkingDisk;

    /// <summary>The disk read under way for open files (tests wait for it).</summary>
    internal Task DiskCheck { get; private set; } = Task.CompletedTask;

    /// <summary>The background read of a reopened project's other tabs (tests wait for it).</summary>
    internal Task RestoreOthers { get; private set; } = Task.CompletedTask;

    /// <summary>Of <paramref name="paths"/>, the ones inside <paramref name="root"/>: whether the root itself is among them ("re-read
    /// everything": the watcher lost track), and the others that aren't noise.</summary>
    internal static (bool Everything, List<string> Interesting) ThisProjectsChanges(string root, IReadOnlyList<string> paths)
    {
        var top = root.TrimEnd('\\', '/');
        var everything = false;
        var interesting = new List<string>();
        foreach (var path in paths)
        {
            var trimmed = path.TrimEnd('\\', '/');
            if (string.Equals(trimmed, top, StringComparison.OrdinalIgnoreCase))
            {
                everything = true;
                continue;
            }
            if (!trimmed.StartsWith(top + "\\", StringComparison.OrdinalIgnoreCase) && !trimmed.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (FileFilter.IsNoise(trimmed[(top.Length + 1)..])) continue;
            interesting.Add(path);
        }
        return (everything, interesting);
    }

    /// <summary>The watcher's refresh: one at a time, and one asked for meanwhile runs once it is done.</summary>
    private async Task RefreshTreeInTurnAsync()
    {
        if (_treeRefreshInFlight)
        {
            _treeRefreshAgain = true;
            return;
        }
        _treeRefreshInFlight = true;
        try
        {
            do
            {
                _treeRefreshAgain = false;
                await ReadTreeAsync();
            }
            while (_treeRefreshAgain);
        }
        finally
        {
            _treeRefreshInFlight = false;
        }
    }

    /// <summary>Read these open files again off the UI thread (joining a read under way), and let each follow the disk.</summary>
    private void CheckOnDisk(IEnumerable<CodeDocument> buffers)
    {
        foreach (var buffer in buffers) _diskChecks.Add(buffer);
        if (_checkingDisk || _diskChecks.Count == 0) return;
        DiskCheck = CheckOnDiskAsync();
    }

    private async Task CheckOnDiskAsync()
    {
        _checkingDisk = true;
        try
        {
            while (_diskChecks.Count > 0)
            {
                // The generation is taken before the read: a save or reload meanwhile wins over what the read finds.
                var batch = _diskChecks.Select(b => (Buffer: b, b.Path, Generation: b.DiskReadGeneration)).ToList();
                _diskChecks.Clear();
                var reads = await Task.Run(() => batch.Select(job => EditorBuffer.ReadForCheck(job.Path)).ToList());
                for (var i = 0; i < batch.Count; i++)
                {
                    if (Buffers.Contains(batch[i].Buffer)) batch[i].Buffer.ApplyDiskRead(reads[i], batch[i].Generation);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The next change tries again.
        }
        finally
        {
            _checkingDisk = false;
        }
    }

    /// <summary>A reopened project's other tabs: read off the UI thread, opened here (an editor document belongs to the UI
    /// thread), each at its saved place — unless the project was closed or changed meanwhile, or the user opened it already.</summary>
    private async Task RestoreOthersAsync(CodeState state, List<string> others)
    {
        var tree = Tree;
        var reads = await Task.Run(() => others
            .Select(path => (Path: path, Read: File.Exists(path) && FileFilter.IsTextFile(path) ? EditorBuffer.ReadForCheck(path) : null))
            .ToList());
        if (tree is null || !ReferenceEquals(Tree, tree))
        {
            if (ReferenceEquals(_tabsJoining?.Paths, others)) _tabsJoining = null;
            return;
        }
        var hadNone = Buffers.Count == 0;
        _restoring = true;
        try
        {
            foreach (var (path, read) in reads)
            {
                if (Buffers.Any(b => SamePath(b.Path, path)) || CodeDocument.FromRead(path, read) is not { } buffer) continue;
                Buffers.Insert(InsertionIndex(state.Files, Buffers.Select(b => b.Path).ToList(), path), buffer);
            }
            if (hadNone && Buffers.Count > 0)
            {
                // The active tab couldn't be opened: the last one is, as before, and the editor shows if it did.
                ActiveBuffer ??= Buffers[^1];
                ShowEditor = state.Editor ?? true;
            }
        }
        finally
        {
            _restoring = false;
            // Joined (or gone from disk, which drops them from the saved tabs, as before).
            if (ReferenceEquals(_tabsJoining?.Paths, others)) _tabsJoining = null;
        }
        PersistState();
    }

    /// <summary>A reopened project's tabs still being read in the background, and the order they were saved in.</summary>
    private sealed record JoiningTabs(IReadOnlyList<string> Order, List<string> Paths);

    private JoiningTabs? _tabsJoining;

    /// <summary>The tabs to save: the open ones, and those of a reopened project still being read, each at its saved place — so
    /// a layout change meanwhile (the terminal opening with the project) or a quick move to another project doesn't save the
    /// project with its active tab alone.</summary>
    private List<string> TabsToSave()
    {
        var tabs = Buffers.Select(b => b.Path).ToList();
        if (_tabsJoining is not { } joining) return tabs;
        foreach (var path in joining.Paths)
        {
            if (tabs.Any(p => SamePath(p, path))) continue;
            tabs.Insert(InsertionIndex(joining.Order, tabs, path), path);
        }
        return tabs;
    }

    /// <summary>Where <paramref name="path"/> goes among the <paramref name="open"/> tabs so they keep the saved order: after every
    /// open tab saved before it.</summary>
    private static int InsertionIndex(IReadOnlyList<string> order, IReadOnlyList<string> open, string path)
    {
        int Position(string p)
        {
            for (var i = 0; i < order.Count; i++)
                if (SamePath(order[i], p)) return i;
            return int.MaxValue;
        }
        var mine = Position(path);
        var index = 0;
        for (var i = 0; i < open.Count; i++)
            if (Position(open[i]) < mine) index = i + 1;
        return index;
    }
}
