using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure;

namespace Vision.App.Model.Code;

/// <summary>One entry in the project tree. Children load on first expansion, so opening a large
/// repository costs one directory read rather than a full walk.</summary>
public sealed partial class FileNode : ObservableObject
{
    public string Path { get; }
    public bool IsDirectory { get; }
    public string Name { get; }
    public bool IsPlaceholder { get; }

    /// <summary>Until a folder is read it holds one placeholder child, which is what gives the tree
    /// its expander arrow.</summary>
    public ObservableCollection<FileNode> Children { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Glyph))] private bool _isExpanded;
    [ObservableProperty] private bool _isSelected;
    /// <summary>An open editor has unsaved changes for this file.</summary>
    [ObservableProperty] private bool _isDirty;

    private bool _loaded;
    /// <summary>The read under way (or done), and which one is the newest: a newer read wins over one still in flight.</summary>
    private Task? _loading;
    private int _loadGeneration;

    public FileNode(string path, bool isDirectory)
    {
        Path = path;
        IsDirectory = isDirectory;
        Name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        if (Name.Length == 0) Name = path;
        if (isDirectory) Children.Add(new FileNode());
    }

    private FileNode()
    {
        Path = "";
        Name = "";
        IsPlaceholder = true;
    }

    public string Glyph => Icons.ForFile(Name, IsDirectory, IsExpanded).Glyph;
    public string Tint => Icons.ForFile(Name, IsDirectory, false).Tint;

    partial void OnIsExpandedChanged(bool value)
    {
        // Read off the UI thread: a big or slow (network) folder doesn't freeze the window; its placeholder shows meanwhile.
        if (value) _ = LoadAsync();
    }

    /// <summary>Read this directory, keeping the expansion state of children that survive.</summary>
    public void Load(bool force = false)
    {
        if (!IsDirectory || (_loaded && !force)) return;
        _loaded = true;
        // Read here and now: a read still in flight is out of date.
        var generation = ++_loadGeneration;
        _loading = null;
        foreach (var existing in Apply(ReadEntries(Path), generation))
            existing.Load(force);
    }

    /// <summary>Read this directory off the UI thread, then update the children on it (keeping the expansion state of those that
    /// survive, and re-reading the open ones). A newer read wins over one still in flight; the returned task ends once the
    /// newest read has landed.</summary>
    public Task LoadAsync(bool force = false)
    {
        if (!IsDirectory) return Task.CompletedTask;
        if (_loaded && !force) return _loading ?? Task.CompletedTask;
        _loaded = true;
        return _loading = ReadAsync(++_loadGeneration, force);
    }

    private async Task ReadAsync(int generation, bool force)
    {
        var path = Path;
        var entries = await Task.Run(() => ReadEntries(path));
        if (generation != _loadGeneration)
        {
            // A newer read took over (or a read in place, which is done already): done once it is.
            if (_loading is { } newer) await newer;
            return;
        }
        var open = Apply(entries, generation);
        if (open.Count > 0) await Task.WhenAll(open.Select(child => child.LoadAsync(force)));
    }

    /// <summary>This folder's entries as the tree shows them: folders first, then Explorer's natural order (file2 before
    /// file10); the OS's own clutter and ignored names left out. Any thread.</summary>
    internal static List<(string FullName, string Name, bool IsDirectory)> ReadEntries(string path)
    {
        var entries = new List<(string FullName, string Name, bool IsDirectory)>();
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            {
                var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                // Hidden *and* system is the OS's own clutter (desktop.ini, $RECYCLE.BIN); dotfiles stay.
                if (entry.Attributes.HasFlag(FileAttributes.Hidden) && entry.Attributes.HasFlag(FileAttributes.System)) continue;
                if (FileFilter.IsIgnored(entry.Name, isDirectory)) continue;
                entries.Add((entry.FullName, entry.Name, isDirectory));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // An unreadable folder shows empty.
        }
        entries.Sort((a, b) => a.IsDirectory != b.IsDirectory ? (a.IsDirectory ? -1 : 1) : NaturalCompare(a.Name, b.Name));
        return entries;
    }

    /// <summary>Show <paramref name="entries"/> as the children (UI thread); returns the surviving folders that are open, to be
    /// read again too.</summary>
    private List<FileNode> Apply(List<(string FullName, string Name, bool IsDirectory)> entries, int generation)
    {
        var previous = Children.Where(c => !c.IsPlaceholder).ToDictionary(c => c.Path, StringComparer.OrdinalIgnoreCase);
        var loaded = new List<FileNode>(entries.Count);
        var open = new List<FileNode>();
        foreach (var (fullName, _, isDirectory) in entries)
        {
            if (previous.TryGetValue(fullName, out var existing) && existing.IsDirectory == isDirectory)
            {
                if (existing.IsExpanded) open.Add(existing);
                loaded.Add(existing);
            }
            else
            {
                loaded.Add(new FileNode(fullName, isDirectory));
            }
        }
        Sync(loaded);
        return open;
    }

    /// <summary>Update the children in place so the tree keeps its scroll position and selection.</summary>
    private void Sync(List<FileNode> next)
    {
        for (var i = Children.Count - 1; i >= 0; i--)
        {
            if (!next.Contains(Children[i])) Children.RemoveAt(i);
        }
        for (var i = 0; i < next.Count; i++)
        {
            var current = Children.IndexOf(next[i]);
            if (current < 0) Children.Insert(i, next[i]);
            else if (current != i) Children.Move(current, i);
        }
    }

    /// <summary>Re-read every directory that is currently open.</summary>
    public void RefreshExpanded()
    {
        if (!IsDirectory || !IsExpanded) return;
        Load(force: true);
        foreach (var child in Children.ToList()) child.RefreshExpanded();
    }

    /// <summary><see cref="ExpandToward"/> with each folder on the way read off the UI thread: a project opened at a file deep
    /// in a big tree doesn't hold the window. Returns the node for the target when found.</summary>
    public async Task<FileNode?> ExpandTowardAsync(string target)
    {
        if (string.Equals(Path, target, StringComparison.OrdinalIgnoreCase)) return this;
        if (!IsDirectory) return null;
        var prefix = Path.EndsWith('\\') || Path.EndsWith('/') ? Path : Path + System.IO.Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        await LoadAsync();
        IsExpanded = true;
        foreach (var child in Children.ToList())
        {
            if (child.IsPlaceholder) continue;
            if (string.Equals(child.Path, target, StringComparison.OrdinalIgnoreCase)) return child;
            if (child.IsDirectory && target.StartsWith(child.Path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return await child.ExpandTowardAsync(target);
        }
        return null;
    }

    /// <summary>Open every directory down to <paramref name="target"/> so it can be revealed.
    /// Returns the node for the target when found.</summary>
    public FileNode? ExpandToward(string target)
    {
        if (string.Equals(Path, target, StringComparison.OrdinalIgnoreCase)) return this;
        if (!IsDirectory) return null;
        var prefix = Path.EndsWith('\\') || Path.EndsWith('/') ? Path : Path + System.IO.Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        Load();
        IsExpanded = true;
        foreach (var child in Children)
        {
            if (child.ExpandToward(target) is { } found) return found;
        }
        return null;
    }

    /// <summary>Nodes that are loaded, depth first (for dirty markers and lookups).</summary>
    public IEnumerable<FileNode> LoadedDescendants()
    {
        foreach (var child in Children)
        {
            if (child.IsPlaceholder) continue;
            yield return child;
            foreach (var nested in child.LoadedDescendants()) yield return nested;
        }
    }

    private static int NaturalCompare(string a, string b)
    {
        if (OperatingSystem.IsWindows())
        {
            try { return StrCmpLogicalW(a, b); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
        return StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string x, string y);

    public override string ToString() => Name;
}
