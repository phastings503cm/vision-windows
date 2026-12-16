using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Vision for macOS 0.22's attachment cards: a sent prompt keeps where its pictures and files are, a recalled one
/// writes them out as "Attached image:" / "Attached file:" lines, and the bubble leaves those lines to its cards.</summary>
public sealed class AttachmentCardTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-cards-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public AttachmentCardTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
        };
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public void ARecalledPromptBringsItsPictureAndFileBackAsLines() => UiThread.Run(async () =>
    {
        var project = Path.Combine(_dir, "main");
        Directory.CreateDirectory(project);
        var source = Path.Combine(_dir, "plan.md");
        File.WriteAllText(source, "# Plan\n- ship it\n");
        var host = MakeHost();
        host.AdoptProject(project);
        try
        {
            var vm = host.NewSession(project);
            host.Send("Fix the header", vm.Id, [
                new MessageAttachment(AttachmentKind.Image, "shot.png", Png),
                new MessageAttachment(AttachmentKind.File, "plan.md", File.ReadAllBytes(source)) { Source = source },
            ]);
            await WaitUntil("the turn", () => !vm.Running && vm.PromptHistory.Count == 1 && vm.PromptHistory[0].AttachmentFiles is not null);

            var store = host.AttachmentStoreFor(vm.Id);
            var message = vm.Entries.OfType<MessageEntryVM>().First(m => m.IsUser);
            var picture = store.ImagePath(message.Attachments[0].Preview!)!;
            Assert.Equal(source, message.Attachments[1].Path);
            var expected = $"Fix the header\n\nAttached image: {picture}\nAttached file: {source}";
            // Ctrl+Up, and Up in an empty box, write them out with their full paths.
            Assert.Equal(expected, host.EarlierPrompts(vm.Id)[0]);
            Assert.Equal(expected, AttachedLines.RecallText(message.Text, AttachedLines.Kept(message.Attachments, store.ImagePath)));
            // The record keeps where they are, so it works after a relaunch too.
            var kept = host.PromptStore.Load(vm.Id)!.Single().AttachmentFiles!;
            Assert.Equal([(true, picture), (false, source)], kept.Select(k => (k.IsImage, k.Path!)));
            Assert.Equal(Png.LongLength, kept[0].Bytes);

            // Sent again with its lines, the picture is kept at the same path: it comes back once.
            host.Send(expected, vm.Id, [new MessageAttachment(AttachmentKind.Image, "shot.png", Png),
                                        new MessageAttachment(AttachmentKind.File, "plan.md", File.ReadAllBytes(source)) { Source = source }]);
            await WaitUntil("the second turn", () => !vm.Running && vm.PromptHistory.Count == 2 && vm.PromptHistory[1].AttachmentFiles is not null);
            Assert.Equal(picture, store.ImagePath(vm.Entries.OfType<MessageEntryVM>().Last(m => m.IsUser).Attachments[0].Preview!));
            Assert.Equal(expected, host.EarlierPrompts(vm.Id)[0]);
            Assert.Single(host.EarlierPrompts(vm.Id));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void APictureRecalledFromAnotherChatComesBackOnce() => UiThread.Run(async () =>
    {
        var project = Path.Combine(_dir, "main");
        Directory.CreateDirectory(project);
        var host = MakeHost();
        host.AdoptProject(project);
        try
        {
            var a = host.NewSession(project);
            host.Send("Look", a.Id, [new MessageAttachment(AttachmentKind.Image, "pasted-image-1.png", Png)]);
            await WaitUntil("chat A's turn", () => !a.Running && a.PromptHistory.Count == 1 && a.PromptHistory[0].AttachmentFiles is not null);
            var fromA = host.EarlierPrompts(a.Id)[0];
            var lineA = Assert.Single(AttachedLines.Referenced(fromA));

            // Chat B: Ctrl+Up brings A's prompt, and Enter sends it with the picture its line names, as the composer does.
            var b = host.NewSession(project);
            Assert.Equal(fromA, host.EarlierPrompts(b.Id)[0]);
            var loaded = AttachedLines.Load(AttachedLines.Referenced(fromA), 25L * 1024 * 1024);
            var outgoing = AttachedLines.Attach([], loaded, _ => null);
            Assert.Empty(outgoing.Skipped);
            host.Send(fromA, b.Id, [.. outgoing.Attachments]);
            await WaitUntil("chat B's turn", () => !b.Running && b.PromptHistory.Count == 1 && b.PromptHistory[0].AttachmentFiles is not null);

            // B keeps its own copy; its prompt comes back naming that copy, once — by Ctrl+Up and by Up in the empty box.
            var store = host.AttachmentStoreFor(b.Id);
            var message = b.Entries.OfType<MessageEntryVM>().Last(m => m.IsUser);
            var inB = store.ImagePath(Assert.Single(message.Attachments).Preview!)!;
            Assert.NotEqual(lineA.Path, inB);
            var expected = $"Look\n\nAttached image: {inB}";
            Assert.Equal(expected, host.EarlierPrompts(b.Id)[0]);
            Assert.Equal(expected, AttachedLines.RecallText(message.Text, AttachedLines.Kept(message.Attachments, store.ImagePath)));

            // Chat A deleted (its pictures with it): B's prompt still names B's copy, which is still there.
            host.DeleteSession(a.Id);
            Assert.False(File.Exists(lineA.Path));
            Assert.Equal(expected, host.EarlierPrompts(b.Id)[0]);
            Assert.Empty(AttachedLines.Load(AttachedLines.Referenced(expected), 25L * 1024 * 1024).Skipped);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AFileAddedToTasksComesBackWithItsPath() => UiThread.Run(async () =>
    {
        var project = Path.Combine(_dir, "main");
        Directory.CreateDirectory(project);
        var source = Path.Combine(_dir, "report.md");
        File.WriteAllText(source, "# Report\n- all good\n");
        var host = MakeHost();
        host.AdoptProject(project);
        try
        {
            var vm = host.NewSession(project);
            // Ctrl+Enter: the prompt and its file go on the chat's tasks, and run at once (the chat is free).
            var task = host.AddToTasks(vm.Id, "Summarise this",
                attachments: [new MessageAttachment(AttachmentKind.File, "report.md", File.ReadAllBytes(source)) { Source = source }])!;
            Assert.Equal(source, Assert.Single(task.Attachments).Source);
            await WaitUntil("the task ran", () => host.Queue.Find(task.Id)?.Status == QueueTaskStatus.Complete
                                                  && vm.PromptHistory.Count == 1 && vm.PromptHistory[0].AttachmentFiles is not null);

            // The file kept its path through the task list: Up, Ctrl+Up and the Prompts panel name it again.
            var message = vm.Entries.OfType<MessageEntryVM>().First(m => m.IsUser);
            Assert.Equal(source, Assert.Single(message.Attachments).Path);
            Assert.Equal($"Summarise this\n\nAttached file: {source}", host.EarlierPrompts(vm.Id)[0]);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void TheBubbleLeavesItsLinesToTheCards()
    {
        const string text = "Fix the header\n\nAttached image: C:\\v\\images\\0123456789abcdef\\shot.png";
        var row = new MessageEntryVM(MessageRole.User, text);
        // No cards under it (the picture wasn't there to send): the line shows.
        Assert.Equal(text, row.Typed);
        row.Attachments = [new AttachmentBadge("shot.png", "Image", image: true) { Preview = "images/0123456789abcdef/shot.png" }];
        Assert.Equal("Fix the header", row.Typed);
        Assert.Equal(text, row.Text);
        Assert.Equal(text, ChatView.CopyText(row));
        // Only pictures: the bubble shows just the cards.
        var only = new MessageEntryVM(MessageRole.User, "Attached image: C:\\a.png") { Attachments = [new AttachmentBadge("a.png", "Image", image: true)] };
        Assert.False(only.HasTyped);
    }

    [Fact]
    public void CardsSayTheTypeAndSize()
    {
        var file = new ComposerChip(new MessageAttachment(AttachmentKind.File, "report.pdf", new byte[2048]));
        Assert.Equal("PDF", file.TypeLabel);
        Assert.StartsWith("2 KB · ", file.Detail);
        var paste = new ComposerChip(PastedText.Attachment(string.Join("\n", Enumerable.Repeat("line", 500))));
        Assert.Equal("TXT", paste.TypeLabel);
        Assert.Equal(paste.Label, paste.Detail);

        // A file from the disk has a right-click menu (Copy Path, Show in Explorer); a paste doesn't.
        var dropped = new ComposerChip(new MessageAttachment(AttachmentKind.File, "report.pdf", [1]) { Source = @"C:\work\report.pdf" });
        Assert.Equal((@"C:\work\report.pdf", true), (dropped.Source, dropped.HasSource));
        Assert.False(paste.HasSource);
        Assert.False(file.HasSource);

        var card = new ReferenceCard(AttachedPath.File(@"C:\n\plan.md"));
        Assert.Equal(("plan.md", "MD", "File"), (card.Name, card.TypeLabel, card.Detail));
        card.Size = "4 KB";
        Assert.Equal("4 KB · attached again when sent", card.Detail);
        // The card says what sending would: why it goes as its path only.
        card.Problem = AttachedProblem.NotFound;
        Assert.Equal("Not found: goes as its path only", card.Detail);
        Assert.True(card.Unsendable);
        card.Size = "40.0 MB";
        card.Problem = AttachedProblem.TooLarge;
        Assert.Equal("40.0 MB · too large: goes as its path only", card.Detail);
        Assert.Equal("Not a picture Vision can read: goes as its path only",
                     new ReferenceCard(AttachedPath.Image(@"C:\a.png")) { Problem = AttachedProblem.Unreadable }.Detail);
        // On a network share it isn't looked up until the prompt is sent.
        var shared = new ReferenceCard(AttachedPath.Image(@"\\nas\share\a.png")) { OnNetwork = true };
        Assert.Equal("Network path: read when sent", shared.Detail);
        Assert.False(shared.Unsendable);
    }
}
