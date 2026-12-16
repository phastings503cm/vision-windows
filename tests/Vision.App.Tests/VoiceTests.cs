using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Voice in the app: the Settings › General › Voice options, the speaker under a finished reply, and which reply
/// "Read replies aloud" reads when a turn ends.</summary>
public sealed class VoiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-voice-{Guid.NewGuid():N}");

    public VoiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void VoiceOptionsAreOffByDefaultAndSurviveARestart()
    {
        var path = Path.Combine(_dir, "settings.json");
        var config = new AppConfig(path);
        Assert.False(config.VoiceSendOnSilence);
        Assert.False(config.VoiceSendPhrase);
        Assert.False(config.ReadRepliesAloud);
        Assert.Equal(1.0, config.ReadAloudRate);

        config.VoiceSendOnSilence = true;
        config.VoiceSendPhrase = true;
        config.ReadRepliesAloud = true;
        config.ReadAloudRate = 1.25;
        config.SaveNow();

        var reloaded = new AppConfig(path);
        Assert.True(reloaded.VoiceSendOnSilence);
        Assert.True(reloaded.VoiceSendPhrase);
        Assert.True(reloaded.ReadRepliesAloud);
        Assert.Equal(1.25, reloaded.ReadAloudRate);
    }

    [Fact]
    public void TheSpeakerShowsOnceAReplyHasFinished()
    {
        var vm = new SessionVM("s1", "Chat", null);
        vm.AppendDelta("Here is ");
        var reply = Assert.IsType<MessageEntryVM>(vm.Entries[^1]);
        Assert.True(reply.IsStreaming);
        Assert.False(reply.CanReadAloud);
        vm.AppendDelta("the answer.");
        Assert.False(reply.CanReadAloud);

        var changed = new List<string?>();
        reply.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.EndStreaming();
        Assert.False(reply.IsStreaming);
        Assert.True(reply.CanReadAloud);
        Assert.Contains(nameof(MessageEntryVM.CanReadAloud), changed);
    }

    [Fact]
    public void PromptsAndNoticesHaveNoSpeaker()
    {
        var vm = new SessionVM("s1", "Chat", null);
        vm.AppendMessage(MessageRole.User, "Hello");
        vm.Note("Stopped.");
        vm.AppendMessage(MessageRole.Assistant, "   ");
        Assert.All(vm.Entries.OfType<MessageEntryVM>(), m => Assert.False(m.CanReadAloud));
        vm.AppendMessage(MessageRole.Assistant, "A reply from the log.");
        Assert.True(((MessageEntryVM)vm.Entries[^1]).CanReadAloud);
    }

    [Fact]
    public void ATurnsEndReadsItsLastReply()
    {
        var vm = new SessionVM("s1", "Chat", null);
        vm.AppendMessage(MessageRole.User, "Explain it");
        vm.AppendMessage(MessageRole.Assistant, "It works like this.");
        var reply = SpeechReader.ReplyToRead(vm, readReplies: true, hushedAt: null, Now);
        Assert.Equal("It works like this.", reply?.Text);
        // Off in Settings: nothing is read.
        Assert.Null(SpeechReader.ReplyToRead(vm, readReplies: false, hushedAt: null, Now));
    }

    [Fact]
    public void AReplyCutShortByStopIsntReadOut()
    {
        var vm = new SessionVM("s1", "Chat", null);
        vm.AppendMessage(MessageRole.Assistant, "Half an ans");
        Assert.Null(SpeechReader.ReplyToRead(vm, true, Now.AddSeconds(-2), Now));
        // A stop long ago doesn't silence a later turn.
        Assert.NotNull(SpeechReader.ReplyToRead(vm, true, Now.AddMinutes(-5), Now));
    }

    [Fact]
    public void ATurnThatEndsInANoticeOrErrorReadsNothing()
    {
        var vm = new SessionVM("s1", "Chat", null);
        vm.AppendMessage(MessageRole.Assistant, "Working on it.");
        vm.Note("Stopped.");
        Assert.Null(SpeechReader.ReplyToRead(vm, true, null, Now));
        vm.Note("The server refused the request.", MessageRole.Error);
        Assert.Null(SpeechReader.ReplyToRead(vm, true, null, Now));
    }

    [Fact]
    public void StoppingWithNothingToStopIsHarmless()
    {
        // Ctrl+. with no reply being read and no chat running.
        SpeechReader.Shared.Stop(hushing: null);
        Assert.False(SpeechReader.Shared.IsSpeaking);
        Assert.False(VoiceInput.Shared.IsActive);
    }
}
