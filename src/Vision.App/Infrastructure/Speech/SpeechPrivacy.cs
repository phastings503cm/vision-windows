using System.IO;
using Microsoft.Win32;

namespace Vision.App.Infrastructure.Speech;

// MARK: - Windows' privacy switches for the microphone and online speech
//
// A desktop app can't ask for the microphone the way a Mac app asks for it: Windows decides from Settings › Privacy & security
// › Microphone ("Let desktop apps access your microphone"), and Microsoft's online dictation needs Settings › Privacy &
// security › Speech › "Online speech recognition". When either is off, starting voice input fails with an error this maps to
// words and the Settings page that fixes it; Settings › General › Voice also shows both switches. The registry reads are best
// effort (Windows may move them); the error from the recognizer is what counts.

public enum PrivacyState { Allowed, Denied, Unknown }

public static class SpeechPrivacy
{
    public const string MicrophoneSettings = "ms-settings:privacy-microphone";
    public const string SpeechSettings = "ms-settings:privacy-speech";
    public const string SoundSettings = "ms-settings:sound";

    /// <summary>SPERR_SPEECH_PRIVACY_POLICY_NOT_ACCEPTED: Online speech recognition is off.</summary>
    public const int OnlineSpeechOff = unchecked((int)0x80045509);
    /// <summary>E_ACCESSDENIED: the microphone is off for this app.</summary>
    public const int AccessDenied = unchecked((int)0x80070005);

    public const string NoMicrophone = "No microphone found. Connect one, or pick an input in Settings › System › Sound.";
    public const string OnlineSpeechOffMessage =
        "Online speech recognition is off in Windows. Turn it on in Settings › Privacy & security › Speech, or turn on " +
        "“Recognize speech on this PC when possible” in Settings › General › Voice.";
    public const string MicrophoneBlockedMessage =
        "Vision isn't allowed to use the microphone. Turn on “Let desktop apps access your microphone” in Settings › Privacy & security › Microphone.";

    private const string ConsentStore = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>The microphone switches: the device's (HKLM), the user's, and the one for desktop apps. Any "Deny" blocks it.</summary>
    public static PrivacyState Microphone()
    {
        try
        {
            return Decide(Read(Registry.LocalMachine, ConsentStore, "Value"), Read(Registry.CurrentUser, ConsentStore, "Value"),
                Read(Registry.CurrentUser, ConsentStore + @"\NonPackaged", "Value"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return PrivacyState.Unknown;
        }
    }

    /// <summary>The microphone's state from the three switches' values ("Allow", "Deny", or unset).</summary>
    public static PrivacyState Decide(string? machine, string? user, string? desktop)
    {
        string?[] values = [machine, user, desktop];
        if (values.Any(v => string.Equals(v, "Deny", StringComparison.OrdinalIgnoreCase))) return PrivacyState.Denied;
        return values.Any(v => v is not null) ? PrivacyState.Allowed : PrivacyState.Unknown;
    }

    /// <summary>Settings › Privacy &amp; security › Speech › Online speech recognition.</summary>
    public static PrivacyState OnlineSpeech()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy");
            return key?.GetValue("HasAccepted") is int accepted && accepted == 1 ? PrivacyState.Allowed : PrivacyState.Denied;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return PrivacyState.Unknown;
        }
    }

    private static string? Read(RegistryKey root, string path, string name)
    {
        using var key = root.OpenSubKey(path);
        return key?.GetValue(name) as string;
    }

    /// <summary>An error from starting the recognizer or the microphone, as the person should read it.</summary>
    public static DictationFailure FromException(Exception error) => error switch
    {
        DictationFailure failure => failure,
        _ when error.HResult == OnlineSpeechOff => new DictationFailure(OnlineSpeechOffMessage, SpeechSettings, error),
        UnauthorizedAccessException => new DictationFailure(MicrophoneBlockedMessage, MicrophoneSettings, error),
        _ when error.HResult == AccessDenied => new DictationFailure(MicrophoneBlockedMessage, MicrophoneSettings, error),
        _ => new DictationFailure($"The microphone couldn't start: {Describe(error)}", null, error),
    };

    /// <summary>An error's message, or its code when it has none.</summary>
    private static string Describe(Exception error) =>
        error.Message.Trim() is { Length: > 0 } message ? message : $"error 0x{error.HResult:X8}";
}
