using Windows.Media.SpeechRecognition;

namespace Vision.App.Infrastructure.Speech;

/// <summary>Which recognizer listens, and which languages there are to pick from (Settings › General › Voice).</summary>
public static class DictationEngines
{
    /// <summary>An engine for <paramref name="languageTag"/> ("" = Windows' speech language): this PC's recognizer when
    /// <paramref name="preferOnDevice"/> is set and Windows has one for the language, otherwise Microsoft's online dictation.
    /// Reads the registry: call off the UI thread.</summary>
    public static IDictationEngine Create(string? languageTag, bool preferOnDevice, int firstPhrase)
    {
        if (preferOnDevice && LocalDictationEngine.Recognizer(languageTag, SystemLanguageTag()) is { } culture)
            return new LocalDictationEngine(culture, firstPhrase);
        return new OnlineDictationEngine(languageTag, firstPhrase);
    }

    /// <summary>Whether this PC recognizes <paramref name="languageTag"/> by itself (the settings caption). Off the UI thread.</summary>
    public static bool SupportsOnDevice(string? languageTag) => LocalDictationEngine.Recognizer(languageTag, SystemLanguageTag()) is not null;

    /// <summary>Windows' speech language (Settings › Time &amp; language › Speech), e.g. "en-US"; null when it has none.</summary>
    public static string? SystemLanguageTag()
    {
        try
        {
            return SpeechRecognizer.SystemSpeechLanguage?.LanguageTag;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or TypeLoadException
                                          or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>"English (United States)": Windows' speech language by name, for "System (…)".</summary>
    public static string SystemLanguageName() => OnlineDictationEngine.LanguageName(SystemLanguageTag());

    /// <summary>Every language there is to pick: what Microsoft's dictation takes and what this PC recognizes by itself, as
    /// (tag, name) sorted by name. Off the UI thread.</summary>
    public static IReadOnlyList<(string Tag, string Name)> Languages()
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var language in SpeechRecognizer.SupportedTopicLanguages) tags.Add(language.LanguageTag);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or TypeLoadException
                                          or PlatformNotSupportedException)
        {
            // No online dictation on this PC: only its own recognizers.
        }
        foreach (var culture in LocalDictationEngine.Installed()) tags.Add(culture.Name);
        return tags
            .Select(tag => (Tag: tag, Name: OnlineDictationEngine.LanguageName(tag)))
            .OrderBy(language => language.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
