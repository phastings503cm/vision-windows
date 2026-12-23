using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>The composer's side of the host (Vision for macOS 0.22/0.23): a recalled prompt writes the pictures it carried back
/// as lines, a prompt's record keeps what it carried, Try Again sends a failed prompt with its pictures, a message sent while
/// the agent works shows what it carried, what the agent never read is kept on disk with its pictures as lines, and unsent
/// drafts share the drafts folder's writer.</summary>
public sealed class ComposerHostTests : RunControlHarness
{
    private static byte[] Png(int width = 6, int height = 4)
    {
        var pixels = new byte[width * height * 4];
        new Random(width * 31 + height).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return ImageTools.ToPng(bitmap)!;
    }

    private static MessageAttachment Shot(byte[]? data = null) => new(AttachmentKind.Image, "shot.png", data ?? Png());

    private string ImagesOf(AgentHost host, string chatId) => Path.Combine(host.AttachmentStoreFor(chatId).Directory, AttachmentStore.ImagesFolder);

    [Fact]
    public void ARecalledPromptBringsItsPicturesAsLines() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Text("Done."));
        var vm = Chat(host);
        host.Send("Fix the header", vm.Id, [Shot()]);
        await WaitUntil("finished", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Done."));
        var record = Assert.Single(host.PromptsOf(vm));
        var badge = Assert.Single(record.Attachments);
        Assert.NotNull(badge.Preview);

        var recalled = host.EarlierPrompts(vm.Id);
        var line = Assert.Single(recalled);
        Assert.StartsWith("Fix the header\n\nAttached image: ", line, StringComparison.Ordinal);
        var path = line[("Fix the header\n\n" + PromptPaths.ImagePrefix).Length..];
        Assert.StartsWith(ImagesOf(host, vm.Id), path, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(path));
        // The same prompt recalled from another chat brings the same picture, by the first chat's kept path.
        var other = Chat(host);
        Assert.Equal(line, Assert.Single(host.EarlierPrompts(other.Id)));
        // Sent again from its line, the picture goes again and lands at the very same path; recalled again, it is one line.
        host.Send(line, vm.Id, ReferencedPictures.Load([LinkedPath.Image(path)]).Attachments);
        await WaitUntil("sent again", () => !vm.Running && host.PromptsOf(vm).Count == 2 && host.PromptsOf(vm)[^1].Outcome != PromptOutcome.Running);
        Assert.Equal(line, host.EarlierPrompts(vm.Id)[0]);
    });

    /// <summary>The Prompts timeline's "Add to composer": the quote, then the picture and the file as lines with their kept paths.</summary>
    [Fact]
    public void AddToComposerBringsThePicturesAndFilesAsLines() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Text("Done."));
        var vm = Chat(host);
        host.Send("Fix the header", vm.Id, [Shot(), new MessageAttachment(AttachmentKind.File, "notes.md", "# Notes\n"u8.ToArray())]);
        await WaitUntil("finished", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Done."));
        var record = Assert.Single(host.PromptsOf(vm));
        Assert.Equal(2, record.Attachments.Count);

        var quote = host.QuoteForComposer(record);
        Assert.StartsWith("About my earlier prompt (", quote, StringComparison.Ordinal);
        Assert.EndsWith("\n\n", quote, StringComparison.Ordinal);
        var named = PromptPaths.Referenced(quote);
        Assert.Equal(["shot.png", "notes.md"], named.Select(l => l.Name));
        Assert.StartsWith(ImagesOf(host, vm.Id), named[0].Path, StringComparison.OrdinalIgnoreCase);
        Assert.All(named, l => Assert.True(File.Exists(l.Path)));
        // A record from before records kept what a prompt carried: from the message that sent it.
        record.Attachments = [];
        Assert.Equal(named, PromptPaths.Referenced(host.QuoteForComposer(record)));
    });

    [Fact]
    public void TryAgainSendsTheFailedPromptWithItsPicture() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Http(400, """{"error":"bad request"}""") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        host.Send("What is in this picture?", vm.Id, [Shot()]);
        await WaitUntil("failed", () => !vm.Running && Texts(vm, MessageRole.Error).Count > 0);
        await WaitUntil("on record", () => host.PromptsOf(vm).LastOrDefault()?.Outcome == PromptOutcome.Failed);
        var retry = host.RetryPromptOf(vm);
        Assert.NotNull(retry);
        Assert.Equal("What is in this picture?", retry!.Text);
        Assert.True(retry.Message!.Attachments.Single().HasPreview);

        Assert.True(await host.TryAgainAsync(vm.Id));
        await WaitUntil("answered", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Done."));
        Assert.Equal(2, Server.Seen.Count);
        var resent = vm.Entries.OfType<MessageEntryVM>().Last(m => m.IsUser);
        Assert.Equal("What is in this picture?", resent.Text);
        var picture = Assert.Single(resent.Attachments);
        Assert.True(picture.Image);
        // The same picture, kept once.
        Assert.Equal(retry.Message.Attachments.Single().Preview, picture.Preview);
        // Nothing failed now: no Try Again.
        Assert.Null(host.RetryPromptOf(vm));
    });

    [Fact]
    public void TryAgainWithAKeptPictureGoneSaysNothingOfLines() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Http(400, """{"error":"bad request"}""") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        host.Send("What is in this picture?", vm.Id, [Shot()]);
        await WaitUntil("on record", () => host.RetryPromptOf(vm) is not null);
        var badge = host.RetryPromptOf(vm)!.Message!.Attachments.Single();
        File.Delete(host.AttachmentStoreFor(vm.Id).ImagePath(badge.Preview!)!);
        Assert.True(await host.TryAgainAsync(vm.Id));
        await WaitUntil("answered", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Done."));
        // The prompt had no line to go as plain text: the picture just didn't go again.
        Assert.DoesNotContain(vm.Entries.OfType<MessageEntryVM>(), m => m.Text.Contains("went as plain text", StringComparison.Ordinal));
        Assert.Empty(vm.Entries.OfType<MessageEntryVM>().Last(m => m.IsUser).Attachments);
    });

    [Fact]
    public void TryAgainReadsThePicturesThePromptsLinesName() => Run(async host =>
    {
        var file = Path.Combine(Dir, "desktop shot.png");
        File.WriteAllBytes(file, Png(8, 5));
        Server.Reset((_, n) => n == 1 ? new FakeReply.Http(400, """{"error":"bad request"}""") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        var prompt = "Look\n\n" + PromptPaths.ImagePrefix + file;
        host.Send(prompt, vm.Id);
        await WaitUntil("failed", () => host.RetryPromptOf(vm) is not null);
        Assert.True(await host.TryAgainAsync(vm.Id));
        await WaitUntil("answered", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Done."));
        var resent = vm.Entries.OfType<MessageEntryVM>().Last(m => m.IsUser);
        Assert.Equal(prompt, resent.Text);
        Assert.Equal("desktop shot.png", Assert.Single(resent.Attachments).Name);
        // Under the message, the line and the copy it went as are one card.
        Assert.Single(SentCards.Of(resent, b => AgentHost.KeptPathOf(host.AttachmentStoreFor(vm.Id), b)));
    });

    /// <summary>A PDF named by a recalled prompt's line, which the agent couldn't read by its path, is attached again.</summary>
    [Fact]
    public void TryAgainAttachesTheKeptDocumentThePromptNames() => Run(async host =>
    {
        // Kept with another chat, as a prompt recalled from it names it.
        var store = host.AttachmentStoreFor("another-chat");
        var file = store.KeptPath(store.SaveFile(new MessageAttachment(AttachmentKind.File, "report.pdf", "%PDF-1.7 not much of one"u8.ToArray())))!;
        Server.Reset((_, n) => n == 1 ? new FakeReply.Http(400, """{"error":"bad request"}""") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        var prompt = "Again\n\n" + PromptPaths.Mention(file);
        host.Send(prompt, vm.Id);
        await WaitUntil("failed", () => host.RetryPromptOf(vm) is not null);
        Assert.True(await host.TryAgainAsync(vm.Id));
        await WaitUntil("answered", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Done."));
        var resent = vm.Entries.OfType<MessageEntryVM>().Last(m => m.IsUser);
        Assert.Equal(prompt, resent.Text);
        Assert.Equal("report.pdf", Assert.Single(resent.Attachments).Name);
        // The line and this chat's own copy are one card, and recalled again it is one line.
        Assert.Single(SentCards.Of(resent, b => AgentHost.KeptPathOf(host.AttachmentStoreFor(vm.Id), b)));
        Assert.Equal(prompt, host.RecallText(vm.Id, resent.Text, resent.Attachments));
    });

    [Fact]
    public void ASteeringMessageShowsWhatItCarriedAndKeepsItOnItsLogRow() => Run(async host =>
    {
        var release = new TaskCompletionSource();
        Server.Reset((_, n) => n == 1 ? new FakeReply.Gated(release.Task, "Working on it.") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        host.Send("start", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        var id = host.Steer(vm.Id, "and this one", [Shot()]);
        Assert.NotNull(id);
        var bubble = vm.Entries.OfType<MessageEntryVM>().Single(m => m.Id == id);
        await WaitUntil("kept", () => bubble.Attachments.Count == 1);
        Assert.True(bubble.Attachments[0].HasPreview);
        release.SetResult();
        await WaitUntil("read", () => bubble.Steering == "read");
        await WaitUntil("finished", () => !vm.Running);
        var row = host.Log.LoadItems(vm.Id).Single(r => r.Steered);
        Assert.Equal(bubble.Attachments, row.Attachments);
    });

    [Fact]
    public void WhatTheAgentNeverReadIsKeptWithItsPictureAsALine() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = Chat(host, select: false);
        host.Send("start", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        Assert.NotNull(host.Steer(vm.Id, "and the logo", [Shot()]));
        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        host.WaitForSteerWrites();
        var kept = File.ReadAllText(Path.Combine(Dir, "drafts", vm.Id + ".steer.txt"));
        Assert.StartsWith("and the logo\n\n" + PromptPaths.ImagePrefix, kept, StringComparison.Ordinal);
        var picture = Assert.Single(PromptPaths.Referenced(kept));
        Assert.True(picture.IsImage);
        Assert.StartsWith(ImagesOf(host, vm.Id), picture.Path, StringComparison.OrdinalIgnoreCase);
        // In this run the box gets the picture itself, as a chip.
        var back = host.TakeReturnedDraft(vm.Id);
        Assert.Equal("and the logo", back?.Text);
        Assert.Single(back!.Attachments);
    });

    [Fact]
    public void DraftsShareTheDraftsFolderAndGoWithADeletedChat() => Run(async host =>
    {
        var vm = Chat(host, select: false);
        host.ComposerDrafts.Save(vm.Id, "half a thought\n");
        host.WaitForSteerWrites();
        var file = Path.Combine(Dir, "drafts", vm.Id + ".txt");
        Assert.Equal("half a thought\n", File.ReadAllText(file));
        // The next launch reads it back.
        var next = MakeHost();
        Assert.Equal("half a thought\n", next.ComposerDrafts.Load(vm.Id));
        next.WaitForSteerWrites();
        Assert.True(host.KeepsDraftFor(vm.Id));
        host.DeleteSession(vm.Id);
        host.WaitForSteerWrites();
        Assert.False(File.Exists(file));
        Assert.Equal("", host.ComposerDrafts.Load(vm.Id));
        // The composer leaving the deleted chat saves nothing for it.
        Assert.False(host.KeepsDraftFor(vm.Id));
        await Task.CompletedTask;
    });
}
