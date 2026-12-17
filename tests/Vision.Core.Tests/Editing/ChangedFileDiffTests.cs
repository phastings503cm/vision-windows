namespace Vision.Core.Tests;

/// <summary>Ported from ChatMetaHostTests.swift: a changed file's diff, as git tells it, with a scripted git.</summary>
public sealed class ChangedFileDiffTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-diff");

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task TheDiffReadsWhatGitSays()
    {
        var file = _root.Write("a.txt", "x\n");
        var seen = new List<string>();
        var result = await ChangedFileDiff.LoadAsync(file, (cwd, args, _, _) =>
        {
            seen.Add(string.Join(' ', args));
            return Task.FromResult(args[0] switch
            {
                "rev-parse" => (0, _root.Path),
                "diff" => (0, "diff --git a/a.txt b/a.txt\r\n@@ -1 +1 @@\r\n-old\r\n+x\r\n"),
                _ => (0, ""),
            });
        });
        var lines = Assert.IsType<FileDiffResult.Lines>(result);
        Assert.Equal(["diff --git a/a.txt b/a.txt", "@@ -1 +1 @@", "-old", "+x"], lines.Text);
        Assert.Equal(["rev-parse --show-toplevel", $"diff --no-color HEAD -- {file}"], seen);
    }

    [Fact]
    public async Task OutsideARepositoryItSaysSo()
    {
        var file = _root.Write("a.txt", "x\n");
        var outside = await ChangedFileDiff.LoadAsync(file, (_, _, _, _) => Task.FromResult((128, "fatal: not a git repository")));
        Assert.Equal(ChangedFileDiff.NotInRepository, Assert.IsType<FileDiffResult.Message>(outside).Text);
    }

    [Fact]
    public async Task AnUntrackedFileIsShownWholeAsNew()
    {
        var file = _root.Write("new.txt", "hello\n");
        var result = await ChangedFileDiff.LoadAsync(file, (_, args, _, _) => Task.FromResult(string.Join(' ', args) switch
        {
            "rev-parse --show-toplevel" => (0, _root.Path),
            var a when a.StartsWith("ls-files", StringComparison.Ordinal) => (1, "error: pathspec did not match"),
            var a when a.Contains("--no-index", StringComparison.Ordinal) => (1, "diff --git a/new.txt b/new.txt\nnew file mode 100644\n@@ -0,0 +1 @@\n+hello\n"),
            _ => (0, ""), // the diff against HEAD has nothing: git doesn't know the file
        }));
        Assert.Equal("+hello", Assert.IsType<FileDiffResult.Lines>(result).Text[^1]);
    }

    [Fact]
    public async Task ACommittedChangeHasNoDifference()
    {
        var file = _root.Write("a.txt", "x\n");
        var result = await ChangedFileDiff.LoadAsync(file, (_, _, _, _) => Task.FromResult((0, "")));
        Assert.Equal(ChangedFileDiff.NoDifference, Assert.IsType<FileDiffResult.Message>(result).Text);
    }

    [Fact]
    public async Task ADeletedFileRunsGitFromTheNearestFolderThatIsStillThere()
    {
        var gone = Path.Combine(_root.Path, "gone", "deeper", "a.txt");
        string? ranIn = null;
        await ChangedFileDiff.LoadAsync(gone, (cwd, _, _, _) =>
        {
            ranIn ??= cwd;
            return Task.FromResult((128, "fatal"));
        });
        Assert.Equal(_root.Path, ranIn);
    }

    [Fact]
    public void ALongDiffIsCut()
    {
        var output = string.Join("\n", Enumerable.Range(0, 4_005).Select(i => $"+{i}")) + "\n";
        var lines = ChangedFileDiff.Trimmed(output);
        Assert.Equal(4_001, lines.Count);
        Assert.Equal("… 5 more lines", lines[^1]);
        Assert.Equal("+3999", lines[^2]);
    }
}
