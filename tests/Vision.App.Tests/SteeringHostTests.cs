using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Messages sent into a turn that the agent never read (Vision for macOS's settleLeftoverSteering): sent next after a
/// run that ended by itself, back in the box — with a line saying so — after Stop or Force Stop.</summary>
public sealed class SteeringHostTests : RunControlHarness
{
    private const string Note = "also check the docs";

    private static List<MessageEntryVM> Bubbles(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Steering is not null).ToList();

    /// <summary>A SKILL.md the skill writer accepts.</summary>
    private const string Skill = "---\nname: Tidy Imports\ndescription: Use when the imports need tidying.\n---\n\n# Tidy imports\n1. Sort them.\n";

    [Fact]
    public void AMessageLeftWhenTheRunEndsByItselfIsSentNext() => Run(async host =>
    {
        // Writing a skill takes messages but never reads them: whatever was sent goes as the next turn once it is done.
        Server.Reset((seen, _) => seen.LastUser.Contains(Note, StringComparison.Ordinal)
            ? new FakeReply.Text("Took your note.")
            : new FakeReply.Slow(TimeSpan.FromMilliseconds(400), Skill));
        var vm = Chat(host);
        host.Send("/skill new tidy the imports", vm.Id);
        await WaitUntil("writing", () => vm.Running && Server.Seen.Count >= 1);
        Assert.NotNull(host.Steer(vm.Id, Note));
        Assert.Single(Bubbles(vm));
        await WaitUntil("sent next", () => Server.Seen.Any(s => s.Fresh && s.LastUser.Contains(Note, StringComparison.Ordinal)));
        await WaitUntil("finished", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("Took your note."));
        Assert.Empty(Bubbles(vm)); // the bubble became the next prompt
        Assert.Contains(Note, Texts(vm, MessageRole.User));
        Assert.Null(host.TakeReturnedDraft(vm.Id));
        Assert.DoesNotContain(AgentHost.NotSentNotice, Texts(vm, MessageRole.Notice));
        Assert.Contains(Texts(vm, MessageRole.Notice), t => t.Contains("Drafted skill", StringComparison.Ordinal));
    });

    [Fact]
    public void AMessageLeftWhenTheRunFailsGoesBackToTheBox() => Run(async host =>
    {
        // The skill writer gets nothing it can use (an error, not a run that ended by itself): the message isn't sent on its own.
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(400), "not a skill"));
        var vm = Chat(host);
        host.Send("/skill new tidy the imports", vm.Id);
        await WaitUntil("writing", () => vm.Running && Server.Seen.Count >= 1);
        Assert.NotNull(host.Steer(vm.Id, Note));
        await WaitUntil("failed", () => !vm.Running);
        Assert.Contains(Texts(vm, MessageRole.Error), t => t.StartsWith("Couldn't write the skill", StringComparison.Ordinal));
        Assert.Equal(Note, host.TakeReturnedDraft(vm.Id)?.Text);
        Assert.Contains(AgentHost.NotSentNotice, Texts(vm, MessageRole.Notice));
        Assert.Empty(Bubbles(vm));
        await Task.Delay(200);
        Assert.DoesNotContain(Server.Seen, s => s.LastUser.Contains(Note, StringComparison.Ordinal));
    });

    [Fact]
    public void AMessageLeftAfterStopGoesBackToTheBox() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Slow(TimeSpan.FromSeconds(10), "late") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        var returned = new List<string>();
        host.ReturnedDraftChanged += returned.Add;
        host.Send("start", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        Assert.NotNull(host.Steer(vm.Id, "and the tests"));
        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        Assert.Equal([vm.Id], returned);
        Assert.Equal("and the tests", host.TakeReturnedDraft(vm.Id)?.Text);
        Assert.Contains(AgentHost.NotSentNotice, Texts(vm, MessageRole.Notice));
        Assert.Contains(host.Log.LoadItems(vm.Id), r => r.Kind == "notice" && r.Text == AgentHost.NotSentNotice);
        Assert.Empty(Bubbles(vm));
        // Not delivered to the next turn behind the user's back.
        host.Send("next", vm.Id);
        await WaitUntil("next request", () => Server.Seen.Count == 2);
        Assert.DoesNotContain("and the tests", Server.Seen[1].AllUserText);
        await WaitUntil("finished", () => !vm.Running);
        host.WaitForSteerWrites();
        Assert.False(File.Exists(Path.Combine(Dir, "drafts", vm.Id + ".steer.txt")));
    });

    [Fact]
    public void ForceStopReturnsWhatWasWaiting() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = Chat(host);
        host.Send("start", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        Assert.NotNull(host.Steer(vm.Id, "keep this"));
        host.ForceStopSession(vm.Id);
        Assert.Equal("keep this", host.TakeReturnedDraft(vm.Id)?.Text);
        Assert.Contains(AgentHost.NotSentNotice, Texts(vm, MessageRole.Notice));
        Assert.Empty(Bubbles(vm));
        Assert.Null(host.TakeReturnedDraft(vm.Id)); // taken once
    });
}
