namespace Vision.Core.Tests;

/// <summary>The files a shell command evidently writes, moves or deletes (Vision for macOS's FileEdits.shellEdits), read the way
/// bash, PowerShell and cmd read a line — so the turn keeps them just before the command runs, in a git repository or not.</summary>
public sealed class ShellTargetsTests : IDisposable
{
    private readonly TempDirectory _work = new("vision-shell-targets");

    public void Dispose() => _work.Dispose();

    private string In(params string[] parts) => Path.GetFullPath(Path.Combine([_work.Path, .. parts]));

    private IReadOnlyList<string> Of(string command, ShellKind kind = ShellKind.Bash) => ShellTargets.Of(command, kind, _work.Path);

    [Fact]
    public void BashCommandsNameTheFilesTheyChange()
    {
        Assert.Equal([In("old.txt"), In("out.log")], Of("rm old.txt && echo hi > out.log 2> err.log"));
        Assert.Equal([In("src", "a.txt"), In("src", "b.txt")], Of("cd src && mv a.txt b.txt"));
        Assert.Equal([In("x.cs")], Of("sed -i 's/a/b/' x.cs"));
        Assert.Equal([In("notes.md")], Of("perl -pi -e 's/a/b/' notes.md"));
        Assert.Equal([In("my file.txt")], Of("touch 'my file.txt'"));
        Assert.Equal([In("b.txt")], Of("cp a.txt b.txt"));
        Assert.Equal([In("log.txt")], Of("make 2>&1 | tee log.txt"));
        Assert.Equal([In("a.txt")], Of("git rm a.txt"));
        Assert.Equal([In("all.log")], Of("sudo env X=1 cat a b >> all.log"));
    }

    [Fact]
    public void ACopyOrMoveIntoAFolderWritesTheFileOfTheSameNameThere()
    {
        Directory.CreateDirectory(In("dest"));
        Assert.Equal([In("dest", "a.txt")], Of("cp a.txt dest"));
        Assert.Equal([In("a.txt"), In("dest", "a.txt")], Of("mv a.txt dest/"));
    }

    [Fact]
    public void WhatCantBeKnownWithoutRunningTheShellIsLeftOut()
    {
        Assert.Empty(Of("cp -r src dest"));               // a folder copied whole
        Assert.Empty(Of("rm *.tmp; echo $X > $OUT"));      // wildcards and variables
        Assert.Empty(Of("ls -la > /dev/null"));
        Assert.Empty(Of("grep 'rm x' notes.md"));          // a word inside quotes, an argument of a reader
        Assert.Empty(Of("cat a.txt < in.txt"));
        Assert.Empty(Of(""));
    }

    [Fact]
    public void PowerShellsOwnWordsCount()
    {
        const ShellKind ps = ShellKind.PowerShell;
        Assert.Equal([In("old.txt"), In("notes.md")], Of("Remove-Item -Path old.txt -Force; Set-Content -Path notes.md -Value 'hi'", ps));
        Assert.Equal([In("a.txt")], Of("New-Item -ItemType File -Path a.txt", ps));
        Assert.Equal([In("out.txt")], Of("'x' | Out-File -FilePath out.txt -Encoding utf8", ps));
        Assert.Equal([In("b.txt")], Of("Copy-Item a.txt b.txt -Force", ps));
        Assert.Equal([In("a b.txt")], Of("rm \"a b.txt\"", ps));
        Assert.Equal([In("log.txt")], Of("Get-Process | Tee-Object -FilePath log.txt", ps));
        Assert.Empty(Of("Get-ChildItem *> $null", ps));
        Assert.Empty(Of("Copy-Item src dest -Recurse", ps));
    }

    [Fact]
    public void CmdsOwnWordsCount()
    {
        const ShellKind cmd = ShellKind.Cmd;
        Assert.Equal([In("old.txt"), In("out.txt")], Of("del /Q old.txt & echo hi > out.txt 2> nul", cmd));
        Assert.Equal([In("b.txt")], Of("copy /Y a.txt b.txt", cmd));
        Assert.Equal([In("sub", "a.txt"), In("sub", "b.txt")], Of("ren sub/a.txt b.txt", cmd));
        Assert.Empty(Of("type x.txt > nul", cmd));
    }

    [Fact]
    public void EachShellQuotesAndEscapesItsOwnWay()
    {
        var bash = ShellTargets.Segments("echo 'a b' \"c\\\"d\" e\\ f > out", ShellKind.Bash).Single();
        Assert.Equal(["echo", "a b", "c\"d", "e f", ">", "out"], bash.Select(w => w.Text));
        var ps = ShellTargets.Segments("echo 'it''s' \"a`\"b\" C:\\x\\y", ShellKind.PowerShell).Single();
        Assert.Equal(["echo", "it's", "a\"b", "C:\\x\\y"], ps.Select(w => w.Text));
        var cmd = ShellTargets.Segments("echo a^&b \"c d\" C:\\x", ShellKind.Cmd).Single();
        Assert.Equal(["echo", "a&b", "c d", "C:\\x"], cmd.Select(w => w.Text));
    }
}
