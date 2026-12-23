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
        Assert.Equal([env], ShellTargets.Of(Line("git clean -fdx"), Root));
        Assert.Empty(ShellTargets.Of(Line("git clean -fd"), Root)); // (git's own listing covers what that deletes)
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
}
