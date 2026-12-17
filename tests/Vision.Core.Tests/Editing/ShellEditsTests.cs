namespace Vision.Core.Tests;

/// <summary>The files a shell command changes, read from its command line: bash as Vision for macOS reads it (ported from
/// ChatMetaTests.swift), and the Windows shells the agent uses by default.</summary>
public sealed class ShellEditsTests
{
    private const string Repo = @"C:\repo";

    private static FileEdit Edit(string path, FileEditOperation op) => new(path, op);

    private static IReadOnlyList<FileEdit> Bash(string command, string? folder = Repo) => ShellEdits.For(command, folder, ShellKind.Bash);

    private static IReadOnlyList<FileEdit> PowerShell(string command) => ShellEdits.For(command, Repo, ShellKind.PowerShell);

    private static IReadOnlyList<FileEdit> Cmd(string command) => ShellEdits.For(command, Repo, ShellKind.Cmd);

    // MARK: bash

    [Fact]
    public void ShellCommandsThatChangeFiles()
    {
        var edits = Bash("""cd src && rm -f old.swift "My File.txt" && mv a.txt b.txt; echo hi > out.log 2>/dev/null; sed -i '' 's/x/y/' conf.ini | tee -a notes.md""");
        Assert.Equal([@"C:\repo\src\old.swift", @"C:\repo\src\My File.txt", @"C:\repo\src\a.txt", @"C:\repo\src\b.txt",
                      @"C:\repo\src\out.log", @"C:\repo\src\conf.ini", @"C:\repo\src\notes.md"], edits.Select(e => e.Path));
        Assert.Equal([FileEditOperation.Deleted, FileEditOperation.Deleted, FileEditOperation.Deleted, FileEditOperation.Created,
                      FileEditOperation.Modified, FileEditOperation.Modified, FileEditOperation.Modified], edits.Select(e => e.Operation));
    }

    [Fact]
    public void ThePosixReadingIsTheMacs()
    {
        var edits = Bash("cd src && rm old.swift && echo hi > out.log", "/repo");
        Assert.Equal([Edit("/repo/src/old.swift", FileEditOperation.Deleted), Edit("/repo/src/out.log", FileEditOperation.Modified)], edits);
    }

    [Fact]
    public void ShellCommandsThatOnlyReadChangeNothing()
    {
        Assert.Empty(Bash("ls -la && cat a.txt | grep x 2>&1 && git status > /dev/null"));
        Assert.Empty(Bash("rm *.o $TMP/x")); // globs and variables: unknown
        Assert.Empty(Bash("sed 's/a/b/' file.txt")); // not in place
        Assert.Empty(Bash("echo 'rm a.txt'"));
    }

    [Fact]
    public void HeredocBodiesAndCommentsAreNotCommands()
    {
        var command = "cat > notes.md <<'EOF'\nrm the old section\ncd somewhere else\nEOF\ncat <<-END | tee log.txt\n\ttouch nothing\n\tEND\ntouch real.txt # rm not-this.txt";
        Assert.Equal([Edit(@"C:\repo\notes.md", FileEditOperation.Modified), Edit(@"C:\repo\log.txt", FileEditOperation.Modified),
                      Edit(@"C:\repo\real.txt", FileEditOperation.Created)], Bash(command));
        // The same with Windows line ends.
        Assert.Equal(3, Bash(command.Replace("\n", "\r\n")).Count);
    }

    [Fact]
    public void CopyWithLongOptionsStillNamesTheFile()
    {
        Assert.Equal([Edit(@"C:\repo\b.txt", FileEditOperation.Created)], Bash("cp --preserve=mode a.txt b.txt"));
        Assert.Empty(Bash("cp --recursive src dst"));
        Assert.Empty(Bash("cp -r src dst"));
    }

    [Fact]
    public void GitRmAndTouch()
    {
        Assert.Equal([Edit(@"C:\repo\gone.txt", FileEditOperation.Deleted), Edit("/tmp/new.txt", FileEditOperation.Created)],
            Bash("git rm -q gone.txt && touch /tmp/new.txt"));
    }

    [Fact]
    public void GitBashAndWslWriteDrivesAsFolders()
    {
        Assert.Equal([Edit(@"D:\work\a.txt", FileEditOperation.Deleted), Edit(@"C:\Users\me\b.txt", FileEditOperation.Created)],
            Bash("rm /d/work/a.txt && touch /mnt/c/Users/me/b.txt"));
        Assert.Equal([Edit(@"D:\w\x.cs", FileEditOperation.Modified)], Bash("cd /d/w && echo hi >> x.cs"));
    }

    [Fact]
    public void ARepeatedPathKeepsItsLastOperation()
    {
        Assert.Equal([Edit(@"C:\repo\a.txt", FileEditOperation.Deleted)], Bash("touch a.txt && rm a.txt"));
        // A destination written as a folder takes the source's name.
        Assert.Equal([Edit(@"C:\repo\a.txt", FileEditOperation.Deleted), Edit(@"C:\repo\dir\a.txt", FileEditOperation.Created)],
            Bash("mv a.txt dir/"));
    }

    // MARK: PowerShell

    [Fact]
    public void PowerShellCommandsThatChangeFiles()
    {
        Assert.Equal([
            Edit(@"C:\repo\build", FileEditOperation.Deleted),
            Edit(@"C:\repo\a.txt", FileEditOperation.Deleted),
            Edit(@"C:\repo\b.txt", FileEditOperation.Created),
            Edit(@"C:\repo\out.txt", FileEditOperation.Modified),
            Edit(@"C:\repo\log.txt", FileEditOperation.Modified),
        ], PowerShell("Remove-Item -Recurse -Force build; Move-Item a.txt b.txt; Set-Content -Path out.txt -Value 'rm x'; 'hi' > log.txt 2>$null"));
    }

    [Fact]
    public void AHereStringIsDataNotCommands()
    {
        Assert.Equal([Edit(@"C:\repo\notes.md", FileEditOperation.Modified)], PowerShell("@'\nRemove-Item x\n'@ | Set-Content notes.md"));
        Assert.Equal([Edit(@"C:\repo\notes.md", FileEditOperation.Modified)], PowerShell("@\"\r\nRemove-Item $x\r\n\"@ | Out-File notes.md"));
    }

    [Fact]
    public void FoldersCopiedWholeNameNoFileAndRenamesStayInTheirFolder()
    {
        Assert.Empty(PowerShell("Copy-Item -Recurse src dst"));
        Assert.Equal([Edit(@"C:\repo\dst\a.txt", FileEditOperation.Created)], PowerShell(@"Copy-Item src\a.txt -Destination dst\"));
        Assert.Equal([Edit(@"C:\repo\src\a.txt", FileEditOperation.Deleted), Edit(@"C:\repo\src\b.txt", FileEditOperation.Created)],
            PowerShell(@"Rename-Item src\a.txt b.txt"));
        Assert.Equal([Edit(@"C:\repo\src\a.txt", FileEditOperation.Deleted), Edit(@"C:\repo\src\b.txt", FileEditOperation.Created)],
            PowerShell(@"ren -Path src/a.txt -NewName b.txt"));
    }

    [Fact]
    public void WhatOnlyReadsOrNamesNothingCertainChangesNothing()
    {
        Assert.Empty(PowerShell("Get-ChildItem | Out-Null"));
        Assert.Empty(PowerShell(@"Remove-Item $env:TEMP\x"));
        Assert.Empty(PowerShell("Remove-Item *.log"));
        Assert.Empty(PowerShell("Get-Content a.txt > $null"));
        Assert.Empty(PowerShell("dir > nul"));
        Assert.Empty(PowerShell("# Remove-Item a.txt"));
        Assert.Empty(PowerShell("<# Remove-Item a.txt #> Get-Date"));
        Assert.Empty(PowerShell("Write-Output 'Remove-Item a.txt'"));
        Assert.Empty(PowerShell("New-Item -ItemType Directory logs"));
        Assert.Empty(PowerShell("mkdir logs"));
    }

    [Fact]
    public void BackslashesAreSeparatorsNotEscapes()
    {
        Assert.Equal([Edit(@"C:\work\old.txt", FileEditOperation.Deleted)], PowerShell(@"Remove-Item C:\work\old.txt"));
        Assert.Equal([Edit(@"C:\Program Files\x\a.ini", FileEditOperation.Modified)],
            PowerShell(@"Add-Content ""C:\Program Files\x\a.ini"" 'k=v'"));
    }

    [Fact]
    public void ParametersAreReadTheWayPowerShellBindsThem()
    {
        // A unique prefix names a parameter; -Name:value works; a list is one argument.
        Assert.Equal([Edit(@"C:\repo\a.txt", FileEditOperation.Deleted), Edit(@"C:\repo\b.txt", FileEditOperation.Deleted)],
            PowerShell("rm -r -fo a.txt, b.txt"));
        Assert.Equal([Edit(@"C:\repo\c.txt", FileEditOperation.Deleted)], PowerShell("Remove-Item -LiteralPath:c.txt -ErrorAction SilentlyContinue"));
        // Values of parameters that aren't paths are never read as paths.
        Assert.Equal([Edit(@"C:\repo\out.csv", FileEditOperation.Modified)],
            PowerShell("Get-Process | Export-Csv -Delimiter ';' -NoTypeInformation out.csv"));
        Assert.Equal([Edit(@"C:\repo\x.txt", FileEditOperation.Modified)], PowerShell("Set-Content -Encoding utf8 -Value 'a' x.txt"));
        Assert.Equal([Edit(@"C:\repo\notes\todo.md", FileEditOperation.Created)], PowerShell("New-Item -Path notes -Name todo.md -ItemType File -Force"));
        Assert.Equal([Edit(@"C:\repo\run.log", FileEditOperation.Modified)], PowerShell("dotnet build *> run.log"));
        Assert.Equal([Edit(@"C:\repo\t.txt", FileEditOperation.Modified)], PowerShell("'x' | Tee-Object -FilePath t.txt"));
    }

    [Fact]
    public void CommonParameterAliasesTakeTheirValuesAndWhatIfChangesNothing()
    {
        // `-ea SilentlyContinue` is -ErrorAction's value, not a file to delete.
        Assert.Equal([Edit(@"C:\repo\old.txt", FileEditOperation.Deleted)], PowerShell("Remove-Item -ea SilentlyContinue old.txt"));
        Assert.Equal([Edit(@"C:\repo\log.txt", FileEditOperation.Modified)], PowerShell("Add-Content -ev err -wa 0 log.txt 'x'"));
        Assert.Empty(PowerShell("Remove-Item build -Recurse -WhatIf"));
        Assert.Empty(PowerShell("Move-Item a.txt b.txt -wi"));
        Assert.Equal([Edit(@"C:\repo\c.txt", FileEditOperation.Deleted)], PowerShell("Remove-Item c.txt -WhatIf:$false"));
    }

    [Fact]
    public void BlocksAndTheFolderTheyRunIn()
    {
        Assert.Equal([Edit(@"C:\repo\app\a.txt", FileEditOperation.Deleted)],
            PowerShell("Set-Location app; if (Test-Path a.txt) { Remove-Item a.txt }"));
        Assert.Equal([Edit(@"C:\repo\b\c.txt", FileEditOperation.Created)], PowerShell("Push-Location b; ni c.txt"));
        Assert.Equal([Edit(@"C:\repo\x.txt", FileEditOperation.Deleted), Edit(@"C:\repo\y.txt", FileEditOperation.Created)],
            PowerShell("& git mv x.txt y.txt"));
    }

    // MARK: cmd

    [Fact]
    public void CmdCommandsThatChangeFiles()
    {
        Assert.Equal([
            Edit(@"C:\repo\a.txt", FileEditOperation.Deleted),
            Edit(@"C:\repo\b.txt", FileEditOperation.Deleted),
            Edit(@"C:\repo\c.txt", FileEditOperation.Created),
            Edit(@"C:\repo\d.txt", FileEditOperation.Modified),
        ], Cmd("del /q a.txt && ren b.txt c.txt & echo x > d.txt 2>nul"));
    }

    [Fact]
    public void CmdReadsItsOwnQuotesEscapesAndComments()
    {
        Assert.Equal([Edit(@"C:\repo\sub\new.txt", FileEditOperation.Created)], Cmd("cd /d sub & copy /y \"old file.txt\" new.txt"));
        Assert.Empty(Cmd("rem del a.txt"));
        Assert.Empty(Cmd(":: del a.txt"));
        Assert.Empty(Cmd("echo del a.txt ^> b.txt"));
        Assert.Empty(Cmd("del %TEMP%\\x.txt"));
        Assert.Empty(Cmd("type a.txt > nul"));
        Assert.Empty(Cmd("xcopy /s src dst"));
        Assert.Equal([Edit(@"C:\repo\it's.txt", FileEditOperation.Modified)], Cmd("type nul > it's.txt"));
        Assert.Equal([Edit(@"C:\repo\a.txt", FileEditOperation.Deleted)], Cmd("if exist a.txt (del a.txt) else (echo none)"));
    }
}
