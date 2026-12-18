using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Settings › General › Voice
//
// Voice input (Ctrl+Shift+Space) and reading replies aloud: Vision for macOS's Vision.dictation.* and Vision.speech.* keys,
// kept together under "voice" in settings.json and written only where they differ from the defaults (an older build ignores
// the whole object). Two defaults are Windows' own: "Recognize speech on this PC when possible" starts off, because Windows'
// on-device dictation (the desktop speech recognizer Windows Speech Recognition uses) is far less accurate than Microsoft's
// online service, where Apple's on-device recognizer has no such gap; and the reading pace is a multiplier of Windows'
// normal pace (1×) rather than AVSpeech's 0.5.

public sealed partial class AppConfig
{
    /// <summary>The language voice input listens for, as a BCP-47 tag ("en-GB"); "" is Windows' speech language
    /// (Settings › Time &amp; language › Speech).</summary>
    [ObservableProperty] private string _dictationLanguage = "";
    /// <summary>"Recognize speech on this PC when possible": the desktop recognizer when Windows has one for the language.</summary>
    [ObservableProperty] private bool _dictationPreferOnDevice;
    /// <summary>"Send when I stop talking": a pause stops voice input and sends the prompt.</summary>
    [ObservableProperty] private bool _dictationSendOnSilence;
    /// <summary>How long that pause is, in seconds (read through <see cref="DictationSilence"/>).</summary>
    [ObservableProperty] private double _dictationSilenceSeconds = DictationTiming.DefaultSilenceSeconds;
    /// <summary>"Say “send it” to send".</summary>
    [ObservableProperty] private bool _dictationVoiceSend;
    /// <summary>"Read replies aloud": each reply in the chat on screen, when its turn ends.</summary>
    [ObservableProperty] private bool _readRepliesAloud;
    /// <summary>"Reading speed": a multiplier of Windows' normal pace (read through <see cref="ReadAloudPace"/>).</summary>
    [ObservableProperty] private double _readAloudRate = Vision.Core.ReadAloudPace.Normal;
    /// <summary>Who reads replies: "system" (a Windows voice) or "elevenlabs" (Vision for macOS's values).</summary>
    [ObservableProperty] private string _readAloudEngine = ReadAloudEngines.SystemRaw;
    /// <summary>The ElevenLabs voice Read Aloud uses ("" = ElevenLabs' default, Eldrin), and its name for the picker.</summary>
    [ObservableProperty] private string _elevenLabsVoiceId = "";
    [ObservableProperty] private string _elevenLabsVoiceName = "";
    /// <summary>The ElevenLabs model Read Aloud uses.</summary>
    [ObservableProperty] private string _elevenLabsModel = ElevenLabsClient.DefaultModel;

    /// <summary>The account's voices as last listed (ids, names and categories only: nothing secret), so the picker has them at
    /// once. Forgotten when the ElevenLabs key is saved or removed: another key may be another account's. UI thread.</summary>
    public List<ElevenLabsVoice> ElevenLabsVoices { get; } = [];

    /// <summary>The voice list was listed again or forgotten.</summary>
    public event Action? ElevenLabsVoicesChanged;

    /// <summary>The "Send when I stop talking" pause as used: within 0.8–6 seconds, two by default.</summary>
    public double DictationSilence => DictationTiming.Silence(DictationSilenceSeconds);

    /// <summary>The reading pace as used: within 0.5×–2×, 1× by default.</summary>
    public double ReadAloudPace => Vision.Core.ReadAloudPace.Clamp(ReadAloudRate);

    /// <summary>The ElevenLabs voice and model chosen for Read Aloud; elevenlabs_speech uses them when a call names none. An
    /// immutable snapshot of strings, so the tool may read it from its own thread.</summary>
    public SpeechDefaults SpeechDefaults => new(NonEmpty(ElevenLabsVoiceId), NonEmpty(ElevenLabsVoiceName), NonEmpty(ElevenLabsModel));

    private static string? NonEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>Remember the account's voices (Refresh Voices), and the chosen voice's name when it is among them.</summary>
    public void SetElevenLabsVoices(IEnumerable<ElevenLabsVoice> voices)
    {
        ElevenLabsVoices.Clear();
        ElevenLabsVoices.AddRange(voices.Where(v => !string.IsNullOrEmpty(v.Id)));
        if (ElevenLabsVoiceId.Length > 0 && ElevenLabsVoices.FirstOrDefault(v => v.Id == ElevenLabsVoiceId) is { } chosen)
            ElevenLabsVoiceName = chosen.Name;
        Persist();
        ElevenLabsVoicesChanged?.Invoke();
    }

    /// <summary>A new or removed ElevenLabs key may be another account's: its remembered voices go, and are listed again from the
    /// new key when the voice picker next shows.</summary>
    private void ForgetElevenLabsVoices(Integration integration)
    {
        if (integration != Integration.ElevenLabs || ElevenLabsVoices.Count == 0) return;
        ElevenLabsVoices.Clear();
        Persist();
        ElevenLabsVoicesChanged?.Invoke();
    }

    /// <summary>The voice settings as stored: only what differs from the defaults. Older builds ignore it.</summary>
    internal sealed class StoredVoice
    {
        public string? DictationLanguage { get; set; }
        public bool? DictationPreferOnDevice { get; set; }
        public bool? DictationSendOnSilence { get; set; }
        public double? DictationSilenceSeconds { get; set; }
        public bool? DictationVoiceSend { get; set; }
        public bool? ReadRepliesAloud { get; set; }
        public double? ReadAloudRate { get; set; }
        public string? ReadAloudEngine { get; set; }
        public string? ElevenLabsVoiceId { get; set; }
        public string? ElevenLabsVoiceName { get; set; }
        public string? ElevenLabsModel { get; set; }
        public List<ElevenLabsVoice>? ElevenLabsVoices { get; set; }
    }

    /// <summary>The stored voice settings (or the defaults), at load. Also where the voice settings join the rest of the
    /// config: elevenlabs_speech's defaults come from them, and a changed ElevenLabs key forgets the voice list.</summary>
    private void ReadVoice(StoredVoice? stored)
    {
        DictationLanguage = stored?.DictationLanguage?.Trim() ?? "";
        DictationPreferOnDevice = stored?.DictationPreferOnDevice ?? false;
        DictationSendOnSilence = stored?.DictationSendOnSilence ?? false;
        DictationSilenceSeconds = stored?.DictationSilenceSeconds is > 0 and var pause ? DictationTiming.Silence(pause) : DictationTiming.DefaultSilenceSeconds;
        DictationVoiceSend = stored?.DictationVoiceSend ?? false;
        ReadRepliesAloud = stored?.ReadRepliesAloud ?? false;
        ReadAloudRate = Vision.Core.ReadAloudPace.Clamp(stored?.ReadAloudRate ?? Vision.Core.ReadAloudPace.Normal);
        ReadAloudEngine = ReadAloudEngines.FromRaw(stored?.ReadAloudEngine).Raw();
        ElevenLabsVoiceId = stored?.ElevenLabsVoiceId ?? "";
        ElevenLabsVoiceName = stored?.ElevenLabsVoiceName ?? "";
        ElevenLabsModel = stored?.ElevenLabsModel is { Length: > 0 } model ? model : ElevenLabsClient.DefaultModel;
        ElevenLabsVoices.Clear();
        foreach (var voice in stored?.ElevenLabsVoices ?? [])
            if (voice is { Id.Length: > 0 }) ElevenLabsVoices.Add(voice with { Name = voice.Name ?? voice.Id });
        SpeechDefaultsSource = () => SpeechDefaults;
        IntegrationsChanged -= ForgetElevenLabsVoices;
        IntegrationsChanged += ForgetElevenLabsVoices;
    }

    /// <summary>The voice settings to store: null when every one is at its default.</summary>
    private StoredVoice? WriteVoice()
    {
        var stored = new StoredVoice
        {
            DictationLanguage = DictationLanguage.Length == 0 ? null : DictationLanguage,
            DictationPreferOnDevice = DictationPreferOnDevice ? true : null,
            DictationSendOnSilence = DictationSendOnSilence ? true : null,
            DictationSilenceSeconds = DictationSilenceSeconds == DictationTiming.DefaultSilenceSeconds ? null : DictationSilenceSeconds,
            DictationVoiceSend = DictationVoiceSend ? true : null,
            ReadRepliesAloud = ReadRepliesAloud ? true : null,
            ReadAloudRate = ReadAloudRate == Vision.Core.ReadAloudPace.Normal ? null : ReadAloudRate,
            ReadAloudEngine = ReadAloudEngine == ReadAloudEngines.SystemRaw ? null : ReadAloudEngine,
            ElevenLabsVoiceId = ElevenLabsVoiceId.Length == 0 ? null : ElevenLabsVoiceId,
            ElevenLabsVoiceName = ElevenLabsVoiceName.Length == 0 ? null : ElevenLabsVoiceName,
            ElevenLabsModel = ElevenLabsModel == ElevenLabsClient.DefaultModel ? null : ElevenLabsModel,
            ElevenLabsVoices = ElevenLabsVoices.Count == 0 ? null : [.. ElevenLabsVoices],
        };
        var empty = stored is
        {
            DictationLanguage: null, DictationPreferOnDevice: null, DictationSendOnSilence: null, DictationSilenceSeconds: null,
            DictationVoiceSend: null, ReadRepliesAloud: null, ReadAloudRate: null, ReadAloudEngine: null, ElevenLabsVoiceId: null,
            ElevenLabsVoiceName: null, ElevenLabsModel: null, ElevenLabsVoices: null,
        };
        return empty ? null : stored;
    }
}
