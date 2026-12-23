using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Whose file is whose: who may change what while several agents work in one folder, how long somebody waits for a file,
/// and what the tools say when they may not write (Vision for macOS 0.26: WorkspaceClaimsTests.swift).</summary>
public sealed class WorkspaceClaimsTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-claims");
    private static readonly Claimant Ui = new("1", "UI", "chat");
    private static readonly Claimant Api = new("2", "API layer", "chat");
    private static readonly Claimant Main = new("chat:chat", "the main agent", "chat", IsSubagent: false);
    /// <summary>Commands are read as bash and as PowerShell write them; neither runs here (they are refused first, or only read).</summary>
    private static readonly AgentShell Bash = new(ShellKind.Bash, "bash", "bash");
    private static readonly AgentShell PowerShell = new(ShellKind.PowerShell, "powershell.exe", "Windows PowerShell");

    public void Dispose() => _root.Dispose();

    private ClaimPath P(string relative) => ClaimPath.Of(_root[relative], _root.Path);

    private ClaimPath Reserved(string text) => ClaimPath.Reserving(text, _root.Path) ?? throw new InvalidOperationException(text);

    /// <summary>Claims with the two subagents at work.</summary>
    private WorkspaceClaims AtWork(double patience = 4)
    {
        var claims = new WorkspaceClaims(TimeSpan.FromSeconds(patience));
        claims.Begin(Ui, _root.Path);
        claims.Begin(Api, _root.Path);
        return claims;
    }

    private ToolContext Context(Claimant claimant, WorkspaceClaims? claims, SeenFiles? seen = null, AgentShell? shell = null) => new()
    {
        Workspace = _root.Path,
        Policy = new PermissionPolicy(PermissionPreset.FullAccess, _root.Path),
        Client = new ScriptedClient(),
        Registry = new ToolRegistry([]),
        Claims = claims,
        Claimant = claimant,
        Seen = seen,
        Shell = shell ?? Bash,
    };

    private string? Text(string relative) => File.Exists(_root[relative]) ? File.ReadAllText(_root[relative]) : null;

    private static Task<ToolResult> Run(IToolExecutor tool, object arguments, ToolContext context) =>
        tool.ExecuteAsync(arguments as string ?? Args.Json(arguments), context, CancellationToken.None);

    // MARK: Taking files

    [Fact]
    public void AFileIsItsAgentsUntilTheAgentEnds()
    {
        var claims = AtWork();
        Assert.Empty(claims.TakeNow([P("a.cs")], Ui));
        Assert.Equal([Ui], claims.TakeNow([P("a.cs")], Api).Select(c => c.Holder));
        Assert.Equal([Ui], claims.TakeNow([P("a.cs")], Main).Select(c => c.Holder)); // the chat's own agent has to ask too
        Assert.Empty(claims.TakeNow([P("a.cs")], Ui)); // its own file is never in its way
        Assert.Empty(claims.TakeNow([P("b.cs")], Api));

        claims.End(Ui);
        claims.End(Ui);
        Assert.Empty(claims.TakeNow([P("a.cs")], Api));
        Assert.Equal([Api], claims.Working.Select(w => w.Claimant));
        Assert.Equal(["b.cs", "a.cs"], claims.Working[0].Files);
    }

    [Fact]
    public void TheChatsOwnAgentHoldsNothing()
    {
        var claims = AtWork();
        claims.Begin(Main, _root.Path);
        Assert.Empty(claims.TakeNow([P("a.cs")], Main));
        Assert.Empty(claims.TakeNow([P("a.cs")], Ui));
    }

    [Fact]
    public void SeveralFilesAreTakenTogetherOrNotAtAll()
    {
        var claims = AtWork();
        claims.TakeNow([P("a.cs")], Ui);
        Assert.Equal(["a.cs"], claims.TakeNow([P("b.cs"), P("a.cs")], Api).Select(c => c.Asked.Shown));
        Assert.Empty(claims.TakeNow([P("b.cs")], Ui)); // nothing was taken with the one that was refused
    }

    /// <summary>A tool that was given up on may still be running when its agent is over.</summary>
    [Fact]
    public async Task AnAgentThatEndedLeavesNothingBehind()
    {
        var claims = AtWork();
        claims.End(Ui);
        Assert.Empty(claims.TakeNow([P("a.cs")], Ui));
        Assert.Empty(await claims.TakeAsync([P("a.cs")], Ui));
        Assert.Empty(claims.TakeNow([P("a.cs")], Api));
    }

    // MARK: Waiting

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task AskedAgainItWaitsUntilTheFileIsFree()
    {
        var claims = AtWork();
        var file = P("a.cs");
        claims.TakeNow([file], Ui);
        var first = await claims.TakeAsync([file], Api).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([Ui], first.Select(c => c.Holder)); // the first answer comes at once, so it can do something else

        var second = claims.TakeAsync([file], Api);
        await Eventually(() => claims.WaitingCount == 1);
        Assert.False(second.IsCompleted);
        claims.End(Ui);
        Assert.Empty(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([Api], claims.TakeNow([file], Main).Select(c => c.Holder)); // it has the file now
        Assert.Equal(0, claims.WaitingCount);
    }

    [Fact]
    public async Task ItDoesntWaitForEver()
    {
        var claims = AtWork(patience: 0.05);
        var file = P("a.cs");
        claims.TakeNow([file], Ui);
        var first = await claims.TakeAsync([file], Api).WaitAsync(TimeSpan.FromSeconds(4));
        var second = await claims.TakeAsync([file], Api).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal([Ui], first.Select(c => c.Holder));
        Assert.Equal([Ui], second.Select(c => c.Holder));
        Assert.Equal(0, claims.WaitingCount);
    }

    [Fact]
    public async Task StopEndsTheWaitAtOnce()
    {
        var claims = AtWork(patience: 60);
        var file = P("a.cs");
        claims.TakeNow([file], Ui);
        using var stop = new CancellationTokenSource();
        var waiting = claims.TakeAsync([file], Api, ClaimWaiting.Always, stop.Token);
        await Eventually(() => claims.WaitingCount == 1);
        stop.Cancel();
        Assert.Equal([Ui], (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Select(c => c.Holder));
        Assert.Equal(0, claims.WaitingCount);
    }

    [Fact]
    public async Task TwoAgentsNeverWaitForEachOther()
    {
        var claims = AtWork(patience: 60);
        claims.TakeNow([P("a.cs")], Ui);
        claims.TakeNow([P("b.cs")], Api);
        var first = claims.TakeAsync([P("b.cs")], Ui, ClaimWaiting.Always);
        await Eventually(() => claims.WaitingCount == 1);
        // The one it waits for asks for its file: waiting too would leave both stuck.
        var second = await claims.TakeAsync([P("a.cs")], Api, ClaimWaiting.Always).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal([Ui], second.Select(c => c.Holder));
        claims.End(Api);
        Assert.Empty(await first.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task NoAgentAtWorkWaitsForOneThatHasNoServer()
    {
        // It may be the one with the slot that the other waits for.
        var claims = AtWork(patience: 60);
        var file = P("a.cs");
        claims.TakeNow([file], Ui);
        claims.WaitsForServer(Ui, true);
        for (var i = 0; i < 2; i++)
            Assert.Equal([Ui], (await claims.TakeAsync([file], Api).WaitAsync(TimeSpan.FromSeconds(4))).Select(c => c.Holder));
        var told = await Run(new WriteFileTool(), new { file_path = "a.cs", content = "x" }, Context(Main, claims));
        Assert.Contains("“UI” (it is waiting for a model server)", told.Output);

        // Once it is at work it is worth waiting for, until it loses its server.
        claims.WaitsForServer(Ui, false);
        var waiting = claims.TakeAsync([file], Api);
        await Eventually(() => claims.WaitingCount == 1);
        claims.WaitsForServer(Ui, true);
        Assert.Equal([Ui], (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Select(c => c.Holder));
        Assert.Equal(0, claims.WaitingCount);
    }

    // MARK: Which paths are the same

    [Fact]
    public void EverythingIsRecognisedHoweverItIsNamed()
    {
        foreach (var text in new[] { ".", "./", "/", "..", "*", "**", "**/*", "*.*", _root.Path })
            Assert.True(Reserved(text).CoversAll(_root.Path), text);
        // The top of the drive, on Windows.
        if (FileEdits.IsWindowsRooted(_root.Path)) Assert.True(Reserved("\\").CoversAll(_root.Path));
        foreach (var text in new[] { "src/", "src/**", "*.ts", "**/*.ts", "web/*", "a.txt", "src\\" })
            Assert.False(Reserved(text).CoversAll(_root.Path), text);
    }

    [Fact]
    public void FoldersAndGlobsCoverWhatIsInThem()
    {
        Directory.CreateDirectory(_root["Sources"]);
        (string, string, bool)[] cases =
        [
            ("Sources/A.cs", "Sources/A.cs", true),
            ("Sources/A.cs", "Sources/B.cs", false),
            ("Sources", "Sources/A.cs", true),
            ("Sources", "SourcesOld/A.cs", false),
            ("docs/", "docs/new/page.md", true),
            ("Sources/*.cs", "Sources/A.cs", true),
            ("Sources/*.cs", "Sources/UI/A.cs", false),
            ("Sources/**", "Sources/UI/A.cs", true),
            ("Sources/**/*.cs", "Sources/A.cs", true),
            ("Sources/**/*.cs", "Sources/UI/A.md", false),
            ("*.css", "web/deep/main.css", true),
            ("*.css", "*.html", false),
            ("Sources/*View.cs", "Sources/Main*.cs", true),
            ("Sources/*View.cs", "Sources/*Model.cs", false),
            ("web/*", "web/js/app.js", true),
            ("src/api-?.ts", "src/api-1.ts", true),
            ("src/api-?.ts", "src/api-10.ts", false),
            // Windows writes its folders with a backslash: the same file.
            ("Sources\\A.cs", "Sources/A.cs", true),
            ("Sources\\*.cs", "Sources/A.cs", true),
        ];
        foreach (var (one, other, meets) in cases)
        {
            var a = Reserved(one);
            var b = Reserved(other);
            Assert.True(a.Overlaps(b) == meets, $"{one} and {other}");
            Assert.True(b.Overlaps(a) == meets, $"{other} and {one}");
        }
    }

    [Fact]
    public void OneFileIsTheSameUnderAllItsNames()
    {
        _root.Write("Sources/A.cs", "a");
        var plain = P("Sources/A.cs");
        Assert.True(plain.Overlaps(P("sources/a.CS")));
        Assert.True(plain.Overlaps(P("Sources/../Sources/A.cs")));
        Assert.True(plain.Overlaps(ClaimPath.Of(Path.Combine(_root.Path, "Sources", ".", "A.cs"), _root.Path)));
        Assert.True(P("Sources/New.cs").Overlaps(P("SOURCES/new.cs"))); // also a file that isn't there yet
    }

    [Fact]
    public void WhatAModelNamesIsReadHoweverItSendsIt()
    {
        Assert.Equal(["a.ts", "b.ts"], ClaimPath.Names(JsonNode.Parse("""["a.ts"," b.ts "]""")));
        Assert.Equal(["a.ts", "b.ts", "c.ts"], ClaimPath.Names(JsonValue.Create("a.ts, b.ts\nc.ts")));
        Assert.Equal(["a.ts", "b.ts"], ClaimPath.Names(JsonValue.Create("""["a.ts","b.ts"]""")));
        Assert.Equal(["src/a.ts", "src/b.ts"], ClaimPath.Names(JsonValue.Create("`src/{a,b}.ts`")));
        Assert.Equal(["a.ts"], ClaimPath.Names(JsonNode.Parse("""[{"path":"a.ts"},3]""")));
        Assert.Empty(ClaimPath.Names(null));
        Assert.Empty(ClaimPath.Names(JsonValue.Create("")));
        // Everything around the project means the project.
        Assert.Equal(ClaimPath.KeyOf(_root.Path), Reserved("/").Key);
        Assert.Equal(ClaimPath.KeyOf(_root.Path), Reserved("..").Key);
    }

    // MARK: The tools

    [Fact]
    public async Task WritingAFileAnotherAgentHasIsRefusedAndSaysWhoHasIt()
    {
        _root.Write("Sources/A.cs", "let a = 1");
        var claims = AtWork();
        claims.TakeNow([P("Sources/A.cs")], Ui);
        var shown = Path.Combine("Sources", "A.cs");

        var write = await Run(new WriteFileTool(), new { file_path = "Sources/A.cs", content = "gone" }, Context(Api, claims));
        Assert.StartsWith($"Error: {shown} is being changed by another agent, “UI”. Nothing was written.", write.Output);
        Assert.Equal([shown], write.Refused.Select(r => r.Path));
        Assert.Equal(["UI"], write.Refused.Select(r => r.Holder));
        Assert.Empty(write.Files);

        var edit = await Run(new EditTool(), new { file_path = "Sources/A.cs", old_string = "1", new_string = "2" }, Context(Main, claims));
        Assert.StartsWith($"Error: {shown} is being changed by your agent, “UI”.", edit.Output);
        Assert.Contains("agent_status", edit.Output);
        Assert.Equal("let a = 1", Text("Sources/A.cs"));

        var read = await Run(new ReadFileTool(), new { file_path = "Sources/A.cs" }, Context(Api, claims));
        Assert.Contains("let a = 1", read.Output); // reading is always allowed

        var own = await Run(new EditTool(), new { file_path = "Sources/A.cs", old_string = "1", new_string = "2" }, Context(Ui, claims));
        Assert.DoesNotContain("Error", own.Output);
        Assert.Equal("let a = 2", Text("Sources/A.cs"));
    }

    [Fact]
    public async Task WritingAFileClaimsIt()
    {
        var claims = AtWork();
        var first = await Run(new WriteFileTool(), new { file_path = "new.txt", content = "mine" }, Context(Ui, claims));
        Assert.False(first.Output.StartsWith("Error", StringComparison.Ordinal), first.Output);
        var second = await Run(new WriteFileTool(), new { file_path = "new.txt", content = "no, mine" }, Context(Api, claims));
        Assert.StartsWith("Error: new.txt is being changed", second.Output);
        Assert.Equal("mine", Text("new.txt"));
    }

    [Fact]
    public async Task AFinishedAgentsWorkIsntWrittenOverUnseen()
    {
        var claims = AtWork();
        var made = await Run(new WriteFileTool(), new { file_path = "a.txt", content = "by UI" }, Context(Ui, claims, new SeenFiles()));
        Assert.False(made.Output.StartsWith("Error", StringComparison.Ordinal), made.Output);
        claims.End(Ui);

        var over = new { file_path = "a.txt", content = "by API" };
        var subagent = Context(Api, claims, new SeenFiles());
        var chat = Context(Main, claims, new SeenFiles());
        foreach (var tools in new[] { chat, subagent })
        {
            var refused = await Run(new WriteFileTool(), over, tools);
            Assert.StartsWith("Error: another agent, “UI”, worked on a.txt", refused.Output);
            Assert.Equal("by UI", Text("a.txt"));
        }
        await Run(new ReadManyFilesTool(), new { paths = "a.txt" }, subagent);
        var written = await Run(new WriteFileTool(), over, subagent);
        Assert.False(written.Output.StartsWith("Error", StringComparison.Ordinal), written.Output);
        Assert.Equal("by API", Text("a.txt"));

        // What it makes with an edit it has seen, and what nobody worked on is nobody's.
        var edited = await Run(new EditTool(), new { file_path = "b.txt", old_string = "", new_string = "one" }, subagent);
        Assert.False(edited.Output.StartsWith("Error", StringComparison.Ordinal), edited.Output);
        claims.End(Api);
        var again = await Run(new WriteFileTool(), new { file_path = "b.txt", content = "two" }, subagent);
        Assert.False(again.Output.StartsWith("Error", StringComparison.Ordinal), again.Output);
        _root.Write("c.txt", "c");
        var free = await Run(new WriteFileTool(), new { file_path = "c.txt", content = "d" }, chat);
        Assert.False(free.Output.StartsWith("Error", StringComparison.Ordinal), free.Output);
    }

    [Fact]
    public async Task AnotherChatIsToldThatItIsAnotherChats()
    {
        var claims = AtWork();
        claims.TakeNow([P("a.txt")], Ui);
        var elsewhere = new Claimant("chat:b", "the main agent", "b", IsSubagent: false);
        var result = await Run(new WriteFileTool(), new { file_path = "a.txt", content = "x" }, Context(elsewhere, claims));
        Assert.Contains("an agent in another chat, “UI”", result.Output);
        Assert.DoesNotContain("agent_stop", result.Output); // it can't stop another chat's agent
        Assert.Null(Text("a.txt"));
    }

    /// <summary>(Refused before it runs, so no shell is started here.)</summary>
    [Fact]
    public async Task ACommandThatChangesAnothersFileIsRefusedBeforeItRuns()
    {
        _root.Write("old.css", "x");
        var claims = AtWork(patience: 0.02);
        claims.TakeNow([P("old.css")], Ui);
        foreach (var (command, shell) in new[]
                 {
                     ("rm old.css", Bash), ("echo x > old.css", Bash), ("cd . && mv old.css new.css", Bash), ("git checkout -- old.css", Bash),
                     ("Remove-Item old.css", PowerShell), ("Set-Content old.css x", PowerShell), ("git checkout -- old.css", PowerShell),
                 })
        {
            var result = await Run(new RunShellCommandTool(shell), new { command }, Context(Api, claims, shell: shell));
            Assert.True(result.Output.StartsWith("Error: old.css is being changed by another agent, “UI”. The command was not run.", StringComparison.Ordinal),
                $"{command}: {result.Output}");
        }
        Assert.Equal("x", Text("old.css"));
        var reading = await Context(Api, claims).CommandRefusalAsync("cat old.css | grep x", _root.Path, default);
        Assert.Null(reading.Refusal);
    }

    [Fact]
    public async Task WhatACommandChangesIsClaimed()
    {
        var claims = AtWork();
        var answer = await Context(Ui, claims).CommandRefusalAsync("touch made.txt && sed -i '' 's/a/b/' page.html", _root.Path, default);
        Assert.Null(answer.Refusal);
        Assert.Null(answer.Note);
        Assert.Equal(new HashSet<string> { "made.txt", "page.html" }, claims.Working[0].Files.ToHashSet());
    }

    [Fact]
    public async Task APatchToAnothersFileIsRefused()
    {
        var claims = AtWork();
        claims.TakeNow([P("a.txt")], Ui);
        var tool = new PluginTool("patch", new PluginToolSpec("apply_patch", "", null, "true", RequiresApproval: false));
        var patch = """{"patch":"*** Begin Patch\n*** Update File: a.txt\n@@\n-x\n+y\n*** End Patch"}""";
        var result = await tool.ExecuteAsync(patch, Context(Api, claims), CancellationToken.None);
        Assert.StartsWith("Error: a.txt is being changed by another agent", result.Output);
    }

    [Fact]
    public async Task WithoutClaimsNothingChanges()
    {
        var plain = Context(Main, null);
        var result = await Run(new WriteFileTool(), new { file_path = "a.txt", content = "x" }, plain);
        Assert.False(result.Output.StartsWith("Error", StringComparison.Ordinal), result.Output);
        Assert.Null((await plain.CommandRefusalAsync("git reset --hard", _root.Path, default)).Refusal);
    }

    // MARK: Git commands that change the whole folder

    [Fact]
    public async Task ASubagentLeavesTheFolderAloneWhileOthersWorkInIt()
    {
        Directory.CreateDirectory(_root[".git"]);
        Directory.CreateDirectory(_root["Sources"]);
        var claims = AtWork();
        foreach (var command in new[] { "git stash", "git checkout main", "cd Sources && git add -A && git commit -m x", "git commit -am 'wip'", "git pull" })
        {
            var answer = await Context(Api, claims).CommandRefusalAsync(command, _root.Path, default);
            var output = answer.Refusal?.Output ?? throw new Xunit.Sdk.XunitException(command);
            Assert.StartsWith("Error: `git ", output);
            Assert.Contains("“UI”", output);
            Assert.Contains("main agent", output);
        }
        foreach (var command in new[] { "git status", "git diff", "git log --oneline", "git add a.cs", "git commit -m x -- a.cs", "git stash list" })
            Assert.Null((await Context(Api, claims).CommandRefusalAsync(command, _root.Path, default)).Refusal);
        // In PowerShell too.
        Assert.NotNull((await Context(Api, claims, shell: PowerShell).CommandRefusalAsync("Set-Location Sources; git stash", _root.Path, default)).Refusal);
        // Alone, it may.
        claims.End(Ui);
        Assert.Null((await Context(Api, claims).CommandRefusalAsync("git stash", _root.Path, default)).Refusal);
    }

    [Fact]
    public async Task TheMainAgentIsRefusedOnlyWhatThrowsWorkAway()
    {
        Directory.CreateDirectory(_root[".git"]);
        var claims = AtWork();
        claims.Begin(Main, _root.Path);
        foreach (var command in new[] { "git reset --hard HEAD~1", "git stash", "git checkout -- .", "git restore .", "git clean -fd", "git checkout -f main" })
        {
            var output = (await Context(Main, claims).CommandRefusalAsync(command, _root.Path, default)).Refusal?.Output
                         ?? throw new Xunit.Sdk.XunitException(command);
            Assert.Contains("“UI”, “API layer”", output);
            Assert.Contains("The command was not run.", output);
        }
        var commit = await Context(Main, claims).CommandRefusalAsync("git commit -am done", _root.Path, default);
        Assert.Null(commit.Refusal);
        Assert.Contains("“UI”, “API layer”", commit.Note ?? "");
        claims.End(Ui);
        claims.End(Api);
        var alone = await Context(Main, claims).CommandRefusalAsync("git reset --hard", _root.Path, default);
        Assert.Null(alone.Refusal);
        Assert.Null(alone.Note);
    }

    [Fact]
    public async Task AChatIsntToldToWaitForAnotherChatsAgents()
    {
        Directory.CreateDirectory(_root[".git"]);
        var elsewhere = new Claimant("chat:2", "the main agent", "2", IsSubagent: false);
        var output = (await Context(elsewhere, AtWork()).CommandRefusalAsync("git stash", _root.Path, default)).Refusal?.Output ?? "";
        Assert.Contains("“UI” (in another chat)", output);
        Assert.DoesNotContain("agent_stop", output);
        Assert.EndsWith("or tell the user.", output);
    }

    [Fact]
    public async Task AnAgentMayTakeBackItsOwnFileButNotAnothers()
    {
        Directory.CreateDirectory(_root[".git"]);
        _root.Write("mine.cs", "x");
        _root.Write("theirs.cs", "x");
        var claims = AtWork();
        claims.TakeNow([P("theirs.cs")], Ui);
        foreach (var command in new[] { "git checkout -- mine.cs", "git restore mine.cs", "git checkout HEAD -- mine.cs" })
            Assert.Null((await Context(Api, claims).CommandRefusalAsync(command, _root.Path, default)).Refusal);
        var output = (await Context(Api, claims).CommandRefusalAsync("git checkout -- theirs.cs", _root.Path, default)).Refusal?.Output ?? "";
        Assert.StartsWith("Error: theirs.cs is being changed by another agent, “UI”", output);
    }

    [Fact]
    public async Task OnlyAgentsInTheSameWorkingTreeCount()
    {
        Directory.CreateDirectory(_root["one/.git"]);
        Directory.CreateDirectory(_root["two/.git"]);
        var claims = new WorkspaceClaims();
        claims.Begin(Ui, _root["one"]);
        claims.Begin(Api, _root["two"]);
        var tools = Context(Api, claims);
        Assert.Null((await tools.CommandRefusalAsync("git stash", _root["two"], default)).Refusal);
        Assert.NotNull((await tools.CommandRefusalAsync("git -C ../one stash", _root["two"], default)).Refusal);
    }

    /// <summary>The chat's own agent waits for a subagent it called, but works next to one in the background.</summary>
    [Fact]
    public void TheMainAgentIsInTheWayOnlyWhenItWorksToo()
    {
        var claims = new WorkspaceClaims();
        claims.Begin(Main, _root.Path);
        claims.Begin(Ui, _root.Path);
        Assert.Empty(claims.OthersWorkingIn(Ui, _root.Path));
        claims.Begin(Api, _root.Path, background: true);
        Assert.Equal([Main, Ui], claims.OthersWorkingIn(Api, _root.Path));
        Assert.Equal([Ui, Api], claims.OthersWorkingIn(Main, _root.Path));
    }
}
