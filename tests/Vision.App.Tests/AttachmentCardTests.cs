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

        var card = new ReferenceCard(AttachedPath.File(@"C:\n\plan.md"));
        Assert.Equal(("plan.md", "MD", "File"), (card.Name, card.TypeLabel, card.Detail));
        card.Size = "4 KB";
        Assert.Equal("4 KB · attached again when sent", card.Detail);
        card.Missing = true;
        Assert.Equal("Not found: goes as its path only", card.Detail);
    }
}
