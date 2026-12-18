using Vision.Core;

namespace Vision.Core.Tests.Text;

/// <summary>Which voice reads a reply, and how fast: Vision for macOS's Read Aloud choice (the Windows voice unless ElevenLabs is
/// chosen and its key saved), plus Windows' own rule that a Sensitive chat's replies never go to ElevenLabs.</summary>
public sealed class ReadAloudTests
{
    private static readonly SpeechDefaults Chosen = new("voice-1", "Aria", "eleven_v4");

    [Fact]
    public void TheWindowsVoiceReadsUnlessElevenLabsIsChosenWithAKey()
    {
        Assert.False(ReadAloudChoice.For("system", hasKey: true, sensitive: false, Chosen).ElevenLabs);
        Assert.False(ReadAloudChoice.For(null, hasKey: true, sensitive: false, Chosen).ElevenLabs);
        Assert.False(ReadAloudChoice.For("something-new", hasKey: true, sensitive: false, Chosen).ElevenLabs);
        // Chosen without a key: the Windows voice, quietly (Settings says so).
        var noKey = ReadAloudChoice.For("elevenlabs", hasKey: false, sensitive: false, Chosen);
        Assert.False(noKey.ElevenLabs);
        Assert.Null(noKey.Notice);
        var eleven = ReadAloudChoice.For("elevenlabs", hasKey: true, sensitive: false, Chosen);
        Assert.True(eleven.ElevenLabs);
        Assert.Equal(Chosen, eleven.Defaults);
        Assert.Null(eleven.Notice);
    }

    [Fact]
    public void ASensitiveChatsReplyIsReadByTheWindowsVoiceAndSaysWhy()
    {
        var choice = ReadAloudChoice.For("elevenlabs", hasKey: true, sensitive: true, Chosen);
        Assert.False(choice.ElevenLabs);
        Assert.Equal("Read Aloud used the Windows voice: this chat is Sensitive, so its replies don't go to ElevenLabs.", choice.Notice);
        // With the Windows voice chosen anyway there's nothing to say.
        Assert.Null(ReadAloudChoice.For("system", hasKey: true, sensitive: true, Chosen).Notice);
    }

    [Fact]
    public void TheEngineIsStoredAsTheMacStoresIt()
    {
        Assert.Equal("system", ReadAloudEngine.System.Raw());
        Assert.Equal("elevenlabs", ReadAloudEngine.ElevenLabs.Raw());
        Assert.Equal(ReadAloudEngine.ElevenLabs, ReadAloudEngines.FromRaw("ElevenLabs"));
        Assert.Equal(ReadAloudEngine.System, ReadAloudEngines.FromRaw(""));
        Assert.Equal("Windows", ReadAloudEngine.System.Label());
    }

    [Fact]
    public void TheReadingPaceStaysWhereTheVoicesCanGo()
    {
        Assert.Equal(1.0, ReadAloudPace.Clamp(0));
        Assert.Equal(1.0, ReadAloudPace.Clamp(double.NaN));
        Assert.Equal(0.5, ReadAloudPace.Clamp(0.2));
        Assert.Equal(2.0, ReadAloudPace.Clamp(3));
        Assert.Equal(1.25, ReadAloudPace.Clamp(1.25));
        // ElevenLabs' recorded audio plays within 0.7×–1.3×, as on the Mac.
        Assert.Equal(1.3, ReadAloudPace.ForRecordedAudio(1.4));
        Assert.Equal(0.7, ReadAloudPace.ForRecordedAudio(0.5));
        Assert.Equal(1.0, ReadAloudPace.ForRecordedAudio(1.0));
    }
}
