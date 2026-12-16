using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Chat metadata (Vision for macOS 0.22, ChatMetaHostTests.swift) end to end through AgentHost against a fake model server:
/// a turn's footer (tokens, speed, timing) on its last reply, kept in the log so a reopened chat shows it, and the changed-files
/// panel's rows for the latest prompt and the whole chat.</summary>
public sealed class ChatMetaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-chatmeta-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public ChatMetaTests()
    {
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(ProjectPath);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    private string ProjectPath => Path.Combine(_dir, "main");

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.MemoryEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
        };
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<MessageEntryVM> Replies(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).ToList();

    [Fact]
    public void ATurnsLastReplyCarriesItsFooterAndKeepsItWhenTheChatIsReopened() => UiThread.Run(async () =>
    {
        var file = Path.Combine(ProjectPath, "notes.md");
        File.WriteAllText(file, "v1\n");
        _server.Reset((_, n) => n == 1
            ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "notes.md", content = "v2\n" }))
            : new FakeReply.Text("Updated the notes."));
        var host = MakeHost();
        host.AdoptProject(ProjectPath);
        string id;
        try
        {
            var vm = host.NewSession(ProjectPath);
            id = vm.Id;
            host.Send("update the notes", vm.Id);
            await WaitUntil("the footer", () => !vm.Running && Replies(vm).Any(r => r.HasStats));

            var reply = Replies(vm).Single(r => r.HasStats);
            Assert.Equal("Updated the notes.", reply.Text);
            var stats = reply.Stats!;
            // The tool call's reply reported no usage (estimated), the answer reported 20 tokens: the whole count is marked "~".
            Assert.False(stats.TokensReported);
            Assert.True(stats.OutputTokens >= 20);
            Assert.StartsWith("~", reply.StatsLine, StringComparison.Ordinal);
            Assert.Contains("for the whole turn, tools included", reply.StatsTip, StringComparison.Ordinal);
            Assert.Equal(stats, AgentHost.LogRows(vm.Entries, vm.Id).Last(r => r.Kind == "assistant").Stats);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }

        // A reopened chat shows the footer again, read from its log.
        var reopened = MakeHost();
        var again = reopened.Session(id)!;
        reopened.Hydrate(again);
        Assert.True(Assert.Single(Replies(again), r => r.Text == "Updated the notes.").HasStats);
    });

    [Fact]
    public void ARunThatWritesNoReplyLeavesTheEarlierRepliesFooterWhereItWas() => UiThread.Run(async () =>
    {
        File.WriteAllText(Path.Combine(ProjectPath, "notes.md"), "v1\n");
        _server.Reset((_, _) => new FakeReply.Text("First answer."));
        var host = MakeHost();
        host.AdoptProject(ProjectPath);
        string id;
        GenerationStats first;
        try
        {
            var vm = host.NewSession(ProjectPath);
            id = vm.Id;
            host.Send("hello", vm.Id);
            await WaitUntil("the first footer", () => !vm.Running && Replies(vm).Any(r => r.HasStats));
            var answer = Replies(vm).Single(r => r.HasStats);
            first = answer.Stats!;

            // The second prompt's run only reads a file and ends with an empty reply: it has no reply to put a footer on.
            _server.Reset((_, n) => n == 1 ? new FakeReply.ToolCall("read_file", """{"file_path":"notes.md"}""") : new FakeReply.Text(""));
            host.Send("look at the notes", vm.Id);
            await WaitUntil("second turn done", () => !vm.Running && _server.Seen.Count >= 2);

            Assert.Same(first, answer.Stats);
            Assert.Single(Replies(vm), r => r.HasStats);
            // The log agrees with the screen: the footer is on the first reply's row and no other.
            var rows = AgentHost.LogRows(vm.Entries, vm.Id).Where(r => r.Kind == "assistant").ToList();
            Assert.Equal(first, Assert.Single(rows, r => r.Stats is not null).Stats);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }

        // Reopened, the chat shows the one footer, on the first reply.
        var reopened = MakeHost();
        var again = reopened.Session(id)!;
        reopened.Hydrate(again);
        var footed = Assert.Single(Replies(again), r => r.HasStats);
        Assert.Equal(("First answer.", first), (footed.Text, footed.Stats));
    });

    [Fact]
    public void TheChangedFilesPanelKeepsTheSelectedFileWhileTheAgentWrites() => UiThread.Run(async () =>
    {
        var notes = Path.GetFullPath(Path.Combine(ProjectPath, "notes.md"));
        var todo = Path.GetFullPath(Path.Combine(ProjectPath, "todo.md"));
        File.WriteAllText(notes, "v1\n");
        FakeReply Write(string file, string content) => new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = file, content }));
        _server.Reset((_, n) => n == 1 ? Write("notes.md", "v2\n") : new FakeReply.Text("Updated."));
        var host = MakeHost();
        host.AdoptProject(ProjectPath);
        try
        {
            var vm = host.NewSession(ProjectPath);
            host.SelectedId = vm.Id;
            async Task Turn(string prompt)
            {
                host.Send(prompt, vm.Id);
                await WaitUntil("turn done", () => !vm.Running && _server.Seen.Count >= 2);
            }
            await Turn("update the notes");
            var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
            model.Config.ChangedFilesWholeChat = true;
            var panel = new Vision.App.Views.ChangedFilesPanel(model);
            async Task Refreshed(Func<IReadOnlyList<ChangedFile>, bool> done)
            {
                panel.Refresh();
                await WaitUntil("the panel's rows", () => done(panel.SelfTestRows));
            }
            await Refreshed(rows => rows.Count == 1);
            panel.SelectForTesting(notes);
            var selected = panel.SelectedForTesting;
            Assert.NotNull(selected);
            await WaitUntil("the diff", () => panel.DiffStampForTesting.StartsWith(notes + "|", StringComparison.Ordinal));

            // The agent writes the same file again: its row is filled in where it stands — still selected, diff and all.
            _server.Reset((_, n) => n == 1 ? Write("notes.md", "v3\n") : new FakeReply.Text("Again."));
            await Turn("once more");
            await Refreshed(rows => rows.Single().Turns == 2);
            Assert.Same(selected, panel.SelectedForTesting);

            // Another file: the list is filled again, and notes.md stays selected.
            _server.Reset((_, n) => n == 1 ? Write("todo.md", "- a\n") : new FakeReply.Text("Added."));
            await Turn("add a todo");
            await Refreshed(rows => rows.Count == 2);
            Assert.Equal(notes, Assert.IsType<ChangedFile>(panel.SelectedForTesting?.Tag).Path);
            Assert.StartsWith(notes + "|", panel.DiffStampForTesting, StringComparison.Ordinal);
            Assert.Contains(panel.SelfTestRows, r => r.Path == todo);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void TheChangedFilesPanelAddsUpTheLatestPromptOrTheWholeChat() => UiThread.Run(async () =>
    {
        var file = Path.Combine(ProjectPath, "notes.md");
        File.WriteAllText(file, "v1\n");
        _server.Reset((_, n) => n == 1
            ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "notes.md", content = "v2\nmore\n" }))
            : new FakeReply.Text("Updated the notes."));
        var host = MakeHost();
        host.AdoptProject(ProjectPath);
        try
        {
            var vm = host.NewSession(ProjectPath);
            host.Send("update the notes", vm.Id);
            await WaitUntil("turn done", () => !vm.Running && _server.Seen.Count >= 2);

            var latest = Assert.Single(await host.ChangedFilesAsync(vm, ChangedFilesScope.LatestPrompt));
            Assert.Equal(Path.GetFullPath(file), latest.Path);
            Assert.Equal((CheckpointChange.Modified, "+2 −1"), (latest.Change, latest.Counts));
            Assert.Contains("+more", ChangedFiles.Diff(host.Checkpoints, latest, vm.WorkspacePath), StringComparison.Ordinal);

            // A prompt that changes nothing: the latest prompt has no files; the whole chat still has the first one's.
            _server.Reset((_, _) => new FakeReply.Text("Nothing to change."));
            var seen = _server.Seen.Count;
            host.Send("anything else?", vm.Id);
            await WaitUntil("second turn done", () => !vm.Running && _server.Seen.Count > seen);
            Assert.Empty(await host.ChangedFilesAsync(vm, ChangedFilesScope.LatestPrompt));
            Assert.Single(await host.ChangedFilesAsync(vm, ChangedFilesScope.WholeChat));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
