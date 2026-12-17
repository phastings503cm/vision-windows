namespace Vision.Core.Tests.IntegrationTests;

/// <summary>Where the integration tools' files land: a name from the text, a destination in the project that never replaces
/// a file, and the path as the user reads it. Vision for macOS's testSlugsAndDestinations, with Windows paths.</summary>
public sealed class IntegrationFilesTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-integration-files");

    public void Dispose() => _root.Dispose();

    [Fact]
    public void SlugsAndDestinations()
    {
        Assert.Equal("a-red-fox-v2", IntegrationFiles.Slug("  A Red Fox!  (v2) "));
        Assert.Equal("untitled", IntegrationFiles.Slug("???"));
        Assert.Equal("welcome-to-the-game", IntegrationFiles.Slug("Welcome to the game!"));
        Assert.Equal("caf", IntegrationFiles.Slug("Café")); // only ASCII letters and digits
        Assert.Equal(40, IntegrationFiles.Slug(new string('x', 100)).Length);
        Assert.Equal("aaaa", IntegrationFiles.Slug("aaaa bbb", 5)); // no dash left at the end

        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path);
        Directory.CreateDirectory(_root["out"]);
        Assert.Equal("fox.glb", Path.GetFileName(IntegrationFiles.Destination("out", "x", "fox", "glb", policy)));
        Assert.Equal("fox.glb", Path.GetFileName(IntegrationFiles.Destination("out/fox", "x", "n", "glb", policy)));
        Assert.Equal(_root["new/fox.glb"], IntegrationFiles.Destination("new/", "x", "fox", "glb", policy)); // a folder to be made
        Assert.Equal(_root["out/fox.GLB"], IntegrationFiles.Destination("out/fox.GLB", "x", "n", "glb", policy)); // the extension in any case
        Assert.Equal(_root["out/fox.png.glb"], IntegrationFiles.Destination("out/fox.png", "x", "n", "glb", policy));
        Assert.Equal(_root["generated/3d/chest.glb"], IntegrationFiles.Destination(null, "generated/3d", "chest", "glb", policy));
        Assert.Equal(Path.Combine("out", "fox.glb"), IntegrationFiles.Shown(_root["out/fox.glb"], policy));
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "fox.glb");
        Assert.Equal(outside, IntegrationFiles.Shown(outside, policy));
    }

    [Fact]
    public void AnExistingFileIsNeverReplaced()
    {
        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path);
        _root.Write("out/fox.glb", "first");
        Assert.Equal(_root["out/fox-2.glb"], IntegrationFiles.Unused(_root["out/fox.glb"]));
        Assert.Equal(_root["out/fox-2.glb"], IntegrationFiles.Destination("out/fox.glb", "x", "n", "glb", policy));
        _root.Write("out/fox-2.glb", "second");
        Assert.Equal(_root["out/fox-3.glb"], IntegrationFiles.Unused(_root["out/fox.glb"]));

        // A write that finds a file already there leaves it alone and leaves no part file behind.
        Assert.Throws<IOException>(() => IntegrationFiles.Write([1, 2, 3], _root["out/fox.glb"]));
        Assert.Equal("first", File.ReadAllText(_root["out/fox.glb"]));
        Assert.Equal(2, Directory.GetFiles(_root["out"]).Length);

        IntegrationFiles.Write([1, 2, 3], _root["deep/er/model.glb"]);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(_root["deep/er/model.glb"]));
        Assert.Single(Directory.GetFiles(_root["deep/er"]));
    }
}
