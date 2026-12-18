using Vision.App.Infrastructure.Speech;
using Vision.App.Model.Voice;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Voice at the app's level: the settings voice input and read-aloud use, Windows' speech, and the banner

public sealed partial class AppModel
{
    /// <summary>At launch: voice input reads Settings › General › Voice, and read-aloud speaks through Windows (or ElevenLabs'
    /// audio, fetched off the UI thread with the saved key), saying in the banner when the Windows voice had to take over.</summary>
    private void InitVoice(System.Windows.Threading.Dispatcher dispatcher)
    {
        var config = Config;
        DictationController.Shared.Install(() => new DictationSettings(
            config.DictationLanguage, config.DictationPreferOnDevice, config.DictationSendOnSilence, config.DictationSilence, config.DictationVoiceSend));
        var keys = config.IntegrationKeys;
        SpeechReader.Shared.Install(new WindowsSpeechOutput(dispatcher),
            () => new ReadAloudSettings(config.ReadRepliesAloud, config.ReadAloudPace, config.ReadAloudEngine,
                config.ConfiguredIntegrations.Contains(Integration.ElevenLabs), config.SpeechDefaults),
            (text, chosen, cancellationToken) => Task.Run(() => ElevenLabsReadAloud.FetchAsync(keys, text, chosen, cancellationToken), cancellationToken));
        SpeechReader.Shared.Notice += message => Host.Banner = message;
    }

    /// <summary>App exit: stop listening and reading.</summary>
    private static void ShutdownVoice()
    {
        DictationController.Shared.Shutdown();
        SpeechReader.Shared.Shutdown();
    }
}
