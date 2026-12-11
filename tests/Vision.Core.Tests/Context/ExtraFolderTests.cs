using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Context;

/// <summary>A chat can work in extra folders besides its project (the Mac's "extra folders"): their instruction files load,
/// labelled with the folder's name, and a write inside one counts as a write inside the project.</summary>
public sealed class ExtraFolderTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-extrafolders");

    public void Dispose() => _root.Dispose();

    private string Folder(string name)
    {
        var path = Path.Combine(_root.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void AnExtraFoldersInstructionsAreLoaded()
    {
        var main = Folder("app");
        var other = Folder("shared");
        File.WriteAllText(Path.Combine(main, "AGENTS.md"), "main rules\n");
        File.WriteAllText(Path.Combine(other, "AGENTS.md"), "shared rules\n");

        var context = ProjectContext.Load(main, extraFolders: [other]);

        Assert.Contains(context.Instructions, i => i.Text.Contains("main rules"));
        Assert.Contains(context.Instructions, i => i.Text.Contains("shared rules"));
        // Labelled with the folder's name, so the model knows which project a rule belongs to.
        Assert.Contains(context.Instructions, i => i.Label == "shared: AGENTS.md");
    }

    [Fact]
    public void TheSameFileIsNotLoadedTwice()
    {
        var main = Folder("app");
        File.WriteAllText(Path.Combine(main, "AGENTS.md"), "rules\n");
        var context = ProjectContext.Load(main, extraFolders: [main]);
        Assert.Single(context.Instructions, i => i.Text.Contains("rules"));
    }

    [Fact]
    public void AFolderThatIsNotThereIsSkipped()
    {
        var main = Folder("app");
        var context = ProjectContext.Load(main, extraFolders: [Path.Combine(_root.Path, "gone")]);
        Assert.Empty(context.Instructions.Where(i => i.Scope == InstructionScope.Project));
    }

    [Fact]
    public void AWriteInsideAnExtraFolderIsInsideTheProject()
    {
        var main = Folder("app");
        var other = Folder("shared");
        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, main, [other]);

        Assert.Equal(PermissionVerdict.Proceed, policy.CheckWrite(Path.Combine(other, "notes.md")).Verdict);
        Assert.Equal(PermissionVerdict.Proceed, policy.CheckWrite(Path.Combine(other, "deep", "notes.md")).Verdict);
        Assert.Equal(PermissionVerdict.Ask, policy.CheckWrite(Path.Combine(_root.Path, "elsewhere.md")).Verdict);
    }

    [Fact]
    public void WithoutExtraFoldersTheProjectIsTheProject()
    {
        var main = Folder("app");
        var other = Folder("shared");
        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, main);
        Assert.Equal(PermissionVerdict.Ask, policy.CheckWrite(Path.Combine(other, "notes.md")).Verdict);
    }

    [Fact]
    public void APlanOnlyChatStillAsksInsideAnExtraFolder()
    {
        var main = Folder("app");
        var other = Folder("shared");
        var policy = new PermissionPolicy(PermissionPreset.Plan, main, [other]);
        Assert.Equal(PermissionVerdict.Ask, policy.CheckWrite(Path.Combine(other, "notes.md")).Verdict);
    }
}
