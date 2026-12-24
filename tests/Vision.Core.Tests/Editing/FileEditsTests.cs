using System.Text.Json;

namespace Vision.Core.Tests;

/// <summary>Ported from ChatMetaTests.swift: the files a chat's tool calls created, edited or deleted, and the Changed Files
/// panel's rows. Windows paths throughout; they read the same on any machine.</summary>
public sealed class FileEditsTests
{
    private static FileEdit Edit(string path, FileEditOperation op, int? added = null, int? removed = null) => new(path, op, added, removed);

    [Fact]
    public void EditCountsTheLinesThatChanged()
    {
        var args = JsonSerializer.Serialize(new { file_path = "a.cs", old_string = "one\ntwo\nthree", new_string = "one\nTWO\nthree\nfour" });
        var edits = FileEdits.Edits("edit", args, "Edited a.cs: replaced 1 occurrence.",
            [new FileChange(@"C:\repo\a.cs", FileChangeKind.Modified)], @"C:\repo");
        Assert.Equal([Edit(@"C:\repo\a.cs", FileEditOperation.Modified, 2, 1)], edits);
    }

    [Fact]
    public void ReplaceAllMultipliesByTheOccurrences()
    {
        var args = """{"file_path":"a","old_string":"x","new_string":"y","replace_all":true}""";
        var edits = FileEdits.Edits("edit", args, "Edited a: replaced 3 occurrences.",
            [new FileChange(@"C:\r\a", FileChangeKind.Modified)], @"C:\r");
        Assert.Equal(3, edits[0].Added);
        Assert.Equal(3, edits[0].Removed);
    }

    [Fact]
    public void WriteFileKnowsNewFromOverwritten()
    {
        var args = """{"file_path":"n.txt","content":"a\nb\nc\n"}""";
        Assert.Equal([Edit(@"C:\r\n.txt", FileEditOperation.Created, 3, 0)],
            FileEdits.Edits("write_file", args, "Wrote", [new FileChange(@"C:\r\n.txt", FileChangeKind.Created)], @"C:\r"));
        Assert.Equal([Edit(@"C:\r\n.txt", FileEditOperation.Modified, 3)],
            FileEdits.Edits("write_file", args, "Wrote", [new FileChange(@"C:\r\n.txt", FileChangeKind.Modified)], @"C:\r"));
    }

    [Fact]
    public void AFailedWriteChangesNothing()
    {
        var args = """{"file_path":"n.txt","content":"a"}""";
        Assert.Empty(FileEdits.Edits("write_file", args, "Error: no", [], @"C:\r"));
        Assert.Empty(FileEdits.OfFinishedCall("write_file", args, "Error: no", ok: false, [], @"C:\r", ShellKind.PowerShell));
        // What a failed call reports itself (a subagent stopped half way) still counts — but nothing its arguments say.
        Assert.Equal([Edit(@"C:\r\n.txt", FileEditOperation.Created, null, 0)],
            FileEdits.OfFinishedCall("write_file", args, "Error: no", ok: false,
                [new FileChange(@"C:\r\n.txt", FileChangeKind.Created)], @"C:\r", ShellKind.PowerShell));
        // A tool that isn't a file tool and reported nothing: nothing to read.
        Assert.Empty(FileEdits.OfFinishedCall("read_file", """{"file_path":"n.txt"}""", "1 | a", ok: true, [], @"C:\r", ShellKind.PowerShell));
    }

    [Fact]
    public void FilesAnyToolReportsCountWithoutLineCounts()
    {
        var edits = FileEdits.OfFinishedCall("plugin_tool", "{}", "done", ok: true,
            [new FileChange(@"C:\r\gen.cs", FileChangeKind.Created)], @"C:\r", ShellKind.PowerShell);
        Assert.Equal([Edit(@"C:\r\gen.cs", FileEditOperation.Created)], edits);
        // What git saw a command change joins what its text says, once per file.
        var shell = FileEdits.Edits("run_shell_command", """{"command":"Remove-Item old.txt; .\\build.ps1"}""", "ok",
            [new FileChange(@"c:\r\OLD.txt", FileChangeKind.Deleted), new FileChange(@"C:\r\out\app.dll", FileChangeKind.Modified)],
            @"C:\r", ShellKind.PowerShell);
        Assert.Equal([Edit(@"C:\r\old.txt", FileEditOperation.Deleted), Edit(@"C:\r\out\app.dll", FileEditOperation.Modified)], shell);
    }

    /// <summary>The edits of a bash command, given what was seen of its files before and after it.</summary>
    private static IReadOnlyList<FileEdit> Ran(string command, IReadOnlyList<FileChange> changes, params string[] looked) =>
        FileEdits.OfFinishedCall("run_shell_command", JsonSerializer.Serialize(new { command }), "Command exited with code 1.", ok: true, changes, @"C:\r",
            ShellKind.Bash, looked);

    [Fact]
    public void ACommandIsBelievedOnlyAsFarAsTheDiskBearsItOut()
    {
        // It failed, or the file wasn't there: nothing was deleted.
        Assert.Empty(Ran("rm missing.txt", [], @"C:\r\missing.txt"));
        // The files nobody looked at are still taken at the command's word.
        Assert.Equal([Edit(@"C:\r\b.txt", FileEditOperation.Deleted)], Ran("rm a.txt b.txt", [], @"C:\r\a.txt"));
        // A redirection may have made its file.
        Assert.Equal([Edit(@"C:\r\new.txt", FileEditOperation.Created)],
            Ran("echo x > new.txt", [new FileChange(@"C:\r\new.txt", FileChangeKind.Created)], @"C:\r\new.txt"));
        // `touch` of a file that is there makes nothing.
        Assert.Empty(Ran("touch a.txt", [], @"c:\R\A.txt"));
        // Into a folder: the file in it, not the folder.
        Assert.Equal([Edit(@"C:\r\a.txt", FileEditOperation.Deleted), Edit(@"C:\r\dir\a.txt", FileEditOperation.Created)],
            Ran("mv a.txt dir", [new FileChange(@"C:\r\a.txt", FileChangeKind.Deleted), new FileChange(@"C:\r\dir\a.txt", FileChangeKind.Created)],
                @"C:\r\a.txt", @"C:\r\dir\a.txt"));
        Assert.Empty(Ran("mv missing.txt dir", [], @"C:\r\missing.txt", @"C:\r\dir\missing.txt"));
        // (A name that only begins like another isn't in it.)
        Assert.Equal([Edit(@"C:\r\dir", FileEditOperation.Deleted)], Ran("rm -r dir", [], @"C:\r\dir2\a.txt"));
    }

    [Fact]
    public void WithoutALookBeforehandWhatIsThereNowStillCounts()
    {
        using var root = new TempDirectory("vision-edits");
        root.Write("dir/a.txt", "x");
        root.Write("kept.txt", "x");
        IReadOnlyList<FileEdit> Edits(string command) =>
            FileEdits.OfFinishedCall("run_shell_command", JsonSerializer.Serialize(new { command }), "", ok: true, [], root.Path, ShellKind.Bash);
        Assert.Equal([FileEdits.Resolve("a.txt", root.Path)], Edits("mv a.txt dir").Select(e => e.Path)); // not the folder
        Assert.Empty(Edits("rm kept.txt")); // still there
        Assert.Single(Edits("rm gone.txt"));
    }

    [Fact]
    public async Task TheToolsSayWhatTheySaw()
    {
        using var tools = new ToolTestContext();
        using var data = new TempDirectory("vision-checkpoints");
        var recorder = new TurnRecorder(new CheckpointStore(data["checkpoints"]), "chat-1", "turn-1", tools.Root.Path, "x");
        tools.Root.Write("a.txt", "one\ntwo\nthree\n");
        // A whole file written over another: the lines that changed, not all of them.
        var arguments = JsonSerializer.Serialize(new { file_path = "a.txt", content = "one\n2\nthree\nfour\n" });
        var wrote = await new WriteFileTool().ExecuteAsync(arguments, tools.Context, default);
        var edit = Assert.Single(FileEdits.OfFinishedCall("write_file", arguments, wrote.Output, true, wrote.Files, tools.Root.Path, ShellKind.Bash, wrote.Looked, wrote.Lines));
        Assert.Equal((FileEditOperation.Modified, 2, 1), (edit.Operation, edit.Added, edit.Removed));
        arguments = JsonSerializer.Serialize(new { file_path = "b.txt", content = "one\ntwo\n" });
        wrote = await new WriteFileTool().ExecuteAsync(arguments, tools.Context, default);
        edit = Assert.Single(FileEdits.OfFinishedCall("write_file", arguments, wrote.Output, true, wrote.Files, tools.Root.Path, ShellKind.Bash, wrote.Looked, wrote.Lines));
        Assert.Equal((FileEditOperation.Created, 2, 0), (edit.Operation, edit.Added, edit.Removed));

        // (`rm` is a command of every shell the tool runs in but cmd, which is never the default.)
        arguments = JsonSerializer.Serialize(new { command = "rm missing.txt" });
        var ran = await new RunShellCommandTool().ExecuteAsync(arguments, tools.Context with { Checkpoint = recorder }, default);
        Assert.Equal([Path.GetFullPath(tools.Root["missing.txt"])], ran.Looked);
        Assert.Empty(FileEdits.OfFinishedCall("run_shell_command", arguments, ran.Output, true, ran.Files, tools.Context.Workspace, tools.Context.Shell.Kind, ran.Looked, ran.Lines));
    }

    [Fact]
    public void ClaudeCodeCallsAreReadToo()
    {
        var multi = System.Text.Json.Nodes.JsonNode.Parse(
            """{"file_path":"C:\\r\\a.cs","edits":[{"old_string":"a","new_string":"b\nc"},{"old_string":"x\ny","new_string":""}]}""");
        Assert.Equal([Edit(@"C:\r\a.cs", FileEditOperation.Modified, 2, 3)],
            FileEdits.OfClaudeCodeCall("MultiEdit", multi, "ok", true, [new FileChange(@"C:\r\a.cs", FileChangeKind.Modified)], @"C:\r"));
        Assert.Equal([Edit(@"C:\r\a.txt", FileEditOperation.Deleted)],
            FileEdits.OfClaudeCodeCall("PowerShell", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"Remove-Item a.txt"}"""), "", true, [], @"C:\r"));
        Assert.Equal([Edit(@"C:\r\b.txt", FileEditOperation.Deleted)],
            FileEdits.OfClaudeCodeCall("Bash", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"rm b.txt"}"""), "", true, [], @"C:\r"));
        Assert.Equal([Edit(@"C:\r\n.txt", FileEditOperation.Created, 1, 0)],
            FileEdits.OfClaudeCodeCall("Write", System.Text.Json.Nodes.JsonNode.Parse("""{"file_path":"n.txt","content":"x"}"""), "ok", true,
                [new FileChange(@"C:\r\n.txt", FileChangeKind.Created)], @"C:\r"));
        // A Write over an existing file: its result has the lines.
        var written = System.Text.Json.Nodes.JsonNode.Parse(
            """{"type":"update","filePath":"C:\\r\\n.txt","structuredPatch":[{"oldStart":1,"lines":[" a","-b","+c","+d"]}]}""");
        Assert.Equal([Edit(@"C:\r\n.txt", FileEditOperation.Modified, 2, 1)],
            FileEdits.OfClaudeCodeCall("Write", System.Text.Json.Nodes.JsonNode.Parse("""{"file_path":"n.txt","content":"a\nc\nd"}"""), "ok", true,
                [new FileChange(@"C:\r\n.txt", FileChangeKind.Modified)], @"C:\r", lines: ClaudeCodeTools.Rewritten("Write", written)));
        Assert.Null(ClaudeCodeTools.Rewritten("Write", System.Text.Json.Nodes.JsonNode.Parse("""{"type":"create","structuredPatch":[]}""")));
        Assert.Empty(FileEdits.OfClaudeCodeCall("Read", null, "1 | a", true, [], @"C:\r"));
        Assert.Empty(FileEdits.OfClaudeCodeCall("Bash", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"rm b.txt"}"""), "Error", false, [], @"C:\r"));
    }

    [Fact]
    public void PatchesAreRead()
    {
        var patch = """
            *** Begin Patch
            *** Add File: new.txt
            +hello
            +world
            *** Update File: main.cs
            @@
            -var a = 1;
            +var a = 2;
            +var b = 3;
            *** Delete File: dead.cs
            *** End Patch
            """;
        Assert.Equal([
            Edit(@"C:\r\new.txt", FileEditOperation.Created, 2, 0),
            Edit(@"C:\r\main.cs", FileEditOperation.Modified, 2, 1),
            Edit(@"C:\r\dead.cs", FileEditOperation.Deleted),
        ], FileEdits.PatchEdits(patch, @"C:\r"));
        // From a call's arguments too, CR LF and all.
        var args = JsonSerializer.Serialize(new { input = patch.Replace("\n", "\r\n") });
        Assert.Equal(3, FileEdits.Edits("apply_patch", args, "ok", [], @"C:\r").Count);
    }

    [Fact]
    public void AMovedFileInAPatchIsDeletedAndCreated()
    {
        var patch = "*** Begin Patch\n*** Update File: old.cs\n*** Move to: src/new.cs\n@@\n-a\n+b\n*** End Patch";
        Assert.Equal([
            Edit(@"C:\r\old.cs", FileEditOperation.Deleted),
            Edit(@"C:\r\src\new.cs", FileEditOperation.Created, 1, 1),
        ], FileEdits.PatchEdits(patch, @"C:\r"));
    }

    [Fact]
    public void OlderRowsFallBackToTheirPreview()
    {
        Assert.Equal([Edit(@"C:\r\src\a.cs", FileEditOperation.Modified)], FileEdits.Fallback("edit", @"src\a.cs", @"C:\r"));
        Assert.Equal([Edit(@"C:\r\x.txt", FileEditOperation.Deleted)], FileEdits.Fallback("run_shell_command", "rm x.txt", @"C:\r"));
        Assert.Equal([Edit(@"C:\r\x.txt", FileEditOperation.Deleted)],
            FileEdits.Fallback("run_shell_command", "Remove-Item x.txt", @"C:\r", ShellKind.PowerShell));
        Assert.Empty(FileEdits.Fallback("read_file", "a.cs", @"C:\r"));
        Assert.Empty(FileEdits.Fallback("edit", "edit", @"C:\r"));
    }

    [Fact]
    public void PathsResolveAgainstTheFolder()
    {
        Assert.Equal(@"C:\repo\src\a.cs", FileEdits.Resolve(@"src\a.cs", @"C:\repo"));
        Assert.Equal(@"C:\repo\src\a.cs", FileEdits.Resolve("src/a.cs", @"C:\repo\"));
        Assert.Equal(@"C:\other\b.cs", FileEdits.Resolve(@"..\other\.\b.cs", @"C:\repo"));
        Assert.Equal(@"C:\top.txt", FileEdits.Resolve(@"\top.txt", @"C:\repo"));
        Assert.Equal(@"D:\x\y.txt", FileEdits.Resolve("D:/x/y.txt", @"C:\repo"));
        Assert.Equal(@"\\server\share\docs\a.md", FileEdits.Resolve(@"\\server\share\docs\..\docs\a.md", @"C:\repo"));
        Assert.Equal("/r/src/a.swift", FileEdits.Resolve("src/a.swift", "/r"));
        Assert.Equal("a.cs", FileEdits.Resolve("a.cs", null));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.StartsWith(home.TrimEnd('\\', '/'), FileEdits.Resolve(@"~\notes.md", @"C:\repo"));
    }

    [Fact]
    public void DisplayPathIsRelativeToTheProject()
    {
        Assert.Equal(@"src\a.cs", FileEdits.DisplayPath(@"C:\repo\src\a.cs", @"C:\repo"));
        Assert.Equal(@"src\a.cs", FileEdits.DisplayPath(@"c:\REPO\src\a.cs", @"C:\repo\"));
        Assert.Equal(@"C:\repository\a.cs", FileEdits.DisplayPath(@"C:\repository\a.cs", @"C:\repo"));
        Assert.Equal("Sources/a.swift", FileEdits.DisplayPath("/repo/Sources/a.swift", "/repo"));
        Assert.Equal("src", FileEdits.FolderOf(@"src\a.cs"));
        Assert.Equal("", FileEdits.FolderOf("a.cs"));
        Assert.Equal("a.cs", FileEdits.NameOf(@"C:\repo\src\a.cs"));
    }

    [Fact]
    public void SummarizeMergesPerFileAndFiltersByPrompt()
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(0);
        FileEditRecord[] records =
        [
            new(Edit(@"C:\r\a", FileEditOperation.Created, 10, 0), "p1", t),
            new(Edit(@"C:\r\a", FileEditOperation.Modified, 2, 1), "p2", t.AddSeconds(5)),
            new(Edit(@"C:\r\b", FileEditOperation.Modified), "p2", t.AddSeconds(6)),
            new(Edit(@"C:\r\c", FileEditOperation.Modified, 1, 1), "p1", t.AddSeconds(1)),
            new(Edit(@"C:\r\c", FileEditOperation.Deleted), "p2", t.AddSeconds(7)),
        ];
        var whole = FileEdits.Summarize(records, null);
        Assert.Equal([@"C:\r\c", @"C:\r\b", @"C:\r\a"], whole.Select(r => r.Path)); // most recently touched first
        var a = whole.Single(r => r.Path == @"C:\r\a");
        Assert.Equal(FileEditOperation.Created, a.Operation); // new in this chat, edited since
        Assert.Equal(12, a.Added);
        Assert.Equal(1, a.Removed);
        Assert.Equal(2, a.Touches);
        Assert.Equal(FileEditOperation.Deleted, whole.Single(r => r.Path == @"C:\r\c").Operation);
        Assert.Null(whole.Single(r => r.Path == @"C:\r\b").Added);

        var latest = FileEdits.Summarize(records, "p2");
        Assert.Equal([@"C:\r\a", @"C:\r\b", @"C:\r\c"], latest.Select(r => r.Path).Order(StringComparer.Ordinal));
        Assert.Equal(FileEditOperation.Modified, latest.Single(r => r.Path == @"C:\r\a").Operation);
        Assert.Equal(2, latest.Single(r => r.Path == @"C:\r\a").Added);
        Assert.Empty(FileEdits.Summarize(records, "p3"));
    }

    [Fact]
    public void AWindowsPathIsOneFileInAnyCase()
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(0);
        var rows = FileEdits.Summarize([
            new(Edit(@"C:\Repo\Main.cs", FileEditOperation.Modified, 1, 0), "p", t),
            new(Edit(@"c:\repo\main.cs", FileEditOperation.Modified, 2, 1), "p", t.AddSeconds(1)),
        ], null);
        var row = Assert.Single(rows);
        Assert.Equal(3, row.Added);
        Assert.Equal(2, row.Touches);
    }

    [Fact]
    public void DeletedThenWrittenAgainIsEdited()
    {
        Assert.Equal(FileEditOperation.Modified, FileEdits.Merged(FileEditOperation.Deleted, FileEditOperation.Created));
        Assert.Equal(FileEditOperation.Deleted, FileEdits.Merged(FileEditOperation.Created, FileEditOperation.Deleted));
        Assert.Equal(FileEditOperation.Created, FileEdits.Merged(FileEditOperation.Created, FileEditOperation.Modified));
    }

    [Fact]
    public void LineDelta()
    {
        Assert.Equal(0, FileEdits.LineCount(""));
        Assert.Equal(1, FileEdits.LineCount("a\n"));
        Assert.Equal(2, FileEdits.LineCount("a\nb"));
        Assert.Equal(2, FileEdits.LineCount("a\r\nb\r\n"));
        Assert.Equal((2, 0), FileEdits.LineDelta("", "x\ny\n"));
        // Blocks too big to diff cheaply count every line.
        var big = string.Join("\n", Enumerable.Range(0, 400));
        Assert.Equal((400, 400), FileEdits.LineDelta(big, big));
    }

    [Fact]
    public void EditsKeepTheMacsJson()
    {
        var edit = Edit(@"C:\x.cs", FileEditOperation.Modified, 2, 1);
        var json = JsonSerializer.Serialize(edit);
        Assert.Equal("""{"path":"C:\\x.cs","operation":"modified","added":2,"removed":1}""", json);
        Assert.Equal(edit, JsonSerializer.Deserialize<FileEdit>(json));
        Assert.Equal("""{"path":"/a","operation":"deleted"}""", JsonSerializer.Serialize(Edit("/a", FileEditOperation.Deleted)));
        // One a later build wrote (an operation this one doesn't know) drops alone.
        var list = FileEdit.ListFromJson(System.Text.Json.Nodes.JsonNode.Parse(
            """[{"path":"/a","operation":"renamed"},{"path":"/b","operation":"created","added":1,"removed":0},{"operation":"deleted"}]"""));
        Assert.Equal([Edit("/b", FileEditOperation.Created, 1, 0)], list);
        Assert.Equal(["Created", "Edited", "Deleted"], new[] { FileEditOperation.Created, FileEditOperation.Modified, FileEditOperation.Deleted }.Select(o => o.Label()));
        Assert.Equal(["A", "M", "D"], new[] { FileEditOperation.Created, FileEditOperation.Modified, FileEditOperation.Deleted }.Select(o => o.Letter()));
    }
}
