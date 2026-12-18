namespace Vision.Core;

// MARK: - Reading replies aloud: which voice, and how fast
//
// Read Aloud speaks a reply with a Windows voice, or — with an ElevenLabs key saved (Settings › Integrations) and ElevenLabs
// chosen in Settings › General › Voice — with an ElevenLabs voice, whose audio is fetched off the UI thread and played; a
// failure falls back to the Windows voice and says why. Vision for macOS's ReadAloud.swift, with "Windows" for "System" and
// one rule of Windows' own: a Sensitive chat's replies are never sent to ElevenLabs (a third party), the Windows voice reads
// them, as voice input there refuses Microsoft's online recognition.

/// <summary>Who reads replies aloud: the stored values are Vision for macOS's ("system", "elevenlabs").</summary>
public enum ReadAloudEngine { System, ElevenLabs }

public static class ReadAloudEngines
{
    public const string SystemRaw = "system";
    public const string ElevenLabsRaw = "elevenlabs";

    public static string Raw(this ReadAloudEngine engine) => engine == ReadAloudEngine.ElevenLabs ? ElevenLabsRaw : SystemRaw;

    /// <summary>A stored value as this build reads it: "elevenlabs", else the Windows voice.</summary>
    public static ReadAloudEngine FromRaw(string? raw) =>
        string.Equals(raw, ElevenLabsRaw, StringComparison.OrdinalIgnoreCase) ? ReadAloudEngine.ElevenLabs : ReadAloudEngine.System;

    /// <summary>The picker's words: "Windows" (Vision for macOS's "System") and "ElevenLabs".</summary>
    public static string Label(this ReadAloudEngine engine) => engine == ReadAloudEngine.ElevenLabs ? "ElevenLabs" : "Windows";
}

/// <summary>What one reading uses: ElevenLabs (with the chosen voice and model) or the Windows voice, and, when ElevenLabs was
/// chosen but can't be used for this reply, the notice that says so.</summary>
public sealed record ReadAloudChoice(bool ElevenLabs, SpeechDefaults Defaults, string? Notice = null)
{
    /// <summary>The words before a fallback's reason: "Read Aloud used the Windows voice: …".</summary>
    public const string FallbackPrefix = "Read Aloud used the Windows voice: ";

    public static string Fallback(string reason) => FallbackPrefix + reason;

    /// <summary>The notice for a Sensitive chat's reply when ElevenLabs is chosen.</summary>
    public static readonly string SensitiveNotice = Fallback("this chat is Sensitive, so its replies don't go to ElevenLabs.");

    /// <summary>The voice a reply is read with. ElevenLabs only when it is chosen and its key is saved (without a key the
    /// Windows voice reads, as Settings says, with no notice), and never for a Sensitive chat's reply.</summary>
    public static ReadAloudChoice For(string? engine, bool hasKey, bool sensitive, SpeechDefaults? defaults = null)
    {
        var chosen = defaults ?? new SpeechDefaults();
        if (ReadAloudEngines.FromRaw(engine) != ReadAloudEngine.ElevenLabs || !hasKey) return new ReadAloudChoice(false, chosen);
        return sensitive ? new ReadAloudChoice(false, chosen, SensitiveNotice) : new ReadAloudChoice(true, chosen);
    }
}

/// <summary>A reply's audio from ElevenLabs, for Read Aloud: the saved key, the voice and model chosen in Settings › General ›
/// Voice (Eldrin and Flash v2.5 when none is), text past the model's limit cut at a sentence. Called off the UI thread. A stop
/// cancels <paramref name="cancellationToken"/>, which comes back as OperationCanceledException — never as a failure that
/// would make the Windows voice take over.</summary>
public static class ElevenLabsReadAloud
{
    public const string NoKey = "No ElevenLabs key is saved (Settings › Integrations).";

    public static async Task<byte[]> FetchAsync(IntegrationKeys keys, string text, SpeechDefaults chosen, CancellationToken cancellationToken = default,
                                                HttpMessageHandler? handler = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Key(Integration.ElevenLabs) is not { } key) throw new IntegrationException(NoKey);
        return await new ElevenLabsClient(key, handler).SpeechAsync(text, chosen.VoiceId, chosen.Model, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>How fast replies are read: a multiplier of Windows' normal pace (Settings › General › Voice › Reading speed).
/// Vision for macOS's 0.35–0.65 around AVSpeech's 0.5 is roughly 0.7×–1.4× around 1.</summary>
public static class ReadAloudPace
{
    public const double Normal = 1.0;
    /// <summary>The slider's ends.</summary>
    public const double Slowest = 0.7, Fastest = 1.4;

    /// <summary>A stored pace as used: a set value within 0.5×–2× (what Windows' voices take), otherwise normal.</summary>
    public static double Clamp(double raw) => raw > 0 && !double.IsNaN(raw) ? Math.Clamp(raw, 0.5, 2.0) : Normal;

    /// <summary>The playback speed of ElevenLabs' audio for <paramref name="pace"/>: within 0.7×–1.3×, as on the Mac.</summary>
    public static double ForRecordedAudio(double pace) => Math.Clamp(Clamp(pace), 0.7, 1.3);
}
