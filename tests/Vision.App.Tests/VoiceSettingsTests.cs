using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Settings › General › Voice: everything starts off (as on the Mac, except that "Recognize speech on this PC" starts
/// off on Windows too), survives a restart, is written only when it differs from the default, and ElevenLabs' voice choice
/// feeds elevenlabs_speech. A new ElevenLabs key forgets the remembered voice list. Every config here has a folder and a
/// secret store of its own.</summary>
public sealed class VoiceSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-voice-settings-{Guid.NewGuid():N}");
    private readonly MemoryCredentialStore _secrets = new();

    public VoiceSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Settings => Path.Combine(_dir, "settings.json");

    private AppConfig Config() => new(Settings) { IntegrationKeys = new IntegrationKeys(_secrets) };

    [Fact]
    public void AllVoiceSettingsStartOff()
    {
        var config = Config();
        Assert.Equal("", config.DictationLanguage);
        Assert.False(config.DictationPreferOnDevice);
        Assert.False(config.DictationSendOnSilence);
        Assert.Equal(2, config.DictationSilenceSeconds);
        Assert.Equal(2, config.DictationSilence);
        Assert.False(config.DictationVoiceSend);
        Assert.False(config.ReadRepliesAloud);
        Assert.Equal(1.0, config.ReadAloudRate);
        Assert.Equal("system", config.ReadAloudEngine);
        Assert.Equal("", config.ElevenLabsVoiceId);
        Assert.Equal("eleven_flash_v2_5", config.ElevenLabsModel);
        Assert.Empty(config.ElevenLabsVoices);
    }

    [Fact]
    public void VoiceSettingsSurviveARestart()
    {
        var config = Config();
        config.DictationLanguage = "en-GB";
        config.DictationPreferOnDevice = true;
        config.DictationSendOnSilence = true;
        config.DictationSilenceSeconds = 3.5;
        config.DictationVoiceSend = true;
        config.ReadRepliesAloud = true;
        config.ReadAloudRate = 1.25;
        config.ReadAloudEngine = "elevenlabs";
        config.ElevenLabsVoiceId = "voice-7";
        config.ElevenLabsVoiceName = "Aria";
        config.ElevenLabsModel = "eleven_v4";
        config.SetElevenLabsVoices([new ElevenLabsVoice("voice-7", "Aria", "premade"), new ElevenLabsVoice("voice-9", "Roger")]);
        config.Persist();
        config.SaveNow();

        var again = Config();
        Assert.Equal("en-GB", again.DictationLanguage);
        Assert.True(again.DictationPreferOnDevice);
        Assert.True(again.DictationSendOnSilence);
        Assert.Equal(3.5, again.DictationSilenceSeconds);
        Assert.True(again.DictationVoiceSend);
        Assert.True(again.ReadRepliesAloud);
        Assert.Equal(1.25, again.ReadAloudRate);
        Assert.Equal("elevenlabs", again.ReadAloudEngine);
        Assert.Equal("voice-7", again.ElevenLabsVoiceId);
        Assert.Equal("Aria", again.ElevenLabsVoiceName);
        Assert.Equal("eleven_v4", again.ElevenLabsModel);
        Assert.Equal([new ElevenLabsVoice("voice-7", "Aria", "premade"), new ElevenLabsVoice("voice-9", "Roger")], again.ElevenLabsVoices);
    }

    [Fact]
    public void NothingIsWrittenWhileTheyAreAtTheirDefaults()
    {
        var config = Config();
        config.SaveNow();
        Assert.DoesNotContain("\"voice\"", File.ReadAllText(Settings), StringComparison.Ordinal);
        config.ReadRepliesAloud = true;
        config.SaveNow();
        var text = File.ReadAllText(Settings);
        Assert.Contains("\"voice\"", text, StringComparison.Ordinal);
        Assert.Contains("\"readRepliesAloud\": true", text, StringComparison.Ordinal);
        Assert.DoesNotContain("readAloudEngine", text, StringComparison.Ordinal); // the default isn't written
        Assert.DoesNotContain("elevenLabsModel", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OddStoredValuesAreKeptInRange()
    {
        File.WriteAllText(Settings, """{"voice":{"dictationSilenceSeconds":30,"readAloudRate":9,"readAloudEngine":"someone-else","elevenLabsModel":""}}""");
        var config = Config();
        Assert.Equal(6, config.DictationSilenceSeconds);
        Assert.Equal(2.0, config.ReadAloudRate);
        Assert.Equal("system", config.ReadAloudEngine);
        Assert.Equal("eleven_flash_v2_5", config.ElevenLabsModel);
    }

    [Fact]
    public void SettingsFromBeforeVoiceStillLoad()
    {
        File.WriteAllText(Settings, """{"wizardCompleted":true,"theme":"dark"}""");
        var config = Config();
        Assert.True(config.WizardCompleted);
        Assert.False(config.ReadRepliesAloud);
        Assert.Equal("system", config.ReadAloudEngine);
    }

    [Fact]
    public void TheChosenVoiceIsWhatElevenLabsSpeechUsesByDefault()
    {
        var config = Config();
        Assert.Equal(new SpeechDefaults(null, null, "eleven_flash_v2_5"), config.SpeechDefaultsSource());
        config.ElevenLabsVoiceId = "voice-7";
        config.ElevenLabsVoiceName = "Aria";
        config.ElevenLabsModel = "";
        Assert.Equal(new SpeechDefaults("voice-7", "Aria", null), config.SpeechDefaults);
        Assert.Equal(config.SpeechDefaults, config.SpeechDefaultsSource());
    }

    [Fact]
    public void ANewElevenLabsKeyForgetsTheVoiceList()
    {
        var config = Config();
        var changed = 0;
        config.ElevenLabsVoicesChanged += () => changed++;
        config.SetElevenLabsVoices([new ElevenLabsVoice("voice-7", "Aria")]);
        Assert.Single(config.ElevenLabsVoices);
        // Another integration's key leaves it alone.
        Assert.Null(config.SetIntegrationKey("msy_voice_test_0123456789", Integration.Meshy));
        Assert.Single(config.ElevenLabsVoices);
        Assert.Null(config.SetIntegrationKey("sk_voice_test_0123456789abcdef", Integration.ElevenLabs));
        Assert.Empty(config.ElevenLabsVoices);
        Assert.Equal(2, changed);
        config.SaveNow();
        Assert.Empty(Config().ElevenLabsVoices);
    }

    [Fact]
    public void ListingTheVoicesBringsTheChosenNameUpToDate()
    {
        var config = Config();
        config.ElevenLabsVoiceId = "voice-7";
        config.ElevenLabsVoiceName = "Old name";
        config.SetElevenLabsVoices([new ElevenLabsVoice("voice-7", "Aria", "cloned")]);
        Assert.Equal("Aria", config.ElevenLabsVoiceName);
    }
}
