using System.IO;
using System.Runtime.CompilerServices;

namespace Vision.App.Tests;

/// <summary>Every App test runs on a data folder of its own, never %APPDATA%\Vision: hosts, Agent mode's scratch folder, a
/// vision:// launch and the rest make what they need under <see cref="Vision.Core.AppPaths.Root"/>, which is the real data
/// folder unless VISION_HOME names another. (CI's installer test needs that folder not to exist, and a developer's own
/// chats and settings are not a test's to touch.) A test that sets VISION_HOME itself puts this one back afterwards.</summary>
internal static class TestDataFolder
{
    [ModuleInitializer]
    internal static void UseTemporaryDataFolder()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VISION_HOME"))) return;
        var folder = Path.Combine(Path.GetTempPath(), $"vision-app-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("VISION_HOME", folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        };
    }
}
