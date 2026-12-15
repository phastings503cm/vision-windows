using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Issue #3: files and folders linked to a prompt show as chips in the transcript, but the prompt — what Copy and
/// Up in an empty box give back — keeps their full absolute paths.</summary>
public sealed class LinkedPathTests
{
    private static readonly string Sent = PromptPaths.Compose("Compare these", [@"C:\src\app\", @"C:\Users\me\My Docs\notes.md"]);

    [Fact]
    public void APromptShowsWhatWasTypedAndAChipForEachLink()
    {
        var row = new MessageEntryVM(MessageRole.User, Sent);
        Assert.Equal("Compare these", row.Typed);
        Assert.True(row.HasTyped);
        Assert.True(row.HasLinked);
        Assert.Equal(["app", "notes.md"], row.Linked.Select(l => l.Name));
        Assert.Equal([true, false], row.Linked.Select(l => l.IsFolder));
        Assert.Equal(Sent, row.Text);
    }

    [Fact]
    public void CopyGivesTheFullPathsBack()
    {
        var row = new MessageEntryVM(MessageRole.User, Sent);
        var copied = ChatView.CopyText(row);
        Assert.Equal(Sent, copied);
        Assert.Contains(@"@C:\src\app\", copied);
        Assert.Contains("@\"C:\\Users\\me\\My Docs\\notes.md\"", copied);
    }

    [Fact]
    public void APromptOfOnlyLinksShowsOnlyChips()
    {
        var row = new MessageEntryVM(MessageRole.User, PromptPaths.Compose("", [@"C:\a\", @"C:\b\"]));
        Assert.False(row.HasTyped);
        Assert.Equal(2, row.Linked.Count);
    }

    [Fact]
    public void RepliesAndPlainPromptsHaveNoChips()
    {
        var reply = new MessageEntryVM(MessageRole.Assistant, "Done.\n@C:\\src\\a.cs");
        Assert.Equal(reply.Text, reply.Typed);
        Assert.False(reply.HasLinked);

        var prompt = new MessageEntryVM(MessageRole.User, "hello");
        Assert.Equal("hello", prompt.Typed);
        Assert.True(prompt.HasTyped);
        Assert.False(prompt.HasLinked);
    }

    [Fact]
    public void ChipsFollowTheText()
    {
        var row = new MessageEntryVM(MessageRole.User, "hello");
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        row.Text = Sent;
        Assert.Contains(nameof(MessageEntryVM.Linked), changed);
        Assert.Contains(nameof(MessageEntryVM.Typed), changed);
        Assert.Equal(2, row.Linked.Count);
    }
}
