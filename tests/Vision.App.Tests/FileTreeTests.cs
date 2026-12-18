using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Model.Code;

namespace Vision.App.Tests;

/// <summary>Code mode: the project root and the folders on the way to a restored file are read off the UI thread, and a newer
/// read wins over one still in flight (Vision for macOS dd6038a).</summary>
public sealed class FileTreeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-tree-{Guid.NewGuid():N}");

    public FileTreeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Project()
    {
        var root = Path.Combine(_dir, "project");
        Directory.CreateDirectory(Path.Combine(root, "src", "deep"));
        File.WriteAllText(Path.Combine(root, "file10.txt"), "ten");
        File.WriteAllText(Path.Combine(root, "file2.txt"), "two");
        File.WriteAllText(Path.Combine(root, "src", "deep", "Program.cs"), "class P { }");
        return root;
    }

    [Fact]
    public void FileNodeLoadsOffTheUiThread() => UiThread.Run(async () =>
    {
        var root = new FileNode(Project(), isDirectory: true);
        var uiThread = Environment.CurrentManagedThreadId;
        var load = root.LoadAsync();
        // Until the read lands, the folder keeps its placeholder (what gives it its expander arrow).
        Assert.True(Assert.Single(root.Children).IsPlaceholder);
        await load;
        Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
        // Folders first, then Explorer's natural order.
        Assert.Equal(["src", "file2.txt", "file10.txt"], root.Children.Select(c => c.Name));
        Assert.Same(load, root.LoadAsync()); // read once
    });

    [Fact]
    public void ANewerReadWinsOverOneStillInFlight() => UiThread.Run(async () =>
    {
        var path = Project();
        var root = new FileNode(path, isDirectory: true);
        await root.LoadAsync();
        var first = root.LoadAsync(force: true);
        File.WriteAllText(Path.Combine(path, "added.md"), "new");
        var second = root.LoadAsync(force: true);
        // The first read ends once the newer one has landed: either way, what is shown is the newer read.
        await first;
        Assert.Contains(root.Children, c => c.Name == "added.md");
        await second;
        Assert.Equal(["src", "added.md", "file2.txt", "file10.txt"], root.Children.Select(c => c.Name));
    });

    [Fact]
    public void ExpandingTowardAFileReadsEachFolderOnTheWay() => UiThread.Run(async () =>
    {
        var path = Project();
        var root = new FileNode(path, isDirectory: true);
        var target = Path.Combine(path, "src", "deep", "Program.cs");
        var found = await root.ExpandTowardAsync(target);
        Assert.NotNull(found);
        Assert.Equal(target, found!.Path);
        Assert.True(root.IsExpanded);
        var src = root.Children.Single(c => c.Name == "src");
        Assert.True(src.IsExpanded);
        Assert.True(src.Children.Single(c => c.Name == "deep").IsExpanded);
        Assert.Null(await root.ExpandTowardAsync(Path.Combine(_dir, "elsewhere.txt")));
    });

    [Fact]
    public void AProjectOpensWithItsRootReadOffTheUiThread() => UiThread.Run(async () =>
    {
        var path = Project();
        var code = new CodeWorkspace(new AppConfig(Path.Combine(_dir, "settings.json")), Dispatcher.CurrentDispatcher);
        code.Open(path);
        var tree = code.Tree!;
        Assert.True(tree.IsExpanded);
        await tree.LoadAsync();
        Assert.Equal(["src", "file2.txt", "file10.txt"], tree.Children.Select(c => c.Name));
        File.WriteAllText(Path.Combine(path, "later.md"), "x");
        await code.RefreshTreeAsync();
        Assert.Contains(tree.Children, c => c.Name == "later.md");
        code.Close();
    });
}
