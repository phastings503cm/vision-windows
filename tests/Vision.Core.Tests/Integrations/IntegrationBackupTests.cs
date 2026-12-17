using System.Text.Json.Nodes;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>A backup lists the integrations' Credential Manager entries by name — never their values, which are encrypted for
/// one Windows account.</summary>
public sealed class IntegrationBackupTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-integration-backup");

    public void Dispose() => _root.Dispose();

    [Fact]
    public void TheNamesFileListsTheIntegrationKeys()
    {
        var data = Path.Combine(_root.Path, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """{"providers":[]}""");
        BackupExport.ExportEverything(Path.Combine(_root.Path, "out"), data, includeOpenClaw: false, zip: false);

        var folder = Directory.GetDirectories(Path.Combine(_root.Path, "out"), "Vision-Backup-*").Single();
        var names = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "secrets", "credential-manager-names.json")))!["entries"]!.AsArray()
            .Select(n => (string?)n).ToList();
        Assert.Contains("Vision/integrations/elevenlabs", names);
        Assert.Contains("Vision/integrations/meshy", names);
    }
}
