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
