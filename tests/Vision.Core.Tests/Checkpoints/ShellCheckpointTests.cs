using System.Diagnostics;

namespace Vision.Core.Tests;

/// <summary>What a shell command deletes or writes over can be put back where git can't help: outside a repository, and for the
/// files git ignores (.env). The files its command line names are kept just before it runs — in every shell's dialect, with
/// wildcards and whole folders, within limits — and join the turn only when the command changed them.</summary>
public sealed class ShellCheckpointTests : IDisposable
{
    private readonly TempDirectory _data = new("vision-checkpoints");
    private readonly ToolTestContext _tools = new();
    private readonly CheckpointStore _store;
    private readonly TurnRecorder _recorder;

    public ShellCheckpointTests()
    {
        _store = new CheckpointStore(_data["checkpoints"]);
        _recorder = new TurnRecorder(_store, "chat-1", "turn-1", Root, "Tidy up");
    }

    public void Dispose()
    {
        _data.Dispose();
        _tools.Dispose();
    }

    private string Root => _tools.Root.Path;

    private string File_(string name, string text) => Path.GetFullPath(_tools.Root.Write(name, text));

    private ShellCommandLine Line(string command, ShellKind kind = ShellKind.Bash, bool background = false) =>
        new(command, Root, kind, "run_shell_command", background);

    /// <summary>The files the command names, relative to the folder, in order.</summary>
    private string Named(string command, ShellKind kind = ShellKind.Bash) =>
        string.Join(" ", ShellTargets.Of(Line(command, kind)).Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/')).Order(StringComparer.Ordinal));

    /// <summary>Run <paramref name="work"/> as <paramref name="command"/> would have, and end the turn.</summary>
    private TurnCheckpoint? Turn(string command, Action work, ShellKind kind = ShellKind.Bash)
    {
        var before = _recorder.BeforeShell(Root, Line(command, kind));
        work();
        _recorder.AfterShell(before, "run_shell_command");
        return _recorder.Finish();
    }

    private void Rewind(TurnCheckpoint turn) => CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, turn), includeConflicts: false);

    private void Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = "Test";
        start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        using var process = Process.Start(start)!;
        process.WaitForExit(20_000);
        Assert.Equal(0, process.ExitCode);
    }

    private void Repository(string ignored)
    {
        File_(".gitignore", ignored);
        File_("src/app.cs", "class App;\n");
        Git("init", "-q");
        Git("config", "core.autocrlf", "false");
        Git("add", ".");
        Git("commit", "-q", "-m", "start");
    }

    // MARK: Put back

    [Fact]
    public void WhatACommandDeletesAndWritesOverOutsideARepositoryGoesBack()
    {
        var notes = File_("notes.md", "my notes\n");
        var log = File_("run.log", "old log\n");
        var turn = Turn("rm notes.md && ls > run.log && touch made.txt", () =>
        {
            File.Delete(notes);
            File.WriteAllText(log, "new log\n");
            File_("made.txt", "");
        })!;

        Assert.Equal("Files changed (3)", turn.Heading);
        Assert.Equal(CheckpointChange.Deleted, turn.Files.Single(f => f.Path == notes).Change);
        Assert.Equal("run_shell_command", turn.Files.Single(f => f.Path == notes).By);
        Assert.Equal((0, 1), (turn.Files.Single(f => f.Path == notes).Added, turn.Files.Single(f => f.Path == notes).Removed));

        Rewind(turn);
        Assert.Equal("my notes\n", File.ReadAllText(notes));
        Assert.Equal("old log\n", File.ReadAllText(log));
        Assert.False(File.Exists(_tools.Root["made.txt"]));
    }

    [Fact]
    public async Task TheShellToolKeepsTheFilesItsCommandNames()
    {
        var env = File_(".env", "KEY=1\n");
        // (`rm` is a command of every shell the tool runs in but cmd, which is never the default.)
        var result = await new RunShellCommandTool().ExecuteAsync(Args.Json(new { command = "rm .env" }), _tools.Context with { Checkpoint = _recorder }, default);
        Assert.False(File.Exists(env), result.Output);
        Assert.Equal(new FileChange(env, FileChangeKind.Deleted), Assert.Single(result.Files));
        Rewind(_recorder.Finish()!);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
    }

    [Fact]
    public void AFileGitIgnoresGoesBackToo()
    {
        Repository(".env\nbuild/\n");
        var env = File_(".env", "KEY=1\n");
        var turn = Turn("rm .env", () => File.Delete(env))!;
        Assert.Equal(env, Assert.Single(turn.Files).Path);
        Rewind(turn);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
    }

    [Fact]
    public void AFolderDeletedInARepositoryKeepsItsIgnoredFilesButNotBuildOutput()
    {
        Repository(".env\nbuild/\n");
        File_("build/out.dll", "built");
        var env = File_("src/.env", "KEY=1\n");
        var before = _recorder.BeforeShell(Root, Line("rm -rf build src"));
        // Git knows app.cs; build/ is ignored as a whole and never looked at.
        Assert.Equal([env], before!.Named.Keys);
        Directory.Delete(_tools.Root["build"], recursive: true);
        Directory.Delete(_tools.Root["src"], recursive: true);
        _recorder.AfterShell(before, "run_shell_command");
        var turn = _recorder.Finish()!;
        Assert.Equal(2, turn.Files.Count);
        Rewind(turn);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
        Assert.Equal("class App;\n", File.ReadAllText(_tools.Root["src/app.cs"]));
        Assert.False(Directory.Exists(_tools.Root["build"]));
    }

    [Fact]
    public void CleaningOutWhatGitIgnoresKeepsTheFilesIgnoredOneByOne()
    {
        Repository(".env\nbuild/\n");
        File_("build/out.dll", "built");
        var env = File_(".env", "KEY=1\n");
        Assert.Equal([env], ShellTargets.Of(Line("git clean -fdx"), () => GitFiles.Listing(Root)));
        Assert.Empty(ShellTargets.Of(Line("git clean -fd"), () => GitFiles.Listing(Root))); // (git's own listing covers what that deletes)
    }

    [Fact]
    public void AFolderMovedOverAnotherGoesBackWithoutLeavingItsCopyBehind()
    {
        var a = File_("new/a.txt", "new a");
        var b = File_("new/sub/b.txt", "new b");
        var old = File_("site/new/a.txt", "old a");
        var turn = Turn("mv new site", () =>
        {
            // site is there, so new goes into it.
            File.Move(a, old, overwrite: true);
            File_("site/new/sub/b.txt", "new b");
            Directory.Delete(_tools.Root["new"], recursive: true);
        })!;
        Rewind(turn);
        Assert.Equal("new a", File.ReadAllText(a));
        Assert.Equal("new b", File.ReadAllText(b));
        Assert.Equal("old a", File.ReadAllText(old));
        Assert.False(File.Exists(_tools.Root["site/new/sub/b.txt"]));
    }

    [Fact]
    public void ACommandThatChangedNothingItNamesMakesNoRow()
    {
        File_("notes.md", "my notes\n");
        Assert.Null(Turn("rm missing.txt; cp notes.md; sed -i 's/x/y/' notes.md", () => { }));
    }

    [Fact]
    public void TheFileIsKeptAsItWasBeforeTheTurnHoweverOftenItChanges()
    {
        var file = File_("a.txt", "one");
        foreach (var next in new[] { "two", "three" })
        {
            var before = _recorder.BeforeShell(Root, Line($"echo {next} > a.txt"));
            File.WriteAllText(file, next);
            Assert.Equal(FileChangeKind.Modified, Assert.Single(_recorder.AfterShell(before, "run_shell_command")).Kind);
        }
        Rewind(_recorder.Finish()!);
        Assert.Equal("one", File.ReadAllText(file));
    }

    // MARK: What a command only made git see

    /// <summary>Run git's own commands as one shell call, end the turn and rewind it.</summary>
    private TurnCheckpoint? GitTurn(string command, Action work)
    {
        Wait();
        var turn = Turn(command, work);
        if (turn is not null) Rewind(turn);
        return turn;
    }

    [Fact]
    public void TakingFilesOutOfTheIndexMakesNoneOfThemNew()
    {
        Repository(".env\n");
        var readme = File_("my notes.md", "hi\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "more");
        var app = _tools.Root["src/app.cs"];
        Assert.Null(GitTurn("git rm -r -q --cached .", () => Git("rm", "-r", "-q", "--cached", ".")));
        Assert.Equal("hi\n", File.ReadAllText(readme));
        Assert.Equal("class App;\n", File.ReadAllText(app));
    }

    [Fact]
    public void AFileTakenOutOfTheIndexAndChangedGoesBackToWhatItHeld()
    {
        Repository("");
        var app = _tools.Root["src/app.cs"];
        var turn = GitTurn("./untrack.sh", () =>
        {
            Git("rm", "-r", "-q", "--cached", "src");
            File.WriteAllText(app, "class Other;\n");
            File_("src/made.cs", "class Made;\n");
        })!;
        Assert.Equal([CheckpointChange.Modified, CheckpointChange.Created], turn.Files.Select(f => f.Change));
        Assert.Equal("class App;\n", File.ReadAllText(app));
        Assert.False(File.Exists(_tools.Root["src/made.cs"]));
    }

    [Theory]
    [InlineData("echo build/ > .gitignore")]
    [InlineData("git checkout -q old")]
    public void AFileGitNoLongerIgnoresWasThereBefore(string command)
    {
        Repository("build/\n");
        Git("branch", "old");
        File_(".gitignore", ".env.local\nnode_modules/\nbuild/\n");
        Git("commit", "-q", "-a", "-m", "ignore more");
        var env = File_(".env.local", "KEY=1\n");
        var module = File_("node_modules/a/index.js", "x");
        var turn = GitTurn(command, () =>
        {
            if (command.StartsWith("echo", StringComparison.Ordinal)) File_(".gitignore", "build/\n");
            else Git("checkout", "-q", "old");
        });
        Assert.DoesNotContain(turn?.Files ?? [], f => f.Path == env || f.Path == module);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
        Assert.Equal("x", File.ReadAllText(module));
    }

    [Fact]
    public void AnIgnoredFileTheCommandWroteToIsListedButNeverTouched()
    {
        Repository(".env.local\n");
        var env = File_(".env.local", "KEY=1\n");
        File.SetLastWriteTimeUtc(env, DateTime.UtcNow.AddDays(-1));
        var turn = GitTurn("./setup.sh", () =>
        {
            File_(".gitignore", "");
            File.WriteAllText(env, "KEY=2\n"); // nobody kept what it held
        })!;
        Assert.Equal(TurnRecorder.GitCouldntSay, turn.Files.Single(f => f.Path == env).Skipped);
        Assert.Equal("KEY=2\n", File.ReadAllText(env));
        Assert.Equal(".env.local\n", File.ReadAllText(_tools.Root[".gitignore"]));
    }

    /// <summary>A file from last year, outside the project.</summary>
    private string OlderFile(string text)
    {
        var file = Path.GetFullPath(_data.Write("older", text));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddYears(-1));
        return file;
    }

    [Fact]
    public void AFileWrittenAsTheCommandBeganCountsAlsoWhenItsTimeIsTheClocksLastStep()
    {
        Repository(".env.local\n");
        var env = File_(".env.local", "KEY=1\n");
        Wait();
        var before = _recorder.BeforeShell(Root, Line("./setup.sh"))!;
        File_(".gitignore", "");
        File.WriteAllText(env, "KEY=2\n");
        File.SetLastWriteTimeUtc(env, before.TakenAtUtc.AddMilliseconds(-16));
        _recorder.AfterShell(before, "run_shell_command");
        Assert.Equal(TurnRecorder.GitCouldntSay, _recorder.Finish()!.Files.Single(f => f.Path == env).Skipped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProjectWhoseOwnRepositoryIsRemovedKeepsItsFiles(bool added)
    {
        Repository("");
        var lib = File_("vendor/lib.c", "int x;\n");
        Git("init", "-q", "vendor");
        Git("-C", "vendor", "add", ".");
        Git("-C", "vendor", "commit", "-q", "-m", "lib");
        if (added) Git("-c", "advice.addEmbeddedRepo=false", "add", "vendor");
        Wait();
        var turn = Turn("./absorb.sh", () =>
        {
            DeleteFolder("vendor/.git");
            if (added) Git("rm", "-q", "-f", "--cached", "vendor");
        });
        Assert.Null(turn);
        Assert.Equal("int x;\n", File.ReadAllText(lib));
    }

    [Fact]
    public void StartingTheRepositoryAnewMakesNoFileNew()
    {
        Repository("");
        Assert.Null(GitTurn("./restart.sh", () =>
        {
            DeleteFolder(".git");
            Git("init", "-q");
        }));
        Assert.True(File.Exists(_tools.Root["src/app.cs"]));
    }

    [Fact]
    public void AFileReplacedByAnOlderOneIsListedAlsoWhenItsRepositoryIsMadeAnew()
    {
        File_(".gitattributes", "*.md text eol=crlf\n");
        Repository("");
        File_("readme.md", "hi\r\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "readme");
        var app = _tools.Root["src/app.cs"];
        var other = OlderFile("class Template;\n");
        var turn = GitTurn("./restart.sh", () =>
        {
            DeleteFolder(".git");
            File.Copy(other, app, overwrite: true);
            File_(".gitattributes", "* -text\n"); // (git compares readme.md in another way now)
            Git("init", "-q");
            Git("add", ".");
        })!;
        Assert.Equal([".gitattributes", "app.cs"], turn.Files.Select(f => Path.GetFileName(f.Path)));
        Assert.All(turn.Files, f => Assert.Equal(TurnRecorder.GitCouldntSay, f.Skipped));
        Assert.Equal("class Template;\n", File.ReadAllText(app));
    }

    [Fact]
    public void ACommitTakenBackChangesNoFile()
    {
        Repository("");
        var app = File_("src/app.cs", "class App2;\n");
        var made = File_("made.txt", "x\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "second");
        // The index has the first commit's app.cs now, which the file hasn't held since long before the command.
        Assert.Null(GitTurn("git reset -q HEAD~1", () => Git("reset", "-q", "HEAD~1")));
        Assert.Equal("class App2;\n", File.ReadAllText(app));
        Assert.True(File.Exists(made));
    }

    [Fact]
    public void AFileMadeAndStagedByOneCommandIsTheTurns()
    {
        Repository("");
        var turn = GitTurn("./scaffold.sh", () =>
        {
            File_("made.txt", "x\n");
            Git("add", ".");
        })!;
        Assert.Equal(CheckpointChange.Created, Assert.Single(turn.Files).Change);
        Assert.False(File.Exists(_tools.Root["made.txt"]));
    }

    [Fact]
    public void ALinkTakenOutOfTheIndexStaysALink()
    {
        Repository("");
        var link = _tools.Root["link.cs"];
        try
        {
            File.CreateSymbolicLink(link, Path.Combine("src", "app.cs"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to make links.
        }
        Git("-c", "core.symlinks=true", "add", ".");
        Git("commit", "-q", "-m", "link");
        GitTurn("git rm -r -q --cached .", () => Git("rm", "-r", "-q", "--cached", "."));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    /// <summary>Until what is there is older than the command that comes next.</summary>
    private static void Wait() => Thread.Sleep(250);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FilesGitOnlyComparesInAnotherWayStayAsTheyAre(bool inTwoCommands)
    {
        File_(".gitattributes", "*.txt text eol=crlf\n");
        Repository("");
        var file = File_("notes.txt", "one\r\ntwo\r\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "notes"); // git has it with \n alone
        Wait();
        void Attributes() => File_(".gitattributes", "* -text\n");
        if (inTwoCommands)
        {
            var before = _recorder.BeforeShell(Root, Line("echo '* -text' > .gitattributes"));
            Attributes();
            _recorder.AfterShell(before, "run_shell_command");
        }
        var turn = GitTurn("./lines.sh", () =>
        {
            if (!inTwoCommands) Attributes();
            Git("add", "--renormalize", ".");
        })!;
        Assert.Equal(".gitattributes", Path.GetFileName(Assert.Single(turn.Files).Path));
        Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(file));
    }

    [Fact]
    public void AFileGitWasToldNotToLookAtKeepsWhatThePersonPutInIt()
    {
        Repository("");
        var settings = File_("appsettings.json", "shared\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "settings");
        Git("update-index", "--assume-unchanged", "appsettings.json");
        File.WriteAllText(settings, "mine\n");
        Wait();
        // (What is usually done to make a changed .gitignore count: git forgets what it was told.)
        Assert.Null(GitTurn("git rm -r -q --cached . && git add .", () =>
        {
            Git("rm", "-r", "-q", "--cached", ".");
            Git("add", ".");
        }));
        Assert.Equal("mine\n", File.ReadAllText(settings));
    }

    [Fact]
    public void AFileGitWasToldNotToLookAtIsNeverPutBackToTheCommits()
    {
        Repository("");
        var settings = File_("appsettings.json", "shared\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "settings");
        Git("update-index", "--assume-unchanged", "appsettings.json");
        File.WriteAllText(settings, "mine\n");
        // (Nobody kept what the person had in it.)
        var turn = GitTurn("./configure.sh", () =>
        {
            Git("update-index", "--no-assume-unchanged", "appsettings.json");
            File.WriteAllText(settings, "the script's\n");
        })!;
        Assert.Equal(TurnRecorder.GitCouldntSay, Assert.Single(turn.Files).Skipped);
        Assert.Equal("the script's\n", File.ReadAllText(settings));
    }

    [Fact]
    public void WhatThePersonPutInAFileGitWasToldNotToLookAtStaysWhenACommandChecksOutLess()
    {
        File_("docs/guide.md", "guide\n");
        Repository("");
        var settings = File_("appsettings.json", "shared\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "settings");
        Git("update-index", "--skip-worktree", "appsettings.json");
        File.WriteAllText(settings, "mine, not the team's\n");
        // (With only some folders checked out, git looks at such a file after all.)
        Assert.Null(GitTurn("git sparse-checkout set src", () => Git("sparse-checkout", "set", "src")));
        Assert.False(File.Exists(_tools.Root["docs/guide.md"]));
        Assert.Equal("mine, not the team's\n", File.ReadAllText(settings));
    }

    [Fact]
    public void AFileACommandCheckedOutAndChangedGoesBackToTheCommits()
    {
        var guide = File_("docs/guide.md", "guide\n");
        Repository("");
        Git("sparse-checkout", "set", "src");
        Assert.False(File.Exists(guide));
        var turn = GitTurn("./edit-docs.sh", () =>
        {
            Git("sparse-checkout", "disable");
            File.WriteAllText(guide, "the script's\n");
        })!;
        Assert.Equal(guide, Assert.Single(turn.Files).Path);
        Assert.Equal("guide\n", File.ReadAllText(guide));
    }

    [Theory]
    [InlineData("rm -rf win")] // the folder takes its own .gitattributes along
    [InlineData("git config core.eol lf && rm win/run.bat")]
    [InlineData("git config core.eol lf && rm win/run.bat", true)]
    public void ADeletedFileComesBackWithTheLineEndingsItHad(string command, bool inTwoCommands = false)
    {
        var byAttributes = command == "rm -rf win";
        File_("win/.gitattributes", byAttributes ? "* text eol=crlf\n" : "* text\n");
        Repository("");
        if (!byAttributes) Git("config", "core.eol", "crlf");
        var file = File_("win/run.bat", "one\r\ntwo\r\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "script");
        if (inTwoCommands)
        {
            var before = _recorder.BeforeShell(Root, Line("git config core.eol lf"));
            Git("config", "core.eol", "lf");
            _recorder.AfterShell(before, "run_shell_command");
        }
        GitTurn("./tidy.sh", () =>
        {
            if (byAttributes) DeleteFolder("win");
            else
            {
                Git("config", "core.eol", "lf");
                File.Delete(file);
            }
        });
        Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(file));
    }

    /// <summary>What a git before 2.41 makes of it: it only goes by the .gitattributes files on disk.</summary>
    private TurnCheckpoint TurnWithAnOlderGit(Action work)
    {
        Wait();
        var now = _recorder.BeforeShell(Root, Line("./script.sh"))!;
        var before = new ShellSnapshot { Git = now.Git, Head = now.Head, Conversion = now.Conversion! with { AttributeSource = false }, Index = now.Index, Dirty = now.Dirty };
        work();
        _recorder.AfterShell(before, "run_shell_command");
        var turn = _recorder.Finish()!;
        Rewind(turn);
        return turn;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the template brings the project's first
    public void AnOlderGitDoesntWriteAFileOutByTheAttributesOfATemplate(bool hadAttributes)
    {
        if (hadAttributes) File_("win/.gitattributes", "*.bat text eol=crlf\n");
        Repository("");
        var file = File_("win/run.bat", hadAttributes ? "mine\r\n" : "mine\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "script");
        var (script, attributes) = (OlderFile("the template's\n"), Path.GetFullPath(_data.Write("attributes", hadAttributes ? "# none\n" : "*.bat text eol=crlf\n")));
        File.SetLastWriteTimeUtc(attributes, DateTime.UtcNow.AddYears(-1));
        var turn = TurnWithAnOlderGit(() =>
        {
            File.Copy(script, file, overwrite: true); // (keeps the date)
            File.Copy(attributes, _tools.Root["win/.gitattributes"], overwrite: true);
        });
        Assert.Equal(TurnRecorder.GitCouldntSay, turn.Files.Single(f => f.Path == file).Skipped);
        Assert.Equal("the template's\n", File.ReadAllText(file)); // (never "mine" with other line endings)
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the person had just changed them
    public void AnOlderGitStillPutsAFileBackWhenTheAttributesAreAsTheyWere(bool changedBefore)
    {
        File_(".gitattributes", "*.bat text eol=crlf\n");
        Repository("");
        var file = File_("run.bat", "mine\r\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "script");
        // (Another date than git's index has, as in a copied project.)
        if (changedBefore) File_(".gitattributes", "*.bat text eol=crlf\n*.png binary\n");
        else File.SetLastWriteTimeUtc(_tools.Root[".gitattributes"], DateTime.UtcNow.AddDays(-1));
        TurnWithAnOlderGit(() => File.Delete(file));
        Assert.Equal("mine\r\n", File.ReadAllText(file));
    }

    [Fact]
    public void AnOlderGitDoesntTakeAFileForChangedBecauseItsAttributesAre()
    {
        File_(".gitattributes", "*.bat text eol=crlf\n");
        Repository("");
        Git("config", "core.trustctime", "false");
        // (As after a clone: as old as the index, so git compares what it holds.)
        var (file, checkedOut) = (File_("run.bat", "mine\r\n"), new DateTime(2025, 12, 1, 9, 30, 15, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(file, checkedOut);
        Git("add", ".");
        Git("commit", "-q", "-m", "script");
        File.SetLastWriteTimeUtc(_tools.Root[".git/index"], checkedOut);
        var turn = TurnWithAnOlderGit(() => File_(".gitattributes", "* -text\n"));
        Assert.Equal(".gitattributes", Path.GetFileName(Assert.Single(turn.Files).Path));
        Assert.Equal("mine\r\n", File.ReadAllText(file));
    }

    [Fact]
    public void AFilterTurnedOffDoesntPutItsPointerInAFilesPlace()
    {
        // (What Git LFS does: git keeps another text than the one on disk.)
        File_(".gitattributes", "*.bin filter=fake\n");
        Repository("");
        Git("config", "filter.fake.clean", "sed s/picture/pointer/");
        Git("config", "filter.fake.smudge", "sed s/pointer/picture/");
        var file = File_("a.bin", "picture\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "picture");
        GitTurn("./drop-lfs.sh", () =>
        {
            Git("config", "--remove-section", "filter.fake");
            File_(".gitattributes", "");
            File.Delete(file);
        });
        Assert.Equal("picture\n", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // (as in a linked worktree)
    public void ACleanFileReplacedByAnOlderOneGoesBack(bool gitElsewhere)
    {
        Repository("");
        if (gitElsewhere) Git("init", "-q", "--separate-git-dir", Path.Combine(Path.GetFullPath(_data.Path), "git"));
        var app = _tools.Root["src/app.cs"];
        var other = OlderFile("class Other;\n");
        Wait();
        GitTurn("./copy.ps1", () => File.Copy(other, app, overwrite: true)); // (keeps the date, as Copy-Item does)
        Assert.Equal("class App;\n", File.ReadAllText(app));
    }

    [Fact]
    public void AFileAsOldAsTheIndexGoesBackThoughItLooksTheSame()
    {
        // (As after a clone or a checkout: the files and the index are all from one second.)
        var checkedOut = new DateTime(2025, 12, 1, 9, 30, 15, DateTimeKind.Utc);
        Repository("");
        Git("config", "core.trustctime", "false"); // (as good as off on Windows, where git has the time the file was made there)
        var config = File_("config.json", "dev\n");
        var production = File_("config.prd.json", "prd\n");
        foreach (var file in new[] { config, production }) File.SetLastWriteTimeUtc(file, checkedOut);
        Git("add", ".");
        Git("commit", "-q", "-m", "settings");
        File.SetLastWriteTimeUtc(_tools.Root[".git/index"], checkedOut);
        var turn = GitTurn("./use-production.sh", () =>
        {
            File.WriteAllText(config, "prd\n");
            File.SetLastWriteTimeUtc(config, checkedOut); // (a copy that keeps the date)
        })!;
        Assert.Equal(config, Assert.Single(turn.Files).Path);
        Assert.Equal("dev\n", File.ReadAllText(config));
    }

    [Fact]
    public void ALinkToAFolderThatGitListsIsntDeletedByEveryCommand()
    {
        Repository("node_modules/\n"); // (which a link by that name isn't, to git)
        File_("out/a.js", "x");
        Git("add", ".");
        Git("commit", "-q", "-m", "out");
        try
        {
            Directory.CreateSymbolicLink(_tools.Root["node_modules"], _tools.Root["out"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to make links.
        }
        Wait();
        var before = _recorder.BeforeShell(Root, Line("./build.sh"));
        var app = File_("src/app.cs", "class Other;\n");
        Assert.Equal(new FileChange(app, FileChangeKind.Modified), Assert.Single(_recorder.AfterShell(before, "run_shell_command")));
    }

    private void DeleteFolder(string name)
    {
        var folder = new DirectoryInfo(_tools.Root[name]);
        foreach (var file in folder.EnumerateFiles("*", SearchOption.AllDirectories)) file.Attributes = FileAttributes.Normal; // (git's objects are read-only)
        folder.Delete(recursive: true);
    }

    [Fact]
    public void AFileMovedFromWhereNobodyKeptItIsntDeleted()
    {
        Repository("/assets/local.env\n"); // ignored there, not where it goes
        var logo = File_("assets/logo.txt", "logo\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "assets");
        var env = File_("assets/local.env", "KEY=1\n");
        Wait();
        var recorder = new TurnRecorder(_store, "chat-1", "turn-2", Root, "Rename it");
        var before = recorder.BeforeShell(Root, Line("./rename.sh"));
        File_("made.txt", "made\n");
        Directory.Move(_tools.Root["assets"], _tools.Root["public"]);
        recorder.AfterShell(before, "run_shell_command");
        Wait();
        // (One the turn made itself may be moved about: it still goes.)
        before = recorder.BeforeShell(Root, Line("./rename.sh"));
        File.Move(_tools.Root["made.txt"], _tools.Root["public/made.txt"]);
        recorder.AfterShell(before, "run_shell_command");
        var turn = recorder.Finish()!;
        Rewind(turn);
        Assert.Equal("logo\n", File.ReadAllText(logo));
        Assert.False(File.Exists(env));
        Assert.Equal(["local.env"], Directory.EnumerateFiles(_tools.Root["public"]).Select(Path.GetFileName));
        Assert.Equal(TurnRecorder.WasElsewhere, turn.Files.Single(f => f.Path == Path.GetFullPath(_tools.Root["public/local.env"])).Skipped);
    }

    // MARK: What git writes out isn't always what was there

    /// <summary>A notebook whose outputs git never sees (nbstripout): it is clean, and git has it without them.</summary>
    private string Notebook()
    {
        File_(".gitattributes", "*.ipynb filter=strip\n");
        Repository("");
        Git("config", "filter.strip.clean", "sed /output/d");
        Git("config", "filter.strip.smudge", "cat");
        var notebook = File_("train.ipynb", "source\noutput: 0.93 after 6 hours\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "notebook");
        return notebook;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other source\noutput: 0.93 after 6 hours\n")]
    [InlineData("source\noutput: none\n")] // (git has the same of it as before)
    public void AFileGitHasOnlyInPartIsListedButNeverPutBackWithoutTheRest(string? now)
    {
        var notebook = Notebook();
        Wait();
        var turn = Turn("./script.sh", () =>
        {
            if (now is null) File.Delete(notebook);
            else File.WriteAllText(notebook, now);
        })!;
        var file = Assert.Single(turn.Changed);
        Assert.Equal((notebook, TurnRecorder.GitCouldntSay), (file.Path, file.Skipped));
        Assert.Equal(now is null ? CheckpointChange.Deleted : CheckpointChange.Modified, file.Change);
        var plan = CheckpointRewind.Plan(_store, turn);
        Assert.Contains("1 can't be rewound", CheckpointRewind.Confirmation(plan, Root));
        Assert.Equal([notebook], CheckpointRewind.Apply(_store, plan, includeConflicts: true).Left);
        Assert.Equal(now, File.Exists(notebook) ? File.ReadAllText(notebook) : null);
    }

    [Theory]
    [InlineData("#!/bin/bash\necho hi\necho more\n")]
    [InlineData("#!/bin/bash\r\necho hi\r\n")]
    public void AScriptWithLineFeedsKeepsThemWhereGitWouldWriteOthers(string now)
    {
        Repository("");
        Git("config", "core.autocrlf", "true");
        Git("config", "core.safecrlf", "false");
        var script = File_("run.sh", "#!/bin/bash\necho hi\n"); // (committed as it was made: git never wrote it out)
        Git("add", ".");
        Git("commit", "-q", "-m", "script");
        GitTurn("./script.sh", () => File.WriteAllText(script, now));
        Assert.Equal("#!/bin/bash\necho hi\n", File.ReadAllText(script));
    }

    [Fact]
    public void FilesACommandGaveOtherLineEndingsGoBack()
    {
        File_(".gitattributes", "*.js text eol=crlf\n");
        Repository("");
        var files = new[] { "a.js", "b.js", "c.js" }.Select(name => File_(name, "one\r\ntwo\r\n")).ToArray();
        Git("add", ".");
        Git("commit", "-q", "-m", "scripts");
        var turn = GitTurn("npx prettier --write .", () =>
        {
            foreach (var file in files) File.WriteAllText(file, file == files[1] ? "one;\ntwo\n" : "one\ntwo\n"); // (to git only b.js is another)
        })!;
        Assert.Equal(files, turn.Files.Select(f => f.Path));
        Assert.All(files, file => Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("* text=auto eol=lf\n", "false")]
    [InlineData("", "input")] // ("checkout as-is, commit Unix-style")
    public void FilesWithCrLfGoBackWithItWhereGitWouldWriteLineFeeds(string attributes, string autoCrLf)
    {
        File_(".gitattributes", attributes);
        Repository("");
        Git("config", "core.autocrlf", autoCrLf);
        Git("config", "core.safecrlf", "false");
        var files = new[] { "a.cs", "b.cs", "c.cs" }.Select(name => File_(name, "one\r\n\r\ntwo\r\nlast")).ToArray();
        Git("add", ".");
        Git("commit", "-q", "-m", "made with CRLF");
        var turn = GitTurn("dotnet format", () =>
        {
            File.WriteAllText(files[0], "other\n");
            File.WriteAllText(files[1], "one\n\ntwo\nlast"); // (to git the same)
            File.Delete(files[2]);
        })!;
        Assert.Equal(files, turn.Files.Select(f => f.Path));
        Assert.All(files, file => Assert.Equal("one\r\n\r\ntwo\r\nlast", File.ReadAllText(file)));
    }

    [Fact]
    public void AFileWithSomeOfEachLineEndingComesBackWhenItWasDeleted()
    {
        Repository("");
        Git("config", "core.autocrlf", "true");
        Git("config", "core.safecrlf", "false");
        var foo = File_("Foo.cs", "class Foo\r\n{\r\n    int added;\n}\r\n");
        var kept = File_("Kept.cs", "class Kept\r\n{\r\n    int added;\n}\r\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "mixed");
        var bar = _tools.Root["Bar.cs"];
        var turn = GitTurn("python rename_class.py", () =>
        {
            File.WriteAllText(bar, "class Bar\r\n{\r\n    int added;\n}\r\n");
            File.Delete(foo);
            File.WriteAllText(kept, "class Kept { }\n");
        })!;
        Assert.Equal("class Foo\n{\n    int added;\n}\n", File.ReadAllText(foo).ReplaceLineEndings("\n"));
        Assert.False(File.Exists(bar));
        // One that is still there is left alone: nobody can say which of its lines had what.
        Assert.Equal(TurnRecorder.GitCouldntSay, turn.Files.Single(f => f.Path == kept).Skipped);
        Assert.Equal("class Kept { }\n", File.ReadAllText(kept));
    }

    [Fact]
    public void WhatAFileThatCantBePutBackBecameIsNotRemoved()
    {
        var notebook = Notebook();
        Wait();
        var (renamed, log) = (_tools.Root["final.ipynb"], _tools.Root["rename.log"]);
        var turn = Turn("python rename.py", () =>
        {
            File.WriteAllText(renamed, "new source\noutput: 0.93 after 6 hours\n");
            File_("rename.log", "done\n");
            File.Delete(notebook);
        })!;
        var plan = CheckpointRewind.Plan(_store, turn);
        Assert.Equal("1 file it created is removed (rename.log).\n\n2 can't be rewound (final.ipynb, train.ipynb).\n\n1 of them stays deleted (train.ipynb).",
            CheckpointRewind.Confirmation(plan, Root));
        var result = CheckpointRewind.Apply(_store, plan, includeConflicts: true);
        Assert.EndsWith("Left 2 files as they are (final.ipynb, train.ipynb). Still deleted: train.ipynb.", CheckpointRewind.Summary(result, turn.Title, Root));
        Assert.Equal("new source\noutput: 0.93 after 6 hours\n", File.ReadAllText(renamed));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void AFileAFilterLeavesPartOfOutIsntTakenForOneWithOtherLineEndings()
    {
        Notebook();
        var other = File_("other.ipynb", "1\n2\n3\n4\n5\n6\n7\noutput\n"); // (what git leaves out is as long as the lines it keeps are many)
        Git("add", ".");
        Git("commit", "-q", "-m", "other");
        var turn = GitTurn("./script.sh", () => File.WriteAllText(other, "now\n"))!;
        Assert.Equal(TurnRecorder.GitCouldntSay, Assert.Single(turn.Files).Skipped);
        Assert.Equal("now\n", File.ReadAllText(other));
    }

    // MARK: What a command commits itself

    [Fact]
    public void WhatACommandChangesAndCommitsGoesBackToBeforeTheTurnWhenConfirmed()
    {
        Repository("");
        var app = _tools.Root["src/app.cs"];
        var (old, notes) = (File_("old.txt", "old\n"), File_("notes.md", "one\n"));
        Git("add", ".");
        Git("commit", "-q", "-m", "old");
        File.WriteAllText(notes, "not committed yet\n");
        Wait();
        var before = _recorder.BeforeShell(Root, Line("./release.sh"));
        File.WriteAllText(app, "class App2;\n");
        File.WriteAllText(notes, "formatted\n");
        File.Delete(old);
        var made = File_("made.txt", "made\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "release");
        Assert.Equal(4, _recorder.AfterShell(before, "run_shell_command").Count);
        // Another command of the turn changes them again: what the first one committed isn't how they were before the turn.
        var turn = GitTurn("./again.sh", () =>
        {
            File.WriteAllText(app, "class App3;\n");
            File.WriteAllText(made, "more\n");
        })!;
        Assert.Equal(4, turn.Files.Count);
        Assert.Equal(("class App3;\n", "more\n"), (File.ReadAllText(app), File.ReadAllText(made)));
        Assert.Equal("not committed yet\n", File.ReadAllText(notes)); // (which git listed before)
        CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, turn), includeConflicts: true);
        Assert.Equal("class App;\n", File.ReadAllText(app));
        Assert.Equal("old\n", File.ReadAllText(old));
        Assert.False(File.Exists(made));
    }

    [Fact]
    public void WhatIsCommittedWhileACommandRunsGoesBackOnlyWhenConfirmed()
    {
        Repository("");
        var (app, version, coverage) = (_tools.Root["src/app.cs"], _tools.Root["VERSION"], _tools.Root["coverage.txt"]);
        var turn = GitTurn("npm test", () =>
        {
            // (A release the turn before left at work in the background, or the person's own in a terminal.)
            File.WriteAllText(app, "class App2;\n");
            File.WriteAllText(version, "2\n");
            Git("add", ".");
            Git("commit", "-q", "-m", "release");
            File.WriteAllText(coverage, "90 %\n");
        })!;
        Assert.False(File.Exists(coverage));
        Assert.Equal(("class App2;\n", "2\n"), (File.ReadAllText(app), File.ReadAllText(version)));
        Assert.Equal(2, CheckpointRewind.Plan(_store, turn).Conflicts.Count);
        Git("diff", "--exit-code");
    }

    [Theory]
    [InlineData("git merge -q --ff-only theirs")]
    [InlineData("git checkout -q theirs")]
    public void WhatOthersCommittedIsNotTheTurns(string command)
    {
        Repository("");
        var app = _tools.Root["src/app.cs"];
        Git("checkout", "-q", "-b", "mine");
        Git("checkout", "-q", "-b", "theirs");
        File.WriteAllText(app, "class Theirs;\n");
        Git("commit", "-q", "-a", "-m", "theirs");
        Git("checkout", "-q", "mine");
        Thread.Sleep(1100); // (a commit's date is in whole seconds)
        Assert.Null(GitTurn(command, () => Git(command.Split(' ')[1..])));
        Assert.Equal("class Theirs;\n", File.ReadAllText(app));
    }

    /// <summary>A branch with work of the person's, "feature", and one that went on since, "base", which is checked out.</summary>
    private (string App, string Wizard) Branches()
    {
        Repository("");
        var app = _tools.Root["src/app.cs"];
        Git("checkout", "-q", "-b", "base");
        Git("checkout", "-q", "-b", "feature");
        File.WriteAllText(app, "class Mine;\n");
        var wizard = File_("src/wizard.cs", "class Wizard;\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "wizard");
        Git("checkout", "-q", "base");
        File_("other.cs", "class Other;\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "other");
        return (app, wizard);
    }

    [Theory]
    [InlineData("git checkout -q feature && git rebase -q base")] // (makes each commit anew, on top of the one that was there)
    [InlineData("git cherry-pick feature")]
    public void WorkThatWasCommittedBeforeIsNotTheTurnsWhenItsCommitsAreMadeAnew(string command)
    {
        var (app, wizard) = Branches();
        Assert.Null(GitTurn(command, () =>
        {
            foreach (var part in command.Split(" && ")) Git(part.Split(' ')[1..]);
        }));
        Assert.Equal(("class Mine;\n", "class Wizard;\n"), (File.ReadAllText(app), File.ReadAllText(wizard)));
    }

    [Fact]
    public void WorkThatWasThereWhenTheTurnBeganIsNotTheTurnsWhenItIsCommittedOnAnotherBranch()
    {
        var (app, wizard) = Branches();
        Git("checkout", "-q", "feature");
        Wait();
        var before = _recorder.BeforeShell(Root, Line("git checkout -q base"));
        Git("checkout", "-q", "base");
        Assert.Empty(_recorder.AfterShell(before, "run_shell_command"));
        var turn = GitTurn("./squash.sh", () =>
        {
            Git("merge", "-q", "--squash", "feature");
            File_("VERSION", "2\n");
            Git("add", ".");
            Git("commit", "-q", "-m", "wizard");
        })!;
        Assert.Equal("VERSION", Path.GetFileName(Assert.Single(turn.Files).Path));
        Assert.Equal(("class Mine;\n", "class Wizard;\n"), (File.ReadAllText(app), File.ReadAllText(wizard)));
    }

    [Fact]
    public void WhatIsMergedInWhileACommandRunsIsNotTheTurns()
    {
        Repository("");
        var app = _tools.Root["src/app.cs"];
        using var elsewhere = new TempDirectory("vision-worktree");
        var worktree = elsewhere["wizard"];
        Git("worktree", "add", "-q", "-b", "wizard", worktree);
        // (Another chat's work, merged when its turn is over; a pull of a commit just made on the server is the same.)
        Assert.Null(GitTurn("npm test", () =>
        {
            File.WriteAllText(Path.Combine(worktree, "src", "app.cs"), "class Theirs;\n");
            File.WriteAllText(Path.Combine(worktree, "wizard.cs"), "class Wizard;\n");
            Git("-C", worktree, "add", ".");
            Git("-C", worktree, "commit", "-q", "-m", "wizard");
            Git("merge", "-q", "--ff", "--no-edit", "wizard");
        }));
        Assert.Equal("class Theirs;\n", File.ReadAllText(app));
        Assert.True(File.Exists(_tools.Root["wizard.cs"]));
    }

    [Theory]
    [InlineData("git checkout -q feature")]
    [InlineData("git merge -q --no-edit feature")]
    public void WhatACommandDoesToFilesItHadGitBringInGoesBackToWhatGitBroughtIn(string command)
    {
        var (app, wizard) = Branches();
        Git("checkout", "-q", "feature");
        var help = File_("src/help.cs", "class Help;\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "help");
        Git("checkout", "-q", "base");
        var made = _tools.Root["src/made.cs"];
        var turn = GitTurn(command + " && sed -i s/class/struct/ src/wizard.cs && rm src/help.cs && ./format.sh", () =>
        {
            Git(command.Split(' ')[1..]);
            File.WriteAllText(wizard, "struct Wizard;\n");
            File.Delete(help);
            File.WriteAllText(app, "class  Mine;\n");
            File.WriteAllText(made, "class Made;\n");
        })!;
        // Put back as they were on "base", they would undo what the branch brought: its new files would be gone.
        Assert.Equal(4, turn.Files.Count);
        Assert.Equal(("class Mine;\n", "class Wizard;\n"), (File.ReadAllText(app), File.ReadAllText(wizard)));
        Assert.Equal("class Help;\n", File.ReadAllText(help));
        Assert.False(File.Exists(made));
        Git("diff", "--exit-code");
    }

    [Fact]
    public void WhatABackgroundCommandHadGitBringInIsntOneItCreated()
    {
        var (app, wizard) = Branches();
        var log = _tools.Root["serve.log"];
        Wait();
        var before = _recorder.BeforeShell(Root, Line("git checkout -q feature && sed -i s/class/struct/ src/app.cs src/wizard.cs && ./serve.sh > serve.log", background: true))!;
        Git("checkout", "-q", "feature");
        File.WriteAllText(app, "struct Mine;\n");
        File.WriteAllText(wizard, "struct Wizard;\n");
        File.WriteAllText(log, "listening\n");
        Assert.Equal(new FileChange(log, FileChangeKind.Created), Assert.Single(_recorder.AfterBackground(before)));
        // (Git isn't asked about a command that goes on in the background, so nobody can say what they held in between.)
        Rewind(_recorder.Finish()!);
        Assert.Equal(("struct Mine;\n", "struct Wizard;\n"), (File.ReadAllText(app), File.ReadAllText(wizard)));
        Assert.False(File.Exists(log));
    }

    [Theory]
    [InlineData("--hard")]
    [InlineData("--mixed")] // (leaves them as they are)
    public void AfterAResetNobodyCanSayWhatTheFilesOfTheOtherCommitHeld(string mode)
    {
        var (app, wizard) = Branches();
        Git("checkout", "-q", mode == "--hard" ? "base" : "feature");
        var git = _tools.Root[".gitignore"];
        var turn = GitTurn("./again.sh", () =>
        {
            Git("reset", "-q", mode, mode == "--hard" ? "feature" : "HEAD~1");
            foreach (var file in new[] { app, wizard, git }) File.WriteAllText(file, "formatted\n");
        })!;
        Assert.Equal(3, turn.Files.Count);
        Assert.Equal(2, turn.Files.Count(f => f.Skipped == TurnRecorder.GitCouldntSay));
        Assert.Equal(("formatted\n", "formatted\n", ""), (File.ReadAllText(app), File.ReadAllText(wizard), File.ReadAllText(git)));
    }

    [Fact]
    public void ARebaseThatStopsOnAConflictLeavesItsFilesAlone()
    {
        Repository("");
        var (app, gone, both) = (_tools.Root["src/app.cs"], File_("gone.cs", "class Gone;\n"), File_("both.txt", "1\n2\n3\n4\n5\n6\n7\n"));
        Git("add", ".");
        Git("commit", "-q", "-m", "more");
        Git("checkout", "-q", "-b", "theirs");
        File.WriteAllText(app, "class Theirs;\n");
        File.WriteAllText(both, "one\n2\n3\n4\n5\n6\n7\n");
        Git("commit", "-q", "-a", "-m", "theirs");
        Git("checkout", "-q", "-b", "mine", "HEAD~1");
        File.WriteAllText(app, "class Mine;\n");
        File.WriteAllText(both, "1\n2\n3\n4\n5\n6\nseven\n");
        File.Delete(gone);
        Git("commit", "-q", "-a", "-m", "mine");
        var made = _tools.Root["made.txt"];
        var turn = GitTurn("git rebase theirs; echo > made.txt", () =>
        {
            Git("-c", "alias.try=!git rebase -q theirs >/dev/null 2>&1 || true", "try");
            File.WriteAllText(made, "\n");
        })!;
        // Git had checked out "theirs" and was making the changes of "mine" there: neither the turn's, nor as they were before it.
        Assert.Equal(["both.txt", "made.txt", "src/app.cs"], turn.Files.Select(f => Path.GetRelativePath(Root, f.Path).Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.Equal(2, turn.Files.Count(f => f.Skipped == TurnRecorder.GitCouldntSay));
        Assert.Equal("one\n2\n3\n4\n5\n6\nseven\n", File.ReadAllText(both));
        Assert.Contains("<<<<<<<", File.ReadAllText(app));
        Assert.False(File.Exists(gone)); // (which "theirs" still has, but wasn't there before the turn)
        Assert.False(File.Exists(made));
    }

    [Fact]
    public void AFileTakenBackFromTheBranchBeforeIsntChanged()
    {
        var (app, _) = Branches();
        Assert.Null(GitTurn("git checkout -q feature && git checkout -q base -- src/app.cs", () =>
        {
            Git("checkout", "-q", "feature");
            Git("checkout", "-q", "base", "--", "src/app.cs");
        }));
        Assert.Equal("class App;\n", File.ReadAllText(app));
    }

    // MARK: Two chats in one folder

    [Fact]
    public void WhatAnotherChatsToolsWriteWhileACommandRunsIsntTheCommands()
    {
        Repository("");
        var (app, notes) = (_tools.Root["src/app.cs"], File_("notes.md", "one\n"));
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Write the lexer");
        other.BeforeChange(notes, "edit");
        File.WriteAllText(notes, "two\n"); // before the command: git lists it
        var (lexer, reported, held) = (_tools.Root["lexer.cs"], _tools.Root["reported.cs"], _tools.Root["held.cs"]);
        var turn = GitTurn("npm test", () =>
        {
            foreach (var file in new[] { app, notes, lexer })
            {
                other.BeforeChange(file, "edit");
                File.WriteAllText(file, "the other chat's\n");
            }
            // (As Claude Code's own tools are recorded.)
            var call = other.Hold([held], "write_file");
            File.WriteAllText(held, "the other chat's\n");
            other.AfterShell(call, "write_file");
            File.WriteAllText(reported, "the other chat's\n");
            other.Reported(reported, "write_file", created: true);
            File_("coverage.txt", "90 %\n");
        })!;
        Assert.Equal("coverage.txt", Path.GetFileName(Assert.Single(turn.Files).Path));
        Assert.All(new[] { app, notes, lexer, reported, held }, file => Assert.Equal("the other chat's\n", File.ReadAllText(file)));
        Assert.Equal(5, other.Finish()!.Files.Count);
    }

    [Fact]
    public async Task WhatAnotherChatWritesWhileGitIsAskedBeforeACommandIsntTheCommands()
    {
        Repository("");
        var (app, slow) = (_tools.Root["src/app.cs"], File_("z.dat", "z\n"));
        var (asked, wait) = (_tools.Root[".git/asked"], _tools.Root[".git/wait"]);
        // (Git reads z.dat through this, once it has looked at the files before it.)
        Git("config", "filter.slow.clean", "touch .git/asked; while test -e .git/wait; do sleep 0.1; done; cat");
        File_(".gitattributes", "z.dat filter=slow\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "slow");
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Add a line");
        Wait();
        File.SetLastWriteTimeUtc(slow, DateTime.UtcNow.AddMinutes(-1)); // (another date than git knows: it has to read it)
        File.Delete(asked);
        File.WriteAllText(wait, "");
        var listing = Task.Run(() => _recorder.BeforeShell(Root, Line("ls src")));
        for (var i = 0; i < 400 && !File.Exists(asked); i++) await Task.Delay(50);
        Assert.True(File.Exists(asked));
        other.BeforeChange(app, "edit");
        File.AppendAllText(app, "// more\n");
        File.Delete(wait);
        Assert.Empty(_recorder.AfterShell(await listing, "run_shell_command"));
        Assert.Empty(CheckpointRewind.Plan(_store, other.Finish()!).Conflicts);
    }

    [Fact]
    public void WhatACommandHadChangedWhenAnotherChatWroteToTheFileIsStillTheCommands()
    {
        Repository("");
        var (app, notes, made) = (_tools.Root["src/app.cs"], File_("notes.md", "not committed yet\n"), _tools.Root["made.cs"]);
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Add a line");
        Wait();
        var before = _recorder.BeforeShell(Root, Line("npm run format && npm test"));
        foreach (var file in new[] { app, notes, made }) File.WriteAllText(file, "formatted\n");
        foreach (var file in new[] { app, notes })
        {
            other.BeforeChange(file, "edit");
            File.WriteAllText(file, "formatted\nthe other chat's\n");
        }
        other.BeforeChange(made, "edit"); // (and then couldn't write it)
        Assert.Equal(3, _recorder.AfterShell(before, "run_shell_command").Count);

        var (turn, others) = (_recorder.Finish()!, other.Finish()!);
        Assert.Equal(3, CheckpointRewind.Plan(_store, turn).Conflicts.Count);
        Rewind(others);
        Assert.All(new[] { app, notes, made }, file => Assert.Equal("formatted\n", File.ReadAllText(file)));
        CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, turn), includeConflicts: true);
        Assert.Equal(("class App;\n", "not committed yet\n"), (File.ReadAllText(app), File.ReadAllText(notes)));
        Assert.False(File.Exists(made));
    }

    [Fact]
    public void WhatACommandWritesToAFileAfterAnotherChatsEditGoesBackOnlyWhenConfirmed()
    {
        Repository("");
        var (app, made) = (_tools.Root["src/app.cs"], _tools.Root["made.lock"]);
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Add a line");
        Wait();
        var before = _recorder.BeforeShell(Root, Line("npm install left-pad"));
        other.BeforeChange(app, "edit");
        File.WriteAllText(app, "class App;\n// the other chat's\n");
        other.Finish();
        File.WriteAllText(app, "class App;\n// the other chat's\n// installed\n");
        File.SetLastWriteTimeUtc(app, DateTime.UtcNow.AddSeconds(5)); // (some time after the edit)
        File.WriteAllText(made, "left-pad\n");
        Assert.Equal(2, _recorder.AfterShell(before, "run_shell_command").Count);

        // Left out, the rewind would take the install back only in part, and not say so.
        var plan = CheckpointRewind.Plan(_store, _recorder.Finish()!);
        Assert.Equal("1 file it created is removed (made.lock).\n\n1 file changed since this turn (src/app.cs): rewinding it throws those later changes away.",
            CheckpointRewind.Confirmation(plan, Root));
        CheckpointRewind.Apply(_store, plan, includeConflicts: false);
        Assert.EndsWith("installed\n", File.ReadAllText(app));
        CheckpointRewind.Apply(_store, plan, includeConflicts: true);
        Assert.Equal("class App;\n", File.ReadAllText(app));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatTwoChatsCommandsMayBothHaveChangedGoesBackOnlyWhenConfirmed(bool theOthersDidIt)
    {
        Repository("");
        var (app, made) = (_tools.Root["src/app.cs"], _tools.Root["made.cs"]);
        void Change()
        {
            File.WriteAllText(app, "class App2;\n");
            File.WriteAllText(made, "class Made;\n");
        }
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Generate it");
        Wait();
        var before = _recorder.BeforeShell(Root, Line(theOthersDidIt ? "npm test" : "python gen.py && npm test"));
        var brief = other.BeforeShell(Root, theOthersDidIt ? Line("python gen.py") : null); // (null: an MCP server's tool)
        Change();
        Assert.Equal(2, other.AfterShell(brief, "run_shell_command").Count);
        _recorder.AfterShell(before, "run_shell_command");

        // Nothing falls out of either turn, and rewinding the one that was done last asks.
        var (turn, others) = (_recorder.Finish()!, other.Finish()!);
        Assert.Equal(2, CheckpointRewind.Plan(_store, others).Safe.Count);
        var plan = CheckpointRewind.Plan(_store, turn);
        Assert.Equal((0, 2), (plan.Safe.Count, plan.Conflicts.Count));
        Rewind(turn);
        Assert.Equal(("class App2;\n", "class Made;\n"), (File.ReadAllText(app), File.ReadAllText(made)));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("sed -i s/one/uno/ notes.md && npm test", false)]
    public void AFileAnotherChatWroteToAsWellGoesBackOnlyWhenConfirmed(string? command, bool andAgain)
    {
        var (notes, mine) = (File_("notes.md", "one\n"), File_("mine.md", "one\n"));
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Add a line");
        void Write(TurnRecorder turn, string file, string text)
        {
            turn.BeforeChange(file, "edit");
            File.WriteAllText(file, text);
        }
        Write(other, mine, "before\n");
        Write(_recorder, mine, "uno\n");
        var before = command is null ? null : _recorder.BeforeShell(Root, Line(command));
        if (command is null) Write(_recorder, notes, "uno\n");
        else File.WriteAllText(notes, "uno\n");
        Write(other, notes, "uno\ntwo\n");
        if (andAgain) Write(_recorder, notes, "uno!\ntwo\n");
        _recorder.AfterShell(before, "run_shell_command");

        var turn = _recorder.Finish()!;
        Assert.Equal(2, turn.Files.Single(f => f.Path == notes).Added);
        var plan = CheckpointRewind.Plan(_store, turn);
        Assert.Equal(notes, Assert.Single(plan.Conflicts).Path);
        Assert.Equal(mine, Assert.Single(plan.Safe).Path); // (written to by the other chat only before)
        CheckpointRewind.Apply(_store, plan, includeConflicts: false);
        Assert.Contains("two\n", File.ReadAllText(notes));
        CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, turn), includeConflicts: true);
        Assert.Equal(("one\n", "before\n"), (File.ReadAllText(notes), File.ReadAllText(mine)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatAnotherChatsScriptCommitsWhileACommandRunsIsntTheCommands(bool itIsDoneFirst)
    {
        Repository("");
        var app = _tools.Root["src/app.cs"];
        var other = new TurnRecorder(_store, "chat-2", "turn-2", Root, "Release it");
        ShellSnapshot? script = null;
        Assert.Null(GitTurn("npm test", () =>
        {
            script = other.BeforeShell(Root, Line("./release.sh"));
            File.WriteAllText(app, "class App2;\n");
            File_("VERSION", "2\n");
            Git("add", ".");
            Git("commit", "-q", "-m", "release");
            if (itIsDoneFirst) other.AfterShell(script, "run_shell_command");
        }));
        if (!itIsDoneFirst) other.AfterShell(script, "run_shell_command");
        Assert.Equal("class App2;\n", File.ReadAllText(app));
        Assert.True(File.Exists(_tools.Root["VERSION"]));
        // Once it is alone, what a command commits is its own again.
        var turn = new TurnRecorder(_store, "chat-1", "turn-3", Root, "Release it again");
        var before = turn.BeforeShell(Root, Line("./release.sh"));
        File_("VERSION", "3 of more\n");
        Git("commit", "-q", "-a", "-m", "release");
        Assert.Single(turn.AfterShell(before, "run_shell_command"));
    }

    // MARK: Many files

    [Fact]
    public void ManyFilesAreAskedForAtOnce()
    {
        File_(".gitattributes", "*.md filter=log\n");
        Repository("");
        // (A filter's parent is the git that runs it — but on Windows, where the shell can't say.)
        var log = Path.Combine(Path.GetFullPath(_data.Path), "log").Replace('\\', '/');
        Git("config", "filter.log.clean", "cat");
        Git("config", "filter.log.smudge", $"echo $PPID >> '{log}'; cat");
        for (var i = 0; i < 40; i++) File_($"docs/{i} é.md", $"page {i}\n" + new string('\n', i % 3));
        File_("docs/empty.md", "");
        File_("docs/open.md", "no end of line");
        Git("add", ".");
        Git("commit", "-q", "-m", "docs");
        GitTurn("./tidy.sh", () => DeleteFolder("docs"));
        Assert.Equal(42, Directory.GetFiles(_tools.Root["docs"]).Length);
        for (var i = 0; i < 40; i++) Assert.Equal($"page {i}\n" + new string('\n', i % 3), File.ReadAllText(_tools.Root[$"docs/{i} é.md"]));
        Assert.Equal("", File.ReadAllText(_tools.Root["docs/empty.md"]));
        Assert.Equal("no end of line", File.ReadAllText(_tools.Root["docs/open.md"]));
        Assert.Single(File.ReadAllLines(log).Distinct());
    }

    [Fact]
    public void AFileGitCantWriteOutDoesntKeepTheOthersFromGoingBack()
    {
        // (As with an LFS file whose picture isn't there.)
        File_(".gitattributes", "*.bin filter=gone\n");
        Repository("");
        Git("config", "filter.gone.clean", "cat");
        Git("config", "filter.gone.smudge", "false");
        Git("config", "filter.gone.required", "true");
        var names = OperatingSystem.IsWindows() ? new[] { "a.md", "z.md" } : ["a.md", "two\nlines.md", " space.md", "z.md"];
        foreach (var name in names) File_("docs/" + name, name);
        var picture = File_("docs/m.bin", "picture\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "docs");
        var turn = GitTurn("./tidy.sh", () => DeleteFolder("docs"))!;
        Assert.Equal(TurnRecorder.GitCouldntSay, turn.Changed.Single(f => f.Path == picture).Skipped);
        Assert.All(names, name => Assert.Equal(name, File.ReadAllText(_tools.Root["docs/" + name])));
        Assert.False(File.Exists(picture));
    }

    // MARK: Links

    /// <summary>.env is a link to a file several folders share. False on Windows without the right to make links.</summary>
    private bool LinkedEnv(out string env, out string shared)
    {
        (env, shared) = (_tools.Root[".env"], File_("shared/real.env", "KEY=1\n"));
        try
        {
            File.CreateSymbolicLink(env, Path.Combine("shared", "real.env"));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("echo KEY=2 > .env")]
    [InlineData("rm .env")]
    [InlineData("rm .env shared/real.env")]
    [InlineData("mv .env other.env")]
    public void ALinkStaysOneAndTheFileItLeadsToGoesBack(string command)
    {
        if (!LinkedEnv(out var env, out var shared)) return;
        var turn = Turn(command, () =>
        {
            if (command.StartsWith("echo", StringComparison.Ordinal)) File.WriteAllText(env, "KEY=2\n");
            else if (command.StartsWith("mv", StringComparison.Ordinal)) File.Move(env, _tools.Root["other.env"]);
            else File.Delete(env);
            if (command.EndsWith("real.env", StringComparison.Ordinal)) File.Delete(shared);
        })!;
        Rewind(turn);
        Assert.Equal(Path.Combine("shared", "real.env"), new FileInfo(env).LinkTarget);
        Assert.Null(new FileInfo(shared).LinkTarget);
        Assert.Equal("KEY=1\n", File.ReadAllText(shared));
        Assert.Equal([".env", "shared"], new DirectoryInfo(Root).EnumerateFileSystemInfos().Select(f => f.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ALinkGitHasIsNeverPutBackAsAFileThatSaysWhereItLed()
    {
        if (!LinkedEnv(out var env, out _)) return;
        Repository("");
        Git("config", "core.symlinks", "true");
        Git("rm", "-q", "--cached", ".env");
        Git("add", ".env");
        Git("commit", "-q", "--allow-empty", "-m", "link");
        GitTurn("./tidy.sh", () =>
        {
            File.Delete(env);
            File_("made.txt", "x");
        });
        Assert.False(File.Exists(env));
    }

    // MARK: Folders git won't be asked about

    [Fact]
    public void AFolderABackgroundCommandDeletesInARepositoryGoesBack()
    {
        Repository("node_modules/\n");
        for (var i = 0; i <= ShellTargets.MaxFiles; i++) File_($"src/node_modules/{i}.js", "x"); // ignored as a whole: neither kept nor counted
        var held = _recorder.BeforeShell(Root, Line("rm -rf src && serve", background: true));
        Assert.Null(held!.RepoRoot);
        Directory.Delete(_tools.Root["src"], recursive: true);
        var turn = _recorder.Finish()!;
        Assert.Single(turn.Files);
        Rewind(turn);
        Assert.Equal("class App;\n", File.ReadAllText(_tools.Root["src/app.cs"]));
    }

    [Fact]
    public void AFolderDeletedWhereGitListsTooMuchGoesBack()
    {
        Repository("");
        for (var i = 0; i <= GitFiles.MaxDirtyFiles; i++) File_($"new/{i}.txt", "x");
        Rewind(Turn("rm -rf src", () => Directory.Delete(_tools.Root["src"], recursive: true))!);
        Assert.Equal("class App;\n", File.ReadAllText(_tools.Root["src/app.cs"]));
    }

    [Theory]
    [InlineData("libs/tool")]
    [InlineData("libs")]
    public void ADeletedFolderWithARepositoryOfItsOwnGoesBack(string folder)
    {
        Repository("");
        var tool = File_("libs/tool/main.c", "int x;\n");
        Git("init", "-q", "--template=", "libs/tool");
        Rewind(Turn("rm -rf " + folder, () => DeleteFolder(folder))!);
        Assert.Equal("int x;\n", File.ReadAllText(tool));
        Assert.True(File.Exists(_tools.Root["libs/tool/.git/HEAD"]));
    }

    [Fact]
    public void ACommandThatNamesHundredsOfFoldersDoesntWait()
    {
        Repository("node_modules/\n.env\n");
        for (var i = 0; i < 400; i++)
        {
            File_($"node_modules/m{i}/index.js", "x");
            File_($"packages/p{i}/index.js", "x");
        }
        var env = File_("packages/p7/.env", "KEY=1\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "packages");
        var clock = Stopwatch.StartNew();
        var before = _recorder.BeforeShell(Root, Line("rm -rf node_modules/* packages/*"));
        // One listing answers for all of them: a git process or two for each took half a minute.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Equal([env], before!.Named.Keys);
    }

    // MARK: Limits

    [Fact]
    public void AFileTooLargeToKeepIsListedButNotReadOrCopied()
    {
        var path = File_("big.bin", "");
        using (var big = File.OpenWrite(path)) big.SetLength(CheckpointStore.MaxFileBytes + 1);
        var turn = Turn("rm big.bin", () => File.Delete(path))!;
        var file = Assert.Single(turn.Files);
        Assert.StartsWith("too large to keep", file.Skipped);
        Assert.Equal(CheckpointChange.Deleted, file.Change);
        Assert.False(_store.Has(file.Before!));
        Assert.Equal(path, Assert.Single(CheckpointRewind.Plan(_store, turn).Skipped).Path);
    }

    [Fact]
    public void AFolderWithTooMuchInItIsLeftAlone()
    {
        for (var i = 0; i <= ShellTargets.MaxFiles; i++) File_($"many/{i}.txt", "x");
        File_("few/a.txt", "x");
        Assert.Equal("few/a.txt", Named("rm -rf many few"));
        Assert.Equal("", Named("rm many/*.txt"));
        for (var i = 0; i < 3; i++)
            using (var big = File.OpenWrite(File_($"heavy/{i}.bin", ""))) big.SetLength(ShellTargets.MaxBytes / 3 + 1);
        Assert.Equal("", Named("rm -rf heavy"));
    }

    [Theory]
    [InlineData("mv many app")]
    [InlineData("mkdir -p app; mv many/* app/")]
    [InlineData("bash -c 'mv many app'")]
    public void AMoveOfMoreFilesThanAreKeptIsLeftAloneAsAWhole(string command)
    {
        for (var i = 0; i <= ShellTargets.MaxFiles / 2; i++) File_($"many/{i}.txt", "x"); // (each has two names)
        File_("few/a.txt", "x");
        Assert.Equal("", Named(command));
        Assert.Equal("few/a.txt less/a.txt", Named($"{command}; mv few less"));
        // (Nor is a file it moved and then wrote to one it created: it is all there is of it.)
        Assert.Equal("made.txt", Named($"{command} && echo y >> app/0.txt && echo > made.txt"));
        // Some of them put back and the others not would leave half a folder here and half there.
        Assert.Null(Turn("mv many app", () => Directory.Move(_tools.Root["many"], _tools.Root["app"])));
        File.Delete(_tools.Root["app/0.txt"]);
        Assert.Equal(ShellTargets.MaxFiles, Named("mv app many").Split(' ').Length);
    }

    [Fact]
    public void ALinkedFolderIsntFollowed()
    {
        var kept = File_("real/a.txt", "x");
        try
        {
            Directory.CreateSymbolicLink(_tools.Root["link"], _tools.Root["real"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to make links.
        }
        Assert.Equal("", Named("rm -rf link"));
        Assert.Equal(kept, Assert.Single(ShellTargets.Of(Line("rm -rf real"))));
    }

    // MARK: Reading the command line

    [Theory]
    [InlineData("rm *.log", "a.log b.log")]
    [InlineData("rm -rf conf", "conf/app.json conf/sub/x.json")]
    [InlineData("cp new.json conf", "conf/new.json")]
    [InlineData("cp a.log b.log conf", "conf/a.log conf/b.log")]
    [InlineData("cp -r conf copy", "copy/app.json copy/sub/x.json")]
    [InlineData("mv a.log b.log conf/", "a.log b.log conf/a.log conf/b.log")]
    [InlineData("sed -i 's/a/b/' a.log b.log", "a.log b.log s/a/b")]
    [InlineData("cd conf && rm app.json", "conf/app.json")]
    [InlineData("bash -c 'rm a.log'", "a.log")]
    [InlineData("rm $FILE", "")]
    [InlineData("cat a.log > /dev/null 2>&1", "")]
    public void BashNamesTheFilesOnDisk(string command, string expected) => Expect(command, expected, ShellKind.Bash);

    [Theory]
    [InlineData("Remove-Item *.log", "a.log b.log")]
    [InlineData("Remove-Item conf -Recurse -Force", "conf/app.json conf/sub/x.json")]
    [InlineData("Copy-Item new.json conf", "conf/new.json")]
    [InlineData("Copy-Item conf copy -Recurse", "copy/app.json copy/sub/x.json")]
    [InlineData("Move-Item a.log, b.log conf", "a.log b.log conf/a.log conf/b.log")]
    [InlineData("Rename-Item conf old", "conf/app.json conf/sub/x.json old/app.json old/sub/x.json")]
    [InlineData("Set-Content -Path a.log -Value hi", "a.log")]
    [InlineData("cmd /c \"del a.log\"", "a.log")]
    [InlineData("cmd /c rd /s /q conf", "conf/app.json conf/sub/x.json")]
    [InlineData("Remove-Item a.log -WhatIf", "")]
    public void PowerShellNamesTheFilesOnDisk(string command, string expected) => Expect(command, expected, ShellKind.PowerShell);

    [Theory]
    [InlineData("del *.log", "a.log b.log")]
    [InlineData("copy new.json conf", "conf/new.json")]
    [InlineData("powershell -Command \"Remove-Item a.log\"", "a.log")]
    public void CmdNamesTheFilesOnDisk(string command, string expected) => Expect(command, expected, ShellKind.Cmd);

    private void Expect(string command, string expected, ShellKind kind)
    {
        foreach (var name in new[] { "a.log", "b.log", "new.json", "conf/app.json", "conf/sub/x.json" }) File_(name, name);
        Assert.Equal(expected, Named(command, kind));
    }

    [Fact]
    public void AScriptsWorthOfTextIsntReadAsACommandLine() =>
        Assert.Empty(ShellTargets.Of(Line("rm a.log #" + new string('x', ShellTargets.MaxCommandLength))));

    // MARK: In the background

    [Fact]
    public void ABackgroundCommandsFilesAreLookedAtWhenTheTurnEnds()
    {
        var env = File_(".env", "KEY=1\n");
        var held = _recorder.BeforeShell(Root, Line("rm .env && serve > serve.log", background: true));
        Assert.Null(held!.RepoRoot);
        File.Delete(env);
        // It still runs, so nothing has been said to be done — but the turn is over.
        var turn = _recorder.Finish()!;
        Assert.Equal(env, Assert.Single(turn.Changed).Path);
        // What it does afterwards joins the turn, marked as done after its end.
        File_("serve.log", "listening");
        _recorder.AfterBackground(held);
        var log = _store.Load("chat-1", "turn-1")!.Changed.Single(f => f.Path.EndsWith("serve.log", StringComparison.Ordinal));
        Assert.True(log.IsLate);
        Assert.Null(log.Before);
        Rewind(turn);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
    }

    [Fact]
    public void WhatABackgroundCommandDoesLaterLeavesTheTurnRewound()
    {
        var log = File_("out.log", "old\n");
        var env = File_(".env", "KEY=1\n");
        var held = _recorder.BeforeShell(Root, Line("rm .env; tool > out.log", background: true))!;
        File.Delete(env);
        Rewind(_recorder.Finish()!);
        Assert.True(_store.Load("chat-1", "turn-1")!.IsRewound);
        File.WriteAllText(log, "new\n");
        _recorder.AfterBackground(held);
        var turn = _store.Load("chat-1", "turn-1")!;
        Assert.True(turn.IsRewound);
        Assert.Equal([env, log], turn.Files.Select(f => f.Path));
        Assert.True(turn.Files[1].IsLate);
    }

    [Fact]
    public void WhatJoinedATurnWhileThePersonDecidedStaysInItsRecord()
    {
        var log = File_("out.log", "old\n");
        var env = File_(".env", "KEY=1\n");
        var held = _recorder.BeforeShell(Root, Line("rm .env; tool > out.log", background: true))!;
        File.Delete(env);
        var plan = CheckpointRewind.Plan(_store, _recorder.Finish()!); // the window asks
        File.WriteAllText(log, "new\n");
        _recorder.AfterBackground(held);
        CheckpointRewind.Apply(_store, plan, includeConflicts: false);
        var turn = _store.Load("chat-1", "turn-1")!;
        Assert.True(turn.IsRewound);
        Assert.Contains(turn.Files, f => f.Path == log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADeletedChatsBackgroundCommandLeavesNothingBehind(bool saved)
    {
        var log = File_("out.log", "old\n");
        var env = File_(".env", "KEY=1\n");
        var held = _recorder.BeforeShell(Root, Line("rm .env; tool > out.log", background: true))!;
        if (saved) File.Delete(env);
        Assert.Equal(saved, _recorder.Finish() is not null);
        _store.DeleteChat("chat-1");
        File.WriteAllText(log, "new\n");
        _recorder.AfterBackground(held);
        Assert.Empty(_store.List("chat-1"));

        // A chat that is there again (an archived one brought back) is recorded as before.
        var again = new TurnRecorder(_store, "chat-1", "turn-2", Root, "Back");
        again.BeforeChange(log, "edit");
        File.WriteAllText(log, "newer\n");
        again.Finish();
        Assert.Equal("turn-2", Assert.Single(_store.List("chat-1")).Id);
    }

    [Fact]
    public void AFileABackgroundCommandChangedFirstGoesBackToBeforeThatCommand()
    {
        var env = File_(".env", "KEY=1\n");
        _recorder.BeforeShell(Root, Line("rm .env && serve", background: true));
        File.Delete(env);
        // The agent writes it anew while the command runs: the turn found it with KEY=1, not missing.
        _recorder.BeforeChange(env, "write_file");
        File.WriteAllText(env, "KEY=2\n");
        Rewind(_recorder.Finish()!);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
    }

    [Fact]
    public void ACommandRefusedAfterItsFilesWereKeptLeavesNothing()
    {
        var file = File_("a.txt", "one");
        _recorder.Release(_recorder.BeforeShell(Root, Line("rm a.txt"))!);
        File.WriteAllText(file, "the person's own edit");
        Assert.Null(_recorder.Finish());
    }

    [Fact]
    public void WhatIsHeldForACommandStillRunningOutlivesAPrune()
    {
        var env = File_(".env", "KEY=1\n");
        _recorder.BeforeShell(Root, Line("rm .env"));
        _store.Prune(now: DateTimeOffset.Now.AddHours(3));
        File.Delete(env);
        Rewind(_recorder.Finish()!);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
    }

    [Fact]
    public async Task AProgramStartedInTheBackgroundKeepsTheFilesItNames()
    {
        var log = File_("server.log", "yesterday\n");
        var manager = new ProcessManager();
        var context = _tools.Context with { Checkpoint = _recorder };
        var output = (await new ProcessStartTool(manager).ExecuteAsync(Args.Json(new { command = "echo today > server.log" }), context, default)).Output;
        Assert.StartsWith("Started", output);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!_recorder.IsEmpty && _recorder.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        var turn = _recorder.Finish()!;
        Assert.Equal(ProcessStartTool.ToolName, Assert.Single(turn.Changed).By);
        Rewind(turn);
        Assert.Equal("yesterday\n", File.ReadAllText(log));
    }

    // MARK: Taking stock

    [Fact]
    public void AFileThatChangesAfterStockWasTakenIsReadAgainAtTheEnd()
    {
        var file = File_("a.txt", "one\n");
        _recorder.BeforeChange(file, "edit");
        File.WriteAllText(file, "one\ntwo\n");
        _recorder.TakeStock();
        Assert.Equal((1, 0), (_recorder.Snapshot.Files.Single().Added, _recorder.Snapshot.Files.Single().Removed));
        File.WriteAllText(file, "one\ntwo\nthree\n");
        Assert.Equal(2, _recorder.Finish()!.Files.Single().Added);
    }

    [Fact]
    public void AFileThatWasTooLargeToKeepWhenStockWasTakenGoesBackOnceItIsSmallAgain()
    {
        var file = File_("bundle.js", "one\n");
        _recorder.BeforeChange(file, "edit");
        using (var big = File.OpenWrite(file)) big.SetLength(CheckpointStore.MaxFileBytes + 1);
        _recorder.TakeStock(keep: false);
        Assert.StartsWith("too large to keep", _recorder.Snapshot.Files.Single().Skipped);
        File.WriteAllText(file, "minified\n");
        var turn = _recorder.Finish()!;
        Assert.Null(turn.Files.Single().Skipped);
        Rewind(turn);
        Assert.Equal("one\n", File.ReadAllText(file));
    }

    /// <summary>Two writes within one step of the clock (about 16 ms on Windows) leave the same time; as many bytes, and nothing but
    /// the content tells them apart.</summary>
    [Fact]
    public void AFileWrittenTwiceWithinOneStepOfTheClockIsReadAgain()
    {
        var file = File_("a.txt", "one\n");
        var step = DateTime.UtcNow.AddSeconds(1); // (still "just now" however slow the machine is)
        _recorder.BeforeChange(file, "edit");
        File.WriteAllText(file, "two\n");
        File.SetLastWriteTimeUtc(file, step);
        _recorder.TakeStock();
        File.WriteAllText(file, "six\n");
        File.SetLastWriteTimeUtc(file, step);
        Assert.Equal(CheckpointStore.Hash("six\n"u8.ToArray()), _recorder.Finish()!.Files.Single().After);
    }

    [Fact]
    public void AFileAnotherProgramHadOpenIsNeverTakenForANewOne()
    {
        if (!OperatingSystem.IsWindows()) return; // only Windows keeps others from reading an open file
        Repository("");
        var file = File_("src/app.cs", "class App { }\n"); // changed since the commit, so git lists it
        ShellSnapshot before;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) before = _recorder.BeforeShell(Root, Line("rm src/app.cs"))!;
        _recorder.AfterShell(before, "run_shell_command");
        Assert.Null(_recorder.Finish()); // (a rewind would have deleted it)
    }

    [Fact]
    public void AFileAnotherProgramHadOpenGoesBackToWhatGitHas()
    {
        Repository("");
        var file = Path.GetFullPath(_tools.Root["src/app.cs"]);
        // (Git reads a file that is as new as its index to be sure of it, and lists it when it can't.)
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
        Git("add", ".");
        Wait();
        ShellSnapshot before;
        // (As a database has its file open, until the command stops the server.)
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) before = _recorder.BeforeShell(Root, Line("kill 4711; rm src/app.cs"))!;
        File.Delete(file);
        _recorder.AfterShell(before, "run_shell_command");
        Rewind(_recorder.Finish()!);
        Assert.Equal("class App;\n", File.ReadAllText(file));
    }
}
