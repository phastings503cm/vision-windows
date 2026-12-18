using System.Runtime.InteropServices;
using Vision.App.Infrastructure.Speech;

namespace Vision.App.Tests;

/// <summary>Windows' privacy switches for voice input: a "Deny" anywhere blocks the microphone, and the recognizer's errors are
/// said in words with the Windows Settings page that fixes them.</summary>
public sealed class SpeechPrivacyTests
{
    [Fact]
    public void MicrophoneDenyAnywhereIsDenied()
    {
        Assert.Equal(PrivacyState.Denied, SpeechPrivacy.Decide("Deny", "Allow", "Allow"));
        Assert.Equal(PrivacyState.Denied, SpeechPrivacy.Decide("Allow", "Deny", null));
        Assert.Equal(PrivacyState.Denied, SpeechPrivacy.Decide(null, null, "Deny"));
        Assert.Equal(PrivacyState.Allowed, SpeechPrivacy.Decide("Allow", "Allow", "Allow"));
        Assert.Equal(PrivacyState.Allowed, SpeechPrivacy.Decide(null, "Allow", null));
        Assert.Equal(PrivacyState.Unknown, SpeechPrivacy.Decide(null, null, null));
    }

    [Fact]
    public void ThePrivacyHResultSaysOnlineSpeechIsOff()
    {
        var failure = SpeechPrivacy.FromException(new COMException("", unchecked((int)0x80045509)));
        Assert.Equal(SpeechPrivacy.SpeechSettings, failure.SettingsUri);
        Assert.Equal("ms-settings:privacy-speech", failure.SettingsUri);
        Assert.Equal(SpeechPrivacy.OnlineSpeechOffMessage, failure.Message);
    }

    [Fact]
    public void AccessDeniedPointsAtTheMicrophonePage()
    {
        var denied = SpeechPrivacy.FromException(new UnauthorizedAccessException());
        Assert.Equal("ms-settings:privacy-microphone", denied.SettingsUri);
        Assert.Equal(SpeechPrivacy.MicrophoneBlockedMessage, denied.Message);
        Assert.Equal("ms-settings:privacy-microphone", SpeechPrivacy.FromException(new COMException("", unchecked((int)0x80070005))).SettingsUri);
    }

    [Fact]
    public void AnythingElseSaysTheMicrophoneCouldntStart()
    {
        var failure = SpeechPrivacy.FromException(new InvalidOperationException("The device is in use"));
        Assert.Equal("The microphone couldn't start: The device is in use", failure.Message);
        Assert.Null(failure.SettingsUri);
        // A failure that already says why passes through.
        var known = new DictationFailure("Voice input doesn't support Klingon. Pick another language in Settings › General › Voice.");
        Assert.Same(known, SpeechPrivacy.FromException(known));
    }
}
