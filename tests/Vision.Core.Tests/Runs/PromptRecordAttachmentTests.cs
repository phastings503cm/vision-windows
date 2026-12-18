using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>A prompt's record keeps the badges its message carried (Vision for macOS PromptHistoryRecord.attachmentFiles), so a
/// prompt recalled from another chat brings its pictures and files back; a file written before that reads as none.</summary>
public sealed class PromptRecordAttachmentTests
{
    [Fact]
    public void ARecordKeepsItsAttachmentBadges()
    {
        using var dir = new TempDirectory("vision-prompts");
        var store = new PromptTimelineStore(dir["prompt-timeline"]);
        var record = new PromptRecord { Id = "p1", ChatId = "chat-1", Text = "Fix the header", Outcome = PromptOutcome.Failed };
        record.Attachments.Add(new AttachmentBadge("shot.png", "Image · sent as image", image: true) { Preview = "images/0123456789abcdef/shot.png" });
        record.Attachments.Add(new AttachmentBadge("report.pdf", "PDF · 2 pages · sent as text", stored: "report.pdf") { Kept = "files/fedcba9876543210/report.pdf" });
        store.Save("chat-1", [record]);
        store.Flush("chat-1");   // writes are gathered for a moment; Flush writes at once

        var stored = JsonNode.Parse(File.ReadAllText(store.FilePath("chat-1")))!["prompts"]![0]!["attachments"]!.AsArray();
        Assert.Equal(2, stored.Count);
        Assert.Equal("""{"image":true,"label":"Image · sent as image","name":"shot.png","preview":"images/0123456789abcdef/shot.png"}""",
            stored[0]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        var back = Assert.Single(store.Load("chat-1")!);
        Assert.Equal(record.Attachments, back.Attachments);
        Assert.Equal("files/fedcba9876543210/report.pdf", back.Attachments[1].Kept);
        Assert.Equal("report.pdf", back.Attachments[1].Stored);
        // A copy is its own list.
        var copy = back.Clone();
        copy.Attachments.Clear();
        Assert.Equal(2, back.Attachments.Count);
    }

    [Fact]
    public void AFileWrittenBeforeAttachmentsReads()
    {
        var record = Assert.Single(PromptTimelineStore.Decode("""{"prompts":[{"id":"x","text":"hello","outcome":"completed","at":"2026-10-18T15:00:00.000Z"}]}""")!);
        Assert.Empty(record.Attachments);
        // A record without attachments writes no key (as before).
        Assert.Null(PromptTimelineStore.EncodeRecord(record)["attachments"]);
        // One of another shape reads as none, not as a lost file.
        var odd = Assert.Single(PromptTimelineStore.Decode("""{"prompts":[{"id":"y","text":"hi","attachments":"lots"}]}""")!);
        Assert.Empty(odd.Attachments);
    }
}
