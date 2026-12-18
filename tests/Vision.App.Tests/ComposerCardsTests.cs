using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Under a sent message: the cards for what it carried, a picture line and its kept copy shown once (Vision for macOS
/// SentMedia); a message sent while the agent works keeps every badge that lands on it.</summary>
public sealed class ComposerCardsTests
{
    private const string Kept = @"C:\Vision\attachments\c1\images\0123456789abcdef\shot.png";

    private static string? KeptPath(AttachmentBadge badge) => badge.Preview is { } preview
        ? @"C:\Vision\attachments\c1\" + preview.Replace('/', '\\')
        : badge.Kept is { } kept ? @"C:\Vision\attachments\c1\" + kept.Replace('/', '\\') : null;

    [Fact]
    public void ASentPictureLineAndItsCopyShowOnce()
    {
        var message = new MessageEntryVM(MessageRole.User, "Look\n\nAttached image: " + Kept)
        {
            Attachments = [new AttachmentBadge("shot.png", "Image · sent as image", image: true) { Preview = "images/0123456789abcdef/shot.png" }],
        };
        var picture = Assert.IsType<SentPicture>(Assert.Single(SentCards.Of(message, KeptPath)));
        Assert.Equal(Kept, picture.Path);
        Assert.NotNull(picture.Badge);
        Assert.Equal("Look", message.Typed);
    }

    [Fact]
    public void TheCardsComeInTheMacsOrder()
    {
        var message = new MessageEntryVM(MessageRole.User, PromptPaths.ComposeLinks("Compare",
            [new LinkedPath(@"C:\code\api\"), LinkedPath.Image(@"D:\Shots\before.png"), new LinkedPath(@"C:\n\plan.md")]))
        {
            Attachments =
            [
                new AttachmentBadge("report.pdf", "PDF · 2 pages · sent as text", stored: "report.pdf") { Kept = "files/fedcba9876543210/report.pdf" },
                new AttachmentBadge("shot.png", "Image · sent as image", image: true) { Preview = "images/0123456789abcdef/shot.png" },
                new AttachmentBadge("old.png", "Image", image: true),
            ],
        };
        var cards = SentCards.Of(message, KeptPath);
        Assert.Equal(["SentPicture:shot.png", "SentPicture:before.png", "SentFile:report.pdf", "SentFile:old.png", "SentLink:api", "SentLink:plan.md"],
            cards.Select(c => c switch
            {
                SentPicture p => "SentPicture:" + p.Name,
                SentFile f => "SentFile:" + f.Badge.Name,
                SentLink l => "SentLink:" + l.Link.Name,
                _ => "?",
            }));
        Assert.Equal(@"C:\Vision\attachments\c1\files\fedcba9876543210\report.pdf", cards.OfType<SentFile>().First().Path);
        // Replies have none.
        Assert.Empty(SentCards.Of(new MessageEntryVM(MessageRole.Assistant, "Attached image: " + Kept), KeptPath));
    }

    [Fact]
    public void AMessageOfOnlyPicturesHasNoTextBubble()
    {
        var lines = new MessageEntryVM(MessageRole.User, "Attached image: " + Kept);
        Assert.False(lines.HasTyped); // the bubble goes; the card shows
        Assert.Single(SentCards.Of(lines, KeptPath));
        var attachments = new MessageEntryVM(MessageRole.User, "")
        {
            Attachments = [new AttachmentBadge("shot.png", "Image", image: true) { Preview = "images/0123456789abcdef/shot.png" }],
        };
        Assert.True(attachments.HasAttachments);
        Assert.Equal("", attachments.Text);
    }

    [Fact]
    public void ASteeringBubbleShowsWhatItCarried()
    {
        var vm = new SessionVM("s", "Chat", null);
        vm.AppendSteering("m1", "and this", DateTimeOffset.Now);
        var shot = new AttachmentBadge("shot.png", "Image", image: true) { Preview = "images/0123456789abcdef/shot.png" };
        var log = new AttachmentBadge("log.txt", "Text · 4 lines") { Kept = "files/fedcba9876543210/log.txt" };
        vm.AddAttachments("m1", [shot]);
        vm.AddAttachments("m1", [shot]);
        vm.AddAttachments("m1", [log]);
        var bubble = vm.Entries.OfType<MessageEntryVM>().Single();
        Assert.Equal([shot, log], bubble.Attachments);
        vm.MarkSteeringRead("m1");
        Assert.Equal("read", bubble.Steering);
        Assert.Equal([shot, log], bubble.Attachments);
        // A message that isn't there takes nothing.
        vm.AddAttachments("gone", [shot]);
        Assert.Single(vm.Entries);
    }
}
