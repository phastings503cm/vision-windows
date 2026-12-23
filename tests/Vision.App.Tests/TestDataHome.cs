using System.IO;
using System.Runtime.CompilerServices;

namespace Vision.App.Tests;

/// <summary>Every test runs against a throwaway data folder unless it names its own: nothing a test writes lands in the
/// real %APPDATA%\Vision (the installer test after the test run refuses to start where that folder exists, and a
/// developer's own data stays untouched). A test that sets VISION_HOME itself and puts it back restores this one.</summary>
internal static class TestDataHome
{
    [ModuleInitializer]
    internal static void UseAThrowawayDataFolder()
    {
        // The screen isn't the chat's to look at without a question here, as a Mac's isn't in its tests: a turn that changed a page
        // isn't asked to show it (WorkPicturesHostTests say otherwise for their own hosts).
        Model.AgentHost.RecordsScreenByDefault = false;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VISION_HOME"))) return;
        var home = Path.Combine(Path.GetTempPath(), $"vision-tests-{Environment.ProcessId}");
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("VISION_HOME", home);
    }
}
