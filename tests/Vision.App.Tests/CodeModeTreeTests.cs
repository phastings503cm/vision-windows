using System.Collections.Specialized;
using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Model.Code;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from CodeModeTreeTests.swift (Vision for macOS 0.22) and the disk-change review fixes: a listing that didn't
/// change leaves the tree alone, open folders stay open, noise is judged inside the project, another project's changes don't
/// refresh this tree, open files are read again off the UI thread, and a reopened project's other tabs join in their order.</summary>
public sealed class CodeModeTreeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-code-tree-{Guid.NewGuid():N}");

    public CodeModeTreeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Project(string name = "project")
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.Combine(root, "src", "deep"));
        File.WriteAllText(Path.Combine(root, "file10.txt"), "ten");
        File.WriteAllText(Path.Combine(root, "file2.txt"), "two");
        File.WriteAllText(Path.Combine(root, "src", "Program.cs"), "class P { }");
        return root;
    }

    private CodeWorkspace Workspace(AppConfig? config = null) =>
        new(config ?? new AppConfig(Path.Combine(_dir, "settings.json")), Dispatcher.CurrentDispatcher);

    [Fact]
    public void ListingIsFilteredAndInExplorerOrder()
    {
        var path = Project();
        Directory.CreateDirectory(Path.Combine(path, "node_modules", "react"));
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        File.WriteAllText(Path.Combine(path, "Thumbs.db"), "");
        File.WriteAllText(Path.Combine(path, "file1.txt"), "one");

        var names = FileNode.ReadEntries(path).Select(e => e.Name).ToList();

        // Folders first, then the files in natural order (file2 before file10); clutter and ignored folders left out.
        Assert.Equal(["src", "file1.txt", "file2.txt", "file10.txt"], names);
    }

    [Fact]
    public void AnUnchangedListingKeepsTheSameChildren() => UiThread.Run(async () =>
    {
        var root = new FileNode(Project(), isDirectory: true);
        await root.LoadAsync();
        var before = root.Children.ToList();
        var changes = 0;
        NotifyCollectionChangedEventHandler count = (_, _) => changes++;
        root.Children.CollectionChanged += count;

        await root.LoadAsync(force: true);

        Assert.Equal(0, changes);
        Assert.Equal(before, root.Children); // the very same nodes
        root.Children.CollectionChanged -= count;
    });

    [Fact]
    public void ANewFileAppearsAndKeepsExpandedFolders() => UiThread.Run(async () =>
    {
        var path = Project();
        var root = new FileNode(path, isDirectory: true);
        await root.LoadAsync();
        var src = root.Children.Single(c => c.Name == "src");
        src.IsExpanded = true;
        await src.LoadAsync();
        File.WriteAllText(Path.Combine(path, "src", "Added.cs"), "// new");

        await root.LoadAsync(force: true);

        Assert.Same(src, root.Children.Single(c => c.Name == "src"));
        Assert.True(src.IsExpanded);
        Assert.Contains(src.Children, c => c.Name == "Added.cs"); // the open folder was read again
    });

    [Fact]
    public void NoiseIsJudgedByPathComponent()
    {
        Assert.True(FileFilter.IsNoise(@"C:\p\.git\objects\x"));
        Assert.True(FileFilter.IsNoise(@"web\node_modules\react\index.js"));
        Assert.True(FileFilter.IsNoise(@"src\Thumbs.db"));
        Assert.True(FileFilter.IsNoise(@"src\obj\Debug\x.dll"));
        Assert.False(FileFilter.IsNoise(@"src\build.cs")); // a file merely named like a folder is fine
        Assert.False(FileFilter.IsNoise(@"src\App\main.cs"));
        Assert.False(FileFilter.IsNoise(@"distribution\notes.md"));
    }

    [Fact]
    public void OnlyThisProjectsChangesCount()
    {
        var root = @"C:\work\build\app"; // a project that itself lives under a folder named "build"
        var (everything, interesting) = CodeWorkspace.ThisProjectsChanges(root,
        [
            @"C:\work\build\app\src\main.cs",
            @"C:\work\build\app\node_modules\x\index.js",
            @"C:\work\other\src\main.cs",
            @"C:\work\build\application\readme.md",
        ]);
        Assert.False(everything);
        Assert.Equal([@"C:\work\build\app\src\main.cs"], interesting);

        Assert.True(CodeWorkspace.ThisProjectsChanges(root, [@"C:\work\build\app\"]).Everything); // the watcher lost track
    }

    [Fact]
    public void AnotherProjectsChangesDontRefreshThisTree() => UiThread.Run(async () =>
    {
        var path = Project();
        var elsewhere = Project("elsewhere");
        var code = Workspace();
        code.Open(path);
        await code.Tree!.LoadAsync();

        code.ApplyExternalChanges([new FileChange(Path.Combine(elsewhere, "file2.txt"), FileChangeKind.Modified)]);
        Assert.Equal(0, code.TreeRefreshRequests);

        code.ApplyExternalChanges([new FileChange(Path.Combine(path, "file2.txt"), FileChangeKind.Modified)]);
        Assert.Equal(1, code.TreeRefreshRequests);
        code.Close();
    });

    [Fact]
    public void OpenFilesAreReadAgainOffTheUiThread() => UiThread.Run(async () =>
    {
        var path = Project();
        var file = Path.Combine(path, "file2.txt");
        var code = Workspace();
        code.Open(path);
        code.OpenFile(file);
        var buffer = Assert.Single(code.Buffers);

        File.WriteAllText(file, "two, rewritten");
        code.ApplyExternalChanges([new FileChange(file, FileChangeKind.Modified)]);
        await code.DiskCheck;

        Assert.Equal("two, rewritten", buffer.Text);
        Assert.False(buffer.IsDirty);
        code.Close();
    });

    [Fact]
    public void AReopenedProjectOpensItsActiveTabFirstAndTheOthersJoinInOrder() => UiThread.Run(async () =>
    {
        var path = Project();
        string[] files = [Path.Combine(path, "file10.txt"), Path.Combine(path, "file2.txt"), Path.Combine(path, "src", "Program.cs")];
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.SetCodeState(path, new CodeState(files, files[1], Terminal: false, Tree: true, Chat: true, Editor: true));
        var code = Workspace(config);

        code.Open(path);
        Assert.Equal([files[1]], code.Buffers.Select(b => b.Path)); // only the active tab, read at once
        Assert.Equal(files[1], code.ActiveBuffer?.Path);
        // A layout change before the others join (the terminal opening with the project) saves them too, in their places.
        code.ShowTree = false;
        Assert.Equal(files, config.CodeStates[path].Files);

        await code.RestoreOthers;
        Assert.Equal(files, code.Buffers.Select(b => b.Path)); // the rest in their saved order
        Assert.Equal(files[1], code.ActiveBuffer?.Path);
        Assert.True(code.ShowEditor);
        code.Close();
    });
}
