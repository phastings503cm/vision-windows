using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>What Claude Code changes with its own tools can be rewound: it says before each call that may change a file what it
/// is about to do and waits until the file is kept — in every permission mode, for its subagents too — and what a failed, stopped
/// or background call left counts as well. The stand-in's lines have the shapes the real CLI (2.1.355) wrote for the same
/// calls, and it does the call's work on the disk where the real one did: after the answers, before the result.</summary>
public sealed class ClaudeCodeCheckpointTests : IDisposable
{
    private readonly TempDirectory _data = new("vision-checkpoints");
    private readonly TempDirectory _root = new("vision-claude-work");
    private readonly CheckpointStore _store;
    private readonly TurnRecorder _recorder;
    /// <summary>The recorder of a run in a folder opened through a link.</summary>
    private TurnRecorder? _linked;
    private readonly List<EngineEvent> _events = [];

    public ClaudeCodeCheckpointTests()
    {
        _store = new CheckpointStore(_data["checkpoints"]);
        _recorder = new TurnRecorder(_store, "chat-1", "turn-1", _root.Path, "Fix it");
    }

    public void Dispose()
    {
        _data.Dispose();
        _root.Dispose();
    }

    // MARK: The CLI's lines

    private static string Line(JsonObject o) => o.ToJsonString();

    private static JsonObject Edit(string path) => new() { ["file_path"] = path, ["old_string"] = "a", ["new_string"] = "b" };

    private static JsonObject Command(string command, bool background = false)
    {
        var input = new JsonObject { ["command"] = command, ["description"] = "x" };
        if (background) input["run_in_background"] = true;
        return input;
    }

    private static string Init(string version = "2.1.355") => """{"type":"system","subtype":"init","session_id":"s-1","tools":["Bash"],"model":"claude-sonnet-5-5","permissionMode":"acceptEdits","claude_code_version":""" + $"\"{version}\"}}";

    private static string Use(string id, string tool, JsonObject input, string? parent = null) => Line(new JsonObject
    {
        ["type"] = "assistant",
        ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = tool, ["input"] = input }) },
        ["parent_tool_use_id"] = parent,
    });

    private string Hook(string id, string tool, JsonObject input, string? folder = null) => Line(new JsonObject
    {
        ["type"] = "control_request",
        ["request_id"] = "hook-" + id,
        ["request"] = new JsonObject
        {
            ["subtype"] = "hook_callback",
            ["callback_id"] = "vision-before-change",
            ["tool_use_id"] = id,
            ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = tool, ["tool_input"] = input, ["tool_use_id"] = id, ["cwd"] = folder ?? _root.Path },
        },
    });

    private static string Ask(string id, string tool, JsonObject input) => Line(new JsonObject
    {
        ["type"] = "control_request",
        ["request_id"] = "ask-" + id,
        ["request"] = new JsonObject { ["subtype"] = "can_use_tool", ["tool_name"] = tool, ["input"] = input, ["tool_use_id"] = id },
    });

    private static string Done(string id, bool error = false, JsonObject? result = null, string? parent = null) => Line(new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = "ok", ["is_error"] = error }) },
        ["parent_tool_use_id"] = parent,
        ["tool_use_result"] = result,
    });

    private static string Tasks(params string[] ids) => Line(new JsonObject
    {
        ["type"] = "system",
        ["subtype"] = "background_tasks_changed",
        ["tasks"] = new JsonArray(ids.Select(id => (JsonNode)new JsonObject { ["task_id"] = id, ["task_type"] = "local_bash" }).ToArray()),
    });

    private static string Agent(string id, bool ambient = false) => Line(new JsonObject
    {
        ["type"] = "system",
        ["subtype"] = "background_tasks_changed",
        ["tasks"] = new JsonArray(new JsonObject { ["task_id"] = id, ["task_type"] = "local_agent", ["ambient"] = ambient }),
    });

    private static string Ended(string id) => $$"""{"type":"system","subtype":"task_notification","task_id":"t","tool_use_id":"{{id}}","status":"completed"}""";

    private static string Result() => """{"type":"result","subtype":"success","is_error":false,"result":"done","session_id":"s-1","num_turns":1}""";

    private static ScriptedClaudeProcess.Step Then(string line, Action? does = null, Func<IReadOnlyList<string>, bool>? waitFor = null) => new(line, waitFor) { Does = does };

    /// <summary>Run with this long for background work after the answer.</summary>
    private async Task<TimeSpan> RunWithin(TimeSpan limit, ScriptedClaudeProcess process)
    {
        var usual = ClaudeCodeRunner.BackgroundLimit;
        ClaudeCodeRunner.BackgroundLimit = limit;
        var clock = Stopwatch.StartNew();
        try
        {
            Assert.Null((await Run(process)).Failure);
        }
        finally
        {
            ClaudeCodeRunner.BackgroundLimit = usual;
        }
        return clock.Elapsed;
    }

    private Task<ClaudeCodeTurnResult> Run(ScriptedClaudeProcess process, Func<ClaudeCodePermissionRequest, Task<ClaudeCodePermissionDecision>>? decide = null,
        CancellationToken ct = default, bool recorded = true, Func<string, string>? mapPath = null, string? opened = null)
    {
        var folder = opened ?? _root.Path;
        var recorder = opened is null ? _recorder : _linked = new TurnRecorder(_store, "chat-1", "turn-1", opened, "Fix it");
        var stream = new ClaudeCodeStream(e =>
        {
            lock (_events) _events.Add(e);
        }, folder, mapPath: mapPath);
        return ClaudeCodeRunner.RunAsync(ClaudeCodeLaunch.Direct("claude"), new ClaudeCodeTurnOptions { Model = "sonnet", Preset = PermissionPreset.FullAccess }, folder,
            ClaudeCodeCommand.UserMessage("go"), stream, (q, _) => decide?.Invoke(q) ?? Task.FromResult<ClaudeCodePermissionDecision>(new ClaudeCodePermissionDecision.Allow()), ct,
            ScriptedClaudeProcess.Starter(process), checkpoints: recorded ? new ClaudeCodeCheckpoints(recorder, folder, mapPath) : null);
    }

    private void Rewind(TurnCheckpoint turn) => CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, turn), includeConflicts: false);

    private void Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _root.Path, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = "Test";
        start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        using var process = Process.Start(start)!;
        process.WaitForExit(20_000);
        Assert.Equal(0, process.ExitCode);
    }

    // MARK: Before the write

    [Fact]
    public async Task UnderFullAccessAnEditIsKeptBeforeItIsMadeThoughNobodyAsks()
    {
        var file = _root.Write("a.txt", "a\n");
        var made = _root["new/b.txt"];
        var process = new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Use("t1", "Edit", Edit(file))), Then(Hook("t1", "Edit", Edit(file))),
            Then(Done("t1", result: new JsonObject { ["filePath"] = file }), () => File.WriteAllText(file, "b\n")),
            Then(Use("t2", "Write", new JsonObject { ["file_path"] = made, ["content"] = "b" })), Then(Hook("t2", "Write", new JsonObject { ["file_path"] = made, ["content"] = "b" })),
            Then(Done("t2", result: new JsonObject { ["type"] = "create", ["filePath"] = made }), () => _root.Write("new/b.txt", "b")),
            Then(Result()),
        ]);
        Assert.Null((await Run(process)).Failure);

        // It was asked to say so before the prompt went down, and each call was answered with nothing to add.
        var hooks = JsonNode.Parse(process.Initialization!)!["request"]!["hooks"]!["PreToolUse"]![0]!;
        Assert.Equal("Write|Edit|MultiEdit|NotebookEdit|Bash|PowerShell", (string?)hooks["matcher"]);
        var answer = JsonNode.Parse(process.Written[1])!["response"]!;
        Assert.Equal(("success", "hook-t1", "{}"), ((string?)answer["subtype"], (string?)answer["request_id"], answer["response"]!.ToJsonString()));

        var turn = _recorder.Finish()!;
        Assert.Equal("Files changed (2)", turn.Heading);
        Assert.Equal(("edit", 1, 1), turn.Files.Where(f => f.Path == Path.GetFullPath(file)).Select(f => (f.By, f.Added, f.Removed)).Single());
        Rewind(turn);
        Assert.Equal("a\n", File.ReadAllText(file));
        Assert.False(File.Exists(made));
    }

    [Fact]
    public async Task AFileOutsideTheProjectAndANotebookAreKeptToo()
    {
        using var elsewhere = new TempDirectory("vision-elsewhere");
        var hosts = elsewhere.Write("hosts", "a");
        var book = _root.Write("book.ipynb", "{}");
        var cell = new JsonObject { ["notebook_path"] = book, ["new_source"] = "1" };
        await Run(new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Edit", Edit(hosts))), Then(Done("t1"), () => File.WriteAllText(hosts, "b")),
            Then(Hook("t2", "NotebookEdit", (JsonObject)cell.DeepClone())), Then(Done("t2"), () => File.WriteAllText(book, "{1}")),
            Then(Result()),
        ]));
        Rewind(_recorder.Finish()!);
        Assert.Equal("a", File.ReadAllText(hosts));
        Assert.Equal("{}", File.ReadAllText(book));
    }

    [Fact]
    public async Task ItsSubagentsFilesBelongToTheTurn()
    {
        var file = _root.Write("a.txt", "a\n");
        await Run(new ScriptedClaudeProcess(
        [
            Then(Use("agent", "Agent", new JsonObject { ["prompt"] = "do it" })), Then(Use("t1", "Edit", Edit(file), parent: "agent")), Then(Hook("t1", "Edit", Edit(file))),
            Then(Done("t1", parent: "agent"), () => File.WriteAllText(file, "b\n")), Then(Done("agent")), Then(Result()),
        ]));
        // No row of its own in the chat, but the editor hears of the file, and the turn has it.
        Assert.DoesNotContain(_events, e => e is EngineEvent.ToolFinished { Id: "t1" });
        Assert.Equal(Path.GetFullPath(file), _events.OfType<EngineEvent.FilesChanged>().Single().Changes.Single().Path);
        Rewind(_recorder.Finish()!);
        Assert.Equal("a\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task InsideWslTheFilesAreKeptByTheirWindowsPaths()
    {
        var file = _root.Write("a.txt", "a");
        await Run(new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Edit", Edit("/mnt/proj/a.txt"))), Then(Done("t1"), () => File.WriteAllText(file, "b")), Then(Result()),
        ]), mapPath: p => p.Replace("/mnt/proj", _root.Path, StringComparison.Ordinal));
        Assert.Equal(Path.GetFullPath(file), Assert.Single(_recorder.Finish()!.Files).Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("app")]
    public async Task AProjectOpenedThroughALinkHasOneNameForEachFile(string sub)
    {
        // The project is the link, or a folder below it (the repository is above the project then).
        var file = _root.Write(Path.Combine(sub, "a.txt"), "one\n");
        var old = _root.Write(Path.Combine(sub, "old.txt"), "old\n");
        Git("init", "-q");
        Git("config", "core.autocrlf", "false");
        Git("add", ".");
        Git("commit", "-q", "-m", "start");
        using var links = new TempDirectory("vision-links");
        var link = links["project"];
        try
        {
            Directory.CreateSymbolicLink(link, _root.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to make links.
        }
        // Claude Code works in the folder the link leads to, and names its files there.
        var real = ClaudeCodePaths.Real(Path.Combine(_root.Path, sub));
        var edited = Path.Combine(real, "a.txt");
        await Run(new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Use("t1", "Edit", Edit(edited))), Then(Hook("t1", "Edit", Edit(edited), real)),
            Then(Done("t1", result: new JsonObject { ["filePath"] = edited }), () => File.WriteAllText(file, "two\n")),
            Then(Use("t2", "Bash", Command("./rewrite.sh; rm old.txt"))), Then(Hook("t2", "Bash", Command("./rewrite.sh; rm old.txt"), real)),
            Then(Done("t2"), () =>
            {
                File.WriteAllText(file, "three\n");
                File.Delete(old);
            }),
            Then(Result()),
        ]), opened: Path.Combine(link, sub));

        var opened = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(link, sub)));
        var names = new[] { Path.Combine(opened, "a.txt"), Path.Combine(opened, "old.txt") };
        var turn = _linked!.Finish()!;
        Assert.Equal(names, turn.Files.Select(f => f.Path));
        Assert.Equal(names, _events.OfType<EngineEvent.FilesChanged>().SelectMany(e => e.Changes).Select(c => c.Path).Distinct().Order(StringComparer.Ordinal));
        Rewind(turn);
        Assert.Equal("one\n", File.ReadAllText(file));
        Assert.Equal("old\n", File.ReadAllText(old));
    }

    // MARK: Questions

    [Fact]
    public async Task WhatThePersonDidWhileTheQuestionWaitedIsntUndone()
    {
        var file = _root.Write("a.txt", "a\n");
        var process = new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Edit", Edit(file))), Then(Ask("t1", "Edit", Edit(file))),
            Then(Done("t1"), () => File.WriteAllText(file, "mine\nb\n")), Then(Result()),
        ]);
        await Run(process, async _ =>
        {
            File.WriteAllText(file, "mine\na\n");
            _recorder.TakeStock(); // the panel looks meanwhile: the call hasn't run, so this isn't its doing
            Assert.Equal(0, _recorder.Count);
            await Task.Delay(1_100); // (an answer within the second is one given without a person)
            return new ClaudeCodePermissionDecision.Allow();
        });
        Rewind(_recorder.Finish()!);
        Assert.Equal("mine\na\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task ACallWhoseQuestionWasWithdrawnHasChangedNothing()
    {
        var file = _root.Write("a.txt", "a");
        var asked = new TaskCompletionSource();
        await Run(new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Edit", Edit(file))), Then(Ask("t1", "Edit", Edit(file))),
            new ScriptedClaudeProcess.Step("""{"type":"control_cancel_request","request_id":"ask-t1"}""", _ => asked.Task.IsCompleted, Unanswered: true),
            Then(Done("t1", error: true)), Then(Result()),
        ]), async _ =>
        {
            File.WriteAllText(file, "the person's own");
            asked.SetResult();
            await new TaskCompletionSource().Task; // the card is still up when the question goes
            return new ClaudeCodePermissionDecision.Allow();
        });
        Assert.Null(_recorder.Finish());
        Assert.Equal("the person's own", File.ReadAllText(file));
    }

    [Fact]
    public async Task ACommandAllowedAtOnceIsKeptAsItWasBeforeItRan()
    {
        var file = _root.Write("a.txt", "a");
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Bash", Command("rm a.txt; sleep 100"))), Then(Ask("t1", "Bash", Command("rm a.txt; sleep 100"))),
            Then("""{"type":"system","subtype":"status","status":"requesting"}""", () =>
            {
                File.Delete(file);
                _recorder.TakeStock();
                stop.Cancel();
            }),
            Then(Result(), waitFor: w => w.Any(l => l.Contains("\"interrupt\"", StringComparison.Ordinal))),
        ]), ct: stop.Token));
        Rewind(_recorder.Finish()!);
        Assert.Equal("a", File.ReadAllText(file));
    }

    [Fact]
    public async Task ACallAnsweredNoLeavesNothingAndNeitherDoesOneThatFailed()
    {
        var file = _root.Write("a.txt", "a");
        var process = new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Edit", Edit(file))), Then(Ask("t1", "Edit", Edit(file))), Then(Done("t1", error: true)),
            // The person edits the file themselves after saying no.
            Then(Hook("t2", "Bash", Command("cat a.txt")), () => File.WriteAllText(file, "the person's own")), Then(Done("t2")),
            Then(Result()),
        ]);
        await Run(process, _ => Task.FromResult<ClaudeCodePermissionDecision>(new ClaudeCodePermissionDecision.Deny("no")));
        Assert.Null(_recorder.Finish());
    }

    [Fact]
    public async Task ACliThatOnlyAsksIsRecordedFromItsQuestions()
    {
        var file = _root.Write("a.txt", "a");
        await Run(new ScriptedClaudeProcess(
        [
            Then(Ask("t1", "Edit", Edit(file))), Then(Done("t1"), () => File.WriteAllText(file, "b")), Then(Result()),
        ]));
        Rewind(_recorder.Finish()!);
        Assert.Equal("a", File.ReadAllText(file));
    }

    [Fact]
    public async Task AChangeHeardOfOnlyAfterwardsIsListedAndANewFileCanStillGo()
    {
        var file = _root.Write("a.txt", "a\n");
        var made = _root["b.txt"];
        await Run(new ScriptedClaudeProcess(
        [
            Then(Use("t1", "Edit", Edit(file))),
            Then(Done("t1", result: new JsonObject { ["filePath"] = file, ["originalFile"] = "a\n" }), () => File.WriteAllText(file, "b\n")),
            Then(Use("t2", "Write", new JsonObject { ["file_path"] = made, ["content"] = "b" })),
            Then(Done("t2", result: new JsonObject { ["type"] = "create", ["filePath"] = made }), () => File.WriteAllText(made, "b")),
            Then(Result()),
        ]));
        var turn = _recorder.Finish()!;
        var edited = turn.Files.Single(f => f.Path == Path.GetFullPath(file));
        Assert.Equal((CheckpointChange.Modified, TurnRecorder.HeardLate), (edited.Change, edited.Skipped));
        Assert.Contains("-a", CheckpointRewind.Diff(_store, edited));
        Rewind(turn);
        Assert.Equal("b\n", File.ReadAllText(file));
        Assert.False(File.Exists(made));
    }

    // MARK: Commands

    [Fact]
    public async Task ACommandThatFailedHalfWayIsRecordedWithWhatItDid()
    {
        var tracked = _root.Write("src/app.cs", "class App;\n");
        _root.Write(".gitignore", ".env\n");
        Git("init", "-q");
        Git("config", "core.autocrlf", "false");
        Git("add", ".");
        Git("commit", "-q", "-m", "start");
        var env = _root.Write(".env", "KEY=1\n");
        await Run(new ScriptedClaudeProcess(
        [
            Then(Use("t1", "Bash", Command("rm .env && ./fix.sh"))), Then(Hook("t1", "Bash", Command("rm .env && ./fix.sh"))),
            Then(Done("t1", error: true), () =>
            {
                File.Delete(env);
                File.WriteAllText(tracked, "class Broken;\n"); // the script's own doing: git finds it
            }),
            Then(Result()),
        ]));
        Assert.Equal(2, _events.OfType<EngineEvent.FilesChanged>().Single().Changes.Count);
        Rewind(_recorder.Finish()!);
        Assert.Equal("KEY=1\n", File.ReadAllText(env));
        Assert.Equal("class App;\n", File.ReadAllText(tracked));
    }

    [Fact]
    public async Task AStoppedTurnKeepsWhatTheCommandAtWorkHadChanged()
    {
        var file = _root.Write("a.txt", "a");
        using var stop = new CancellationTokenSource();
        var process = new ScriptedClaudeProcess(
        [
            Then(Hook("t1", "Bash", Command("rm a.txt; sleep 100"))),
            Then("""{"type":"system","subtype":"status","status":"requesting"}""", () =>
            {
                File.Delete(file);
                stop.Cancel();
            }),
            Then(Result(), waitFor: w => w.Any(l => l.Contains("\"interrupt\"", StringComparison.Ordinal))),
        ]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(process, ct: stop.Token));
        Rewind(_recorder.Finish()!);
        Assert.Equal("a", File.ReadAllText(file));
    }

    // MARK: In the background

    [Fact]
    public async Task StdinStaysOpenUntilTheBackgroundWorkAndTheTurnItBeginsAreDone()
    {
        var old = _root.Write("late.txt", "early");
        var after = _root["after.txt"];
        var closedAtResult = true;
        ScriptedClaudeProcess process = null!;
        process = new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Use("t1", "Bash", Command("sleep 1; echo late > late.txt", background: true))),
            Then(Hook("t1", "Bash", Command("sleep 1; echo late > late.txt", background: true))), Then(Tasks("b1")),
            Then(Done("t1", result: new JsonObject { ["backgroundTaskId"] = "b1" })), Then(Result()),
            Then(Ended("t1"), () =>
            {
                closedAtResult = process.InputClosed;
                File.WriteAllText(old, "late");
            }),
            Then(Tasks()), Then(Init()),
            // Closed by now, the CLI would refuse this call: nobody could answer for it.
            Then(Hook("t2", "Write", new JsonObject { ["file_path"] = after, ["content"] = "x" })),
            Then(Done("t2"), () => File.WriteAllText(after, "x")), Then(Result()),
        ]);
        Assert.Null((await Run(process)).Failure);
        Assert.False(closedAtResult);
        Assert.True(process.InputClosed);
        var turn = _recorder.Finish()!;
        Assert.Equal(2, turn.Changed.Count);
        Assert.DoesNotContain(turn.Changed, f => f.IsLate);
        Rewind(turn);
        Assert.Equal("early", File.ReadAllText(old));
        Assert.False(File.Exists(after));
    }

    [Fact]
    public async Task StoppingWhileOnlyBackgroundWorkIsLeftEndsItAtOnce()
    {
        using var stop = new CancellationTokenSource();
        var process = new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Tasks("b1")), Then(Result()), Then("""{"type":"system","subtype":"status","status":null}""", stop.Cancel),
            Then(Result(), waitFor: _ => false),
        ]);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(process, ct: stop.Token));
        Assert.True(process.Killed);
        Assert.True(clock.Elapsed < ClaudeCodeRunner.InterruptGrace, $"took {clock.Elapsed}");
        Assert.DoesNotContain(process.Written, l => l.Contains("\"interrupt\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAgentStuckInTheBackgroundEndsWithItsTimeAfterTheAnswer()
    {
        var file = _root.Write("a.txt", "a");
        var process = new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Hook("t1", "Edit", Edit(file))), Then(Agent("a1")), Then(Done("t1"), () => File.WriteAllText(file, "b")), Then(Result()),
            Then(Result(), waitFor: _ => false),
        ]);
        var took = await RunWithin(TimeSpan.FromSeconds(0.5), process);
        Assert.True(process.Killed);
        Assert.InRange(took.TotalSeconds, 0.4, 10);
        Rewind(_recorder.Finish()!);
        Assert.Equal("a", File.ReadAllText(file));
    }

    [Fact]
    public async Task ATurnTheBackgroundWorkBeganGivesTheRestItsTimeAnew()
    {
        var process = new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Agent("a1")), Then(Result()), Then(Init()), Then(Result(), () => Thread.Sleep(3_000)), Then(Tasks()),
        ]);
        await RunWithin(TimeSpan.FromSeconds(2), process);
        Assert.False(process.Killed);
    }

    [Fact]
    public async Task ACommandLeftInTheBackgroundHasItsOwnTimeLimit()
    {
        var command = Command("npm run build", background: true);
        ScriptedClaudeProcess process = null!;
        var closed = true;
        process = new ScriptedClaudeProcess(
        [
            Then(Init()), Then(Hook("t1", "Bash", command)), Then(Tasks("b1")), Then(Done("t1", result: new JsonObject { ["backgroundTaskId"] = "b1" })), Then(Result()),
            Then(Tasks(), () =>
            {
                Thread.Sleep(600);
                closed = process.InputClosed;
            }),
        ]);
        await RunWithin(TimeSpan.FromSeconds(0.2), process);
        Assert.False(process.Killed);
        Assert.False(closed); // (what Claude Code does about it once it is done can still be answered)
    }

    [Theory]
    [InlineData("2.1.284", false)] // it ends the command itself, once stdin is closed
    [InlineData("2.1.355", true)] // work of Claude Code's own, not the turn's
    public async Task WhatClaudeCodeDoesntWaitForDoesntHoldTheTurn(string version, bool ambient)
    {
        var process = new ScriptedClaudeProcess(
        [
            Then(Init(version)), Then(Hook("t1", "Bash", Command("npm run dev", background: true))), Then(ambient ? Agent("a1", ambient: true) : Tasks("b1")),
            Then(Done("t1", result: ambient ? null : new JsonObject { ["backgroundTaskId"] = "b1" })), Then(Result()),
        ]);
        var took = await RunWithin(TimeSpan.FromMinutes(10), process);
        Assert.True(process.InputClosed);
        Assert.False(process.Killed);
        Assert.True(took < TimeSpan.FromSeconds(15), $"took {took}");
    }

    [Fact]
    public async Task WithoutARecorderNothingIsAskedAndStdinClosesWithTheReply()
    {
        bool? closed = null;
        ScriptedClaudeProcess process = null!;
        process = new ScriptedClaudeProcess([Then(Init()), Then(Tasks("b1")), Then(Result()), Then(Tasks(), () => closed = process.InputClosed)]);
        await Run(process, recorded: false);
        Assert.Null(process.Initialization);
        Assert.True(closed);
    }

    // MARK: As a subagent of another model's chat

    [Fact]
    public async Task AClaudeCodeSubagentsFilesRewindWithTheTurnThatStartedIt()
    {
        var file = _root.Write("a.txt", "a");
        var process = new ScriptedClaudeProcess([Then(Hook("t1", "Edit", Edit(file))), Then(Use("t1", "Edit", Edit(file))), Then(Done("t1"), () => File.WriteAllText(file, "b")), Then(Result())]);
        var fleet = new AgentFleet();
        fleet.Configure([new FleetServer
        {
            Id = "Claude Code|sonnet", Label = "Claude Code", Handle = "claude-code", IsPrivate = false,
            Resolve = _ => Task.FromResult(new FleetTarget(new ScriptedClient(), "sonnet", 200_000)
            {
                Vision = false, OwnSettings = true,
                External = new ClaudeCodeSubagent(ClaudeCodeLaunch.Direct("claude"), "sonnet") { Starter = ScriptedClaudeProcess.Starter(process) },
            }),
        }]);
        var told = new FilesSoFar();
        var context = new ToolContext
        {
            Workspace = _root.Path, Policy = new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), Client = new ScriptedClient(), Registry = new ToolRegistry([]),
            Fleet = fleet, Checkpoint = _recorder, FilesSoFar = told,
        };
        await new AgentTool().ExecuteAsync("""{"description":"edit","prompt":"edit a.txt"}""", context, default);
        Assert.Equal(Path.GetFullPath(file), Path.GetFullPath(Assert.Single(told.All).Path));
        Rewind(_recorder.Finish()!);
        Assert.Equal("a", File.ReadAllText(file));
    }
}
