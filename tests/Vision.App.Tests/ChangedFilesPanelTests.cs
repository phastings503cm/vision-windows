using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>The Changed Files panel's rows as the checkpoints have them, through AgentHost against a fake model server: a
/// subagent's files while it works and after a relaunch, a rewound turn's, and each prompt's own. And its rows from the
/// keyboard.</summary>
public sealed class ChangedFilesPanelTests : RunControlHarness
{
    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static bool HasWorked(SeenRequest request) => request.Messages.Any(m => m.Role == "tool");

    /// <summary>The panel for the chat that is open, on screen (well off it) or not.</summary>
    private static ChangedFilesPanel Panel(AgentHost host, SessionVM vm)
    {
        host.SelectedId = vm.Id;
        return new ChangedFilesPanel(new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host));
    }

    private static Window Show(ChangedFilesPanel panel)
    {
        var window = new Window
        {
            Content = panel, Width = 360, Height = 400, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -10_000, Top = 0,
        };
        window.Show();
        window.UpdateLayout();
        return window;
    }

    /// <summary>"a.txt Edited +1 −0" per row, by name.</summary>
    private static List<string> Rows(IEnumerable<ChangedFile> files) =>
        files.Select(f => $"{Path.GetFileName(f.Path)} {f.Operation.Label()} +{f.Added} −{f.Removed}").Order(StringComparer.Ordinal).ToList();

    /// <summary>A turn that writes one file, whole.</summary>
    private async Task Write(AgentHost host, SessionVM vm, string prompt, string name, string content)
    {
        Server.Reset((request, _) => request.Fresh
            ? new FakeReply.ToolCall("write_file", Json(new { file_path = name, content }))
            : new FakeReply.Text("Done."));
        host.Send(prompt, vm.Id);
        await WaitUntil(prompt, () => !vm.Running && Server.Seen.Count >= 2);
    }

    [Fact]
    public void ASubagentsFileShowsWhileItWorksAndAfterARelaunch() => Run(async host =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Server.Reset((request, _) =>
        {
            if (request.LastUser.Contains("SUBTASK-7", StringComparison.Ordinal))
                return HasWorked(request) ? new FakeReply.Gated(release.Task, "Made the page.")
                    : new FakeReply.ToolCall("write_file", Json(new { file_path = "page.txt", content = "one\ntwo\n" }));
            return HasWorked(request) ? new FakeReply.Text("Done.")
                : new FakeReply.ToolCall("agent", """{"description":"page","prompt":"SUBTASK-7: make the page"}""");
        });
        var vm = Chat(host);
        var panel = Panel(host, vm);
        var window = Show(panel);
        try
        {
            host.Send("have a page made", vm.Id);
            await WaitUntil("the subagent's file", () => panel.Shown.Count == 1);
            Assert.True(vm.Running); // it is still at work
            Assert.Empty(vm.EditRecords); // and no call of the chat's own has told of it
            Assert.Equal(["page.txt Created +2 −0"], Rows(panel.Shown));
            release.SetResult();
            await WaitUntil("the turn", () => !vm.Running);
            await WaitUntil("its call", () => vm.EditRecords.Count == 1);
            await panel.ReadAsync();
            Assert.Equal(["page.txt Created +2 −0"], Rows(panel.Shown)); // once, though both know it
        }
        finally
        {
            release.TrySetResult();
            window.Close();
        }

        var again = MakeHost();
        var reopened = again.Session(vm.Id)!;
        again.Hydrate(reopened);
        foreach (var whole in new[] { false, true })
        {
            var row = Assert.Single(await again.ChangedFilesAsync(reopened, whole));
            Assert.Equal(["page.txt Created +2 −0"], Rows([row]));
            // Its diff needs no git repository.
            var diff = Assert.IsType<FileDiffResult.Lines>(await ChangedFileDiff.LoadAsync(row, again.Checkpoints, Project()));
            Assert.Equal(["+one", "+two"], diff.Text.TakeLast(2));
        }
        again.StopAll();
    });

    [Fact]
    public void ARewoundTurnsFilesLeaveThePanelAndComeBackWhenTheRewindIsRewound() => Run(async host =>
    {
        File.WriteAllText(Path.Combine(Project(), "a.txt"), "1\n2\n3\n");
        var vm = Chat(host);
        await Write(host, vm, "change it", "a.txt", "1\n2\n3\n4\n"); // a whole file over another: only what changed counts
        var panel = Panel(host, vm);
        var window = Show(panel);
        try
        {
            await WaitUntil("the file", () => panel.Shown is [{ Recorded: not null }]);
            Assert.Equal(["a.txt Edited +1 −0"], Rows(panel.Shown));

            await WaitUntil("the turn's row", () => vm.Entries.OfType<CheckpointEntryVM>().Any());
            var turn = Assert.Single(vm.Entries.OfType<CheckpointEntryVM>());
            host.Rewind(vm, host.PlanRewind(vm, turn.TurnId)!, includeConflicts: false);
            await WaitUntil("the rewind", () => panel.Shown.Count == 0);
            Assert.Equal("The latest prompt hasn't changed any files.", panel.ShownEmptyText);

            var rewind = vm.Entries.OfType<CheckpointEntryVM>().Last();
            host.Rewind(vm, host.PlanRewind(vm, rewind.TurnId)!, includeConflicts: false);
            await WaitUntil("the rewind's rewind", () => panel.Shown.Count == 1);
            Assert.Equal(["a.txt Edited +1 −0"], Rows(panel.Shown));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void TheLatestPromptAndTheWholeChatEachShowTheirOwnChange() => Run(async host =>
    {
        File.WriteAllText(Path.Combine(Project(), "a.txt"), "1\n");
        var vm = Chat(host);
        await Write(host, vm, "first", "a.txt", "1\n2\n");
        // (Saved times are whole seconds: the second turn begins in another one.)
        var second = DateTimeOffset.Now.ToUnixTimeSeconds();
        await WaitUntil("the next second", () => DateTimeOffset.Now.ToUnixTimeSeconds() > second);
        await Write(host, vm, "second", "a.txt", "1\n2\n3\n4\n");

        Assert.Equal(["a.txt Edited +2 −0"], Rows(await host.ChangedFilesAsync(vm, wholeChat: false)));
        Assert.Equal(["a.txt Edited +3 −0"], Rows(await host.ChangedFilesAsync(vm, wholeChat: true)));
        var panel = Panel(host, vm);
        panel.SetScope(ChangedFilesScope.Whole);
        await panel.ReadAsync();
        Assert.Equal(["a.txt Edited +3 −0"], Rows(panel.Shown));
        panel.SetScope(ChangedFilesScope.Latest);
        await panel.ReadAsync();
        Assert.Equal(["a.txt Edited +2 −0"], Rows(panel.Shown));

        // After a relaunch too.
        var again = MakeHost();
        var reopened = again.Session(vm.Id)!;
        again.Hydrate(reopened);
        Assert.Equal(["a.txt Edited +2 −0"], Rows(await again.ChangedFilesAsync(reopened, wholeChat: false)));
        Assert.Equal(["a.txt Edited +3 −0"], Rows(await again.ChangedFilesAsync(reopened, wholeChat: true)));
        again.StopAll();
    });

    [Fact]
    public void TheNewestPromptsEditsIncludeWhatTheChatDidByItselfAfterIt()
    {
        var vm = new SessionVM("s", "t", null);
        void Tool(string id, string name)
        {
            vm.StartTool(id, "write_file", name);
            vm.RecordToolEdits(id, [new FileEdit(@"C:\repo\" + name, FileEditOperation.Created, 1, 0)]);
        }
        var sentAt = DateTimeOffset.FromUnixTimeSeconds(1_790_000_000);
        vm.AppendMessage(MessageRole.User, "one", sentAt.AddMinutes(-5));
        Tool("c1", "a.txt");
        vm.AppendMessage(MessageRole.User, "two", sentAt);
        Tool("c2", "b.txt");
        vm.AppendMessage(MessageRole.User, "Background agents finished", sentAt.AddMinutes(5));
        Tool("c3", "c.txt");
        // (The prompt's own time may have parts of a second its row lost on disk.)
        Assert.Equal(["b.txt", "c.txt"], vm.EditsSince(sentAt.AddMilliseconds(400)).Select(r => FileEdits.NameOf(r.Edit.Path)));
        Assert.Equal(["b.txt", "c.txt"], vm.EditsSince(sentAt).Select(r => FileEdits.NameOf(r.Edit.Path)));
        Assert.Equal(["c.txt"], vm.EditsSince(null).Select(r => FileEdits.NameOf(r.Edit.Path)));
        Assert.Equal(["c.txt"], vm.EditsSince(TranscriptStamp.Unknown).Select(r => FileEdits.NameOf(r.Edit.Path)));
    }

    /// <summary>Two prompts in one second: the times this run has of them, unlike saved ones, tell them apart.</summary>
    [Fact]
    public void TheNewestPromptsEditsLeaveOutThoseOfAPromptSentTheSameSecond()
    {
        var vm = new SessionVM("s", "t", null);
        var second = DateTimeOffset.FromUnixTimeSeconds(1_790_000_000);
        vm.AppendMessage(MessageRole.User, "one", second.AddMilliseconds(100));
        vm.StartTool("c1", "write_file", "a.txt");
        vm.RecordToolEdits("c1", [new FileEdit(@"C:\repo\a.txt", FileEditOperation.Created, 1, 0)]);
        vm.AppendMessage(MessageRole.User, "two", second.AddMilliseconds(702));
        Assert.Empty(vm.EditsSince(second.AddMilliseconds(700)));
        vm.StartTool("c2", "write_file", "b.txt");
        vm.RecordToolEdits("c2", [new FileEdit(@"C:\repo\b.txt", FileEditOperation.Created, 1, 0)]);
        Assert.Equal(["b.txt"], vm.EditsSince(second.AddMilliseconds(700)).Select(r => FileEdits.NameOf(r.Edit.Path)));
    }

    // MARK: The keyboard

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    [Fact]
    public void ARowOpensWithEnterAndHasItsMenuWhereTheKeyboardIs() => Run(async host =>
    {
        var file = Path.Combine(Project(), "a.txt");
        File.WriteAllText(file, "x\n");
        var vm = Chat(host);
        host.SelectedId = vm.Id;
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host) { Mode = WorkspaceMode.Chat };
        model.OpenProject(Project(), activateSession: false);
        vm.AppendMessage(MessageRole.User, "go");
        vm.StartTool("t1", "write_file", "a.txt");
        vm.RecordToolEdits("t1", [new FileEdit(file, FileEditOperation.Created, 1, 0), new FileEdit(Path.Combine(Project(), "b.txt"), FileEditOperation.Deleted)]);
        var panel = new ChangedFilesPanel(model);
        var window = Show(panel);
        try
        {
            Assert.Equal(2, panel.Shown.Count);
            var list = Descendants<ListBox>(panel).Single();
            ListBoxItem? Row(string path) => list.Items.OfType<ChangedFileItem>().FirstOrDefault(i => i.File.Path == path) is { } item
                ? list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem : null;
            // What the keyboard is on is the list's own row: the menu key looks for the menu there.
            await WaitUntil("the rows' menus", () => Row(file)?.ContextMenu is not null && Row(Path.Combine(Project(), "b.txt"))?.ContextMenu is not null);
            var row = Row(file)!;
            static List<object> Headers(ListBoxItem of) => of.ContextMenu.Items.OfType<MenuItem>().Select(i => i.Header).ToList();
            Assert.Equal(["Open", "Show Diff", "Reveal in Explorer", "Copy Path"], Headers(row));
            Assert.Equal("Show Folder in Explorer", Headers(Row(Path.Combine(Project(), "b.txt"))!)[0]);
            Assert.Equal("Created a.txt", AutomationProperties.GetName(row));

            void Press(Key key) => row.RaiseEvent(
                new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(row)!, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
            Press(Key.F5);
            Assert.Equal(WorkspaceMode.Chat, model.Mode);
            Press(Key.Enter);
            Assert.Equal(WorkspaceMode.Code, model.Mode);
            Assert.Equal(file, model.Code.Selection);
        }
        finally
        {
            window.Close();
        }
    });
}
