using System.IO;
using System.Runtime.CompilerServices;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Knowledge packs default to %USERPROFILE%\KnowledgePacks and Periscope announces itself in
/// %USERPROFILE%\.periscope\engine.json: every test reads and writes throwaway ones instead, unless it names its own, so a
/// developer's own packs (or a Periscope running on the test machine) never meet a test.</summary>
internal static class KnowledgeTestHome
{
    [ModuleInitializer]
    internal static void UseThrowawayPacksAndNoPeriscope()
    {
        var home = Path.Combine(Path.GetTempPath(), $"vision-tests-knowledge-{Environment.ProcessId}");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KnowledgePacks.FoldersVariable)))
            Environment.SetEnvironmentVariable(KnowledgePacks.FoldersVariable, Path.Combine(home, "KnowledgePacks"));
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PeriscopeEngine.DiscoveryVariable)))
            Environment.SetEnvironmentVariable(PeriscopeEngine.DiscoveryVariable, Path.Combine(home, "no-periscope", "engine.json"));
    }
}
