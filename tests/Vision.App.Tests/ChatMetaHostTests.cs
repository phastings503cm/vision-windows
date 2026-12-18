using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Ported from ChatMetaHostTests.swift: times, reply footers and the Changed Files panel on the app's side — what the
/// log keeps, what a chat rebuilds when it loads, and what the panel lists — end to end through AgentHost against a fake
/// model server where it matters.</summary>
public sealed class ChatMetaHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-meta-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public ChatMetaHostTests()
    {
        Directory.CreateDirectory(_dir);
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

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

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

    private void Run(Func<AgentHost, Task> body) => UiThread.Run(async () =>
    {
        var host = MakeHost();
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static FileEdit Edit(string path, FileEditOperation op, int? added = null, int? removed = null) => new(path, op, added, removed);

    // MARK: Times

    [Fact]
    public void ARowWithoutATimeShowsNone()
    {
        var stamp = new StampConverter();
        Assert.Equal("", stamp.Convert(TranscriptStamp.Unknown, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.Null(stamp.Convert(TranscriptStamp.Unknown, typeof(object), "full", CultureInfo.CurrentCulture)); // no tooltip at all
        var now = DateTimeOffset.Now;
        Assert.Equal(Formatting.Stamp(now), stamp.Convert(now, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.False(new MessageEntryVM(MessageRole.User, "hi", at: TranscriptStamp.Unknown).HasTime);
        Assert.True(new MessageEntryVM(MessageRole.User, "hi").HasTime);
    }

    [Fact]
    public void TheSidebarRowSaysWhenTheChatStarted()
    {
        var started = new DateTimeOffset(2026, 10, 2, 18, 42, 5, TimeSpan.Zero);
        Assert.Equal("Fix the build\nStarted " + Formatting.FullStamp(started), SessionVM.RowTooltipFor("Fix the build", started));
        Assert.Equal("Old chat", SessionVM.RowTooltipFor("Old chat", null));
        Assert.Equal("Old chat", SessionVM.RowTooltipFor("Old chat", TranscriptStamp.Unknown));
        Assert.NotNull(new SessionVM("s", "t", null).StartedAt); // a new chat starts now
    }

    [Fact]
    public void AChatKeepsItsStartTimeAcrossARelaunch() => Run(async host =>
    {
        var vm = host.NewSession(Project("p"));
        var started = host.Log.Session(vm.Id)!.StartedAt;
        Assert.NotNull(started);
        await Task.Yield();
        var reopened = MakeHost().Session(vm.Id)!;
        Assert.Equal(started, reopened.StartedAt);
    });

    // MARK: Footers

    [Fact]
    public void StatsLandOnTheAnswer()
    {
        var vm = new SessionVM("s", "t", null);
        vm.AppendMessage(MessageRole.User, "q");
        var answer = vm.AppendMessage(MessageRole.Assistant, "a");
        var stats = new GenerationStats(3, true, 12, 0.2, 1);
        Assert.Equal(answer, vm.CurrentAnswerId);
        vm.SetStats(stats, answer);
        var reply = (MessageEntryVM)vm.Entries[^1];
        Assert.Equal(stats, reply.Stats);
        Assert.True(reply.HasStats);
        Assert.Equal(stats.Summary, reply.StatsSummary);
        // A new prompt: the turn has no answer yet.
        vm.AppendMessage(MessageRole.User, "again");
        Assert.Null(vm.CurrentAnswerId);
        // A message still waiting for the agent's next step doesn't hide the answer before it.
        var second = vm.AppendMessage(MessageRole.Assistant, "b");
        vm.AppendSteering("x", "and this", DateTimeOffset.Now);
        Assert.Equal(second, vm.CurrentAnswerId);
    }

    [Fact]
    public void LogRowsCarryFootersEditsAndSteering()
    {
        var vm = new SessionVM("s", "t", null);
        var edit = Edit(@"C:\r\x", FileEditOperation.Created, 1, 0);
        var stats = new GenerationStats(1, true, null, null, 1);
        vm.AppendMessage(MessageRole.User, "hi");
        vm.AddFinishedTool("c1", "write_file", "x", "Wrote", "Wrote", true, DateTimeOffset.Now);
        ((ToolEntryVM)vm.Entries[^1]).Edits = [edit];
        vm.AppendReadSteering("also this", DateTimeOffset.Now);
        vm.AppendSteering("waiting", "not read yet", DateTimeOffset.Now);
        var answer = vm.AppendMessage(MessageRole.Assistant, "ok");
        vm.SetStats(stats, answer);

        var rows = AgentHost.LogRows(vm.Entries, "s");
        Assert.Equal(["user", "tool", "user", "assistant"], rows.Select(r => r.Kind)); // the message still waiting isn't part of the chat yet
        Assert.Equal([edit], rows[1].Edits!);
        Assert.Null(rows[0].Edits);
        Assert.Equal([false, false, true, false], rows.Select(r => r.Steered));
        Assert.Equal(stats, rows[3].Stats);
        Assert.Equal([0, 1, 2, 3], rows.Select(r => r.Seq));
    }

    [Fact]
    public void ATurnEndsWithItsFooterAndItsFilesAndBothSurviveARelaunch() => Run(async host =>
    {
        var project = Project("main");
        _server.Reset((_, n) => n == 1
            ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "notes.md", content = "one\ntwo\n" }))
            : new FakeReply.Text("Wrote the notes."));
        var vm = host.NewSession(project);
        host.Send("write the notes", vm.Id);
        await WaitUntil("turn done", () => !vm.Running && _server.Seen.Count >= 2);
        await WaitUntil("footer", () => vm.Entries.OfType<MessageEntryVM>().LastOrDefault(m => m.IsAssistant)?.HasStats == true);

        var answer = vm.Entries.OfType<MessageEntryVM>().Last(m => m.IsAssistant);
        Assert.Equal("Wrote the notes.", answer.Text);
        Assert.True(answer.Stats!.OutputTokens > 0);
        var file = Path.Combine(project, "notes.md");
        var tool = vm.Entries.OfType<ToolEntryVM>().Single(t => t.Name == "write_file");
        Assert.Equal([Edit(file, FileEditOperation.Created, 2, 0)], tool.Edits);
        var prompt = vm.Entries.OfType<MessageEntryVM>().First(m => m.IsUser);
        Assert.Equal(prompt.Id, Assert.Single(vm.EditRecords).PromptId);
        Assert.Equal([file], ChangedFilesPanel.Rows(vm, ChangedFilesScope.Latest).Select(r => r.Path));
        Assert.Equal("1 file · +2 −0", ChangedFilesPanel.Totals(ChangedFilesPanel.Rows(vm, ChangedFilesScope.Latest)));

        // The log has both; a relaunch brings both back.
        var rows = host.Log.LoadItems(vm.Id);
        Assert.Equal(answer.Stats, rows.Last(r => r.Kind == "assistant").Stats);
        Assert.Equal(tool.Edits, rows.Single(r => r.Kind == "tool").Edits!);
        var again = MakeHost();
        var reopened = again.Session(vm.Id)!;
        again.Hydrate(reopened);
        Assert.Equal(answer.Stats, reopened.Entries.OfType<MessageEntryVM>().Last(m => m.IsAssistant).Stats);
        Assert.Equal([file], ChangedFilesPanel.Rows(reopened, ChangedFilesScope.Latest).Select(r => r.Path));
    });

    // MARK: The chat's file edits

    [Fact]
    public void FinishedFileToolsFeedThePanelPerPrompt()
    {
        var vm = new SessionVM("s", "t", @"C:\repo");
        var first = vm.AppendMessage(MessageRole.User, "first");
        vm.StartTool("c1", "write_file", "a.txt");
        vm.FinishTool("c1", true, "Wrote", "Wrote");
        vm.RecordToolEdits("c1", [Edit(@"C:\repo\a.txt", FileEditOperation.Created, 2, 0)]);
        Assert.Equal([Edit(@"C:\repo\a.txt", FileEditOperation.Created, 2, 0)], ((ToolEntryVM)vm.Entries[^1]).Edits);
        // A read touches nothing (the engine sends no edits for it).
        vm.StartTool("c2", "read_file", "a.txt");
        vm.FinishTool("c2", true, "1 | 1", "1 | 1");
        vm.RecordToolEdits("c2", []);

        vm.AppendMessage(MessageRole.User, "second");
        vm.StartTool("c3", "run_shell_command", "rm b.txt");
        vm.FinishTool("c3", true, "", "");
        vm.RecordToolEdits("c3", [Edit(@"C:\repo\b.txt", FileEditOperation.Deleted)]);

        Assert.Equal([@"C:\repo\b.txt"], ChangedFilesPanel.Rows(vm, ChangedFilesScope.Latest).Select(r => r.Path));
        Assert.Equal([@"C:\repo\a.txt", @"C:\repo\b.txt"], ChangedFilesPanel.Rows(vm, ChangedFilesScope.Whole).Select(r => r.Path).Order());
        Assert.Equal(first, vm.EditRecords[0].PromptId);
        Assert.Equal("2 files · +2 −0", ChangedFilesPanel.Totals(ChangedFilesPanel.Rows(vm, ChangedFilesScope.Whole)));
        Assert.Equal("1 file", ChangedFilesPanel.Totals(ChangedFilesPanel.Rows(vm, ChangedFilesScope.Latest)));
    }

    [Fact]
    public void RebuildingFromALoadedTimelineKeepsPromptsApart()
    {
        var vm = new SessionVM("s", "t", @"C:\repo");
        vm.AppendMessage(MessageRole.User, "one");
        vm.AddFinishedTool("log-1", "edit", "a.cs", "Edited", "Edited", true, DateTimeOffset.Now);
        ((ToolEntryVM)vm.Entries[^1]).Edits = [Edit(@"C:\repo\a.cs", FileEditOperation.Modified, 1, 1)];
        vm.AppendMessage(MessageRole.User, "two");
        // A row from before edits were kept: its preview still says which file.
        vm.AddFinishedTool("log-3", "write_file", "b.cs", "Wrote", "Wrote", true, DateTimeOffset.Now);
        vm.AddFinishedTool("log-4", "edit", "c.cs", "Error", "Error: x", false, DateTimeOffset.Now);
        vm.RebuildFileEdits(@"C:\repo", ShellKind.PowerShell);
        Assert.Equal(2, vm.EditRecords.Count);
        Assert.Equal([@"C:\repo\b.cs"], ChangedFilesPanel.Rows(vm, ChangedFilesScope.Latest).Select(r => r.Path));
        Assert.Equal(2, ChangedFilesPanel.Rows(vm, ChangedFilesScope.Whole).Count);
    }

    [Fact]
    public void AMessageReadMidTurnStaysPartOfThatTurn()
    {
        var vm = new SessionVM("c", "Work", @"C:\repo");
        vm.AppendMessage(MessageRole.User, "go");
        vm.AddFinishedTool("log-1", "edit", "a.cs", "Edited", "Edited", true, DateTimeOffset.Now);
        ((ToolEntryVM)vm.Entries[^1]).Edits = [Edit(@"C:\repo\a.cs", FileEditOperation.Modified, 1, 1)];
        vm.AppendReadSteering("also b", DateTimeOffset.Now);
        vm.RebuildFileEdits(@"C:\repo", ShellKind.PowerShell);
        Assert.Equal([@"C:\repo\a.cs"], ChangedFilesPanel.Rows(vm, ChangedFilesScope.Latest).Select(r => r.Path));
        Assert.Equal([false, false, true], AgentHost.LogRows(vm.Entries, "c").Select(r => r.Steered));
        Assert.Equal("Read by the agent.", ((MessageEntryVM)vm.Entries[^1]).SteeringNote);
    }

    [Fact]
    public void AMessageSentMidTurnIsLoggedWhenReadAndComesBackAfterARelaunch() => Run(async host =>
    {
        var release = new TaskCompletionSource();
        _server.Reset((_, n) => n == 1 ? new FakeReply.Gated(release.Task, "Working on it.") : new FakeReply.Text("Did both."));
        var vm = host.NewSession(Project("p"));
        host.Send("go", vm.Id);
        await WaitUntil("first request", () => _server.Seen.Count == 1 && vm.Running);
        Assert.NotNull(host.Steer(vm.Id, "also do b"));
        release.SetResult();
        await WaitUntil("turn done", () => !vm.Running && _server.Seen.Count >= 2);
        await WaitUntil("footer", () => host.Log.LoadItems(vm.Id).LastOrDefault()?.Stats is not null);

        var rows = host.Log.LoadItems(vm.Id);
        Assert.DoesNotContain(rows, r => r.Text == "Sent while working — read at the agent's next step.");
        var steered = Assert.Single(rows, r => r.Steered);
        Assert.Equal(("user", "also do b"), (steered.Kind, steered.Text));
        Assert.Equal("Did both.", rows[^1].Text);
        Assert.NotNull(rows[^1].Stats); // the footer goes on the answer after the message

        var again = MakeHost();
        var reopened = again.Session(vm.Id)!;
        again.Hydrate(reopened);
        var bubble = reopened.Entries.OfType<MessageEntryVM>().Single(m => m.Text == "also do b");
        Assert.Equal("Read by the agent.", bubble.SteeringNote);
        Assert.Equal(reopened.Entries.OfType<MessageEntryVM>().First(m => m.IsUser).Id, reopened.LatestPromptId);
    });

    [Fact]
    public void AMessageSentMidTurnIsNoPromptOfItsOwnInABackfilledTimeline() => Run(host =>
    {
        // Chats without a Prompts timeline file are backfilled from their transcript: a logged mid-turn message is part of
        // the turn before it, not a prompt.
        foreach (var id in new[] { "loaded", "listed" })
        {
            host.Log.Upsert(id, null, "Old", PermissionPreset.WorkspaceWrite.RawValue());
            host.Log.RecordItem(id, "user", "go");
            host.Log.RecordItem(id, "user", "also b", steered: true);
            host.Log.RecordItem(id, "assistant", "done");
        }
        var again = MakeHost();
        Assert.Equal(["go"], again.PromptsOf(again.Session("loaded")!).Select(r => r.Text));
        Assert.Equal(["go"], MakeHost().AllPromptRecords().Where(r => r.ChatId == "listed").Select(r => r.Text));
        return Task.CompletedTask;
    });

    // MARK: The panel

    [Fact]
    public void ThePanelSaysWhyItIsEmptyAndKeepsItsScope() => Run(async host =>
    {
        var vm = host.NewSession(Project("p"));
        host.SelectedId = vm.Id;
        var panel = new ChangedFilesPanel(new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host));
        panel.Refresh();
        Assert.Equal("The latest prompt hasn't changed any files.", panel.ShownEmptyText);
        panel.SetScope(ChangedFilesScope.Whole);
        Assert.Equal("whole", host.Config.ChangedFilesScope);
        Assert.Equal("No files changed in this chat yet.", panel.ShownEmptyText);

        vm.AppendMessage(MessageRole.User, "go");
        vm.StartTool("t1", "write_file", "a.txt");
        vm.FinishTool("t1", true, "Wrote", "Wrote");
        vm.RecordToolEdits("t1", [Edit(Path.Combine(vm.WorkingFolder, "a.txt"), FileEditOperation.Created, 1, 0)]);
        panel.Refresh();
        Assert.Equal("", panel.ShownEmptyText);
        Assert.Single(panel.Shown);
        await Task.Yield();
        Assert.Equal("whole", new AppConfig(Path.Combine(_dir, "settings.json")).ChangedFilesScope);
    });

    [Fact]
    public void TheRightColumnHasAFilesTab() => UiThread.Run(() =>
    {
        UIElementStub tasks = new(), prompts = new(), files = new();
        var host = new RunPanelHost(tasks, prompts, files);
        host.Show(RunTab.Files);
        Assert.Equal(RunTab.Files, host.Tab);
        // A column made without the panel falls back to Tasks.
        var bare = new RunPanelHost(tasks = new(), prompts = new());
        bare.Show(RunTab.Files);
        Assert.Equal(RunTab.Tasks, bare.Tab);
        return Task.CompletedTask;
    });

    private sealed class UIElementStub : System.Windows.FrameworkElement;
}
