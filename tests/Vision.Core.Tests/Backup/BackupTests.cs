using System.IO.Compression;
using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Backup;

/// <summary>Backup &amp; export: everything the harness holds in one folder (plus a zip), with a manifest that says what is in
/// it — and the import that brings one back, merging files and keeping a newer local copy. The same behaviour as Vision for
/// macOS's BackupTests.</summary>
public sealed class BackupTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-backup");

    public void Dispose() => _root.Dispose();

    private string DataFolder()
    {
        var folder = Path.Combine(_root.Path, "data");
        Directory.CreateDirectory(Path.Combine(folder, "conversations"));
        File.WriteAllText(Path.Combine(folder, "conversations", "a1.json"), """{"session":{"id":"a1","title":"DNS"}}""");
        Directory.CreateDirectory(Path.Combine(folder, "skills", "godot-debugging"));
        File.WriteAllText(Path.Combine(folder, "skills", "godot-debugging", "SKILL.md"), "# godot-debugging\n");
        Directory.CreateDirectory(Path.Combine(folder, "memory"));
        File.WriteAllText(Path.Combine(folder, "memory", "2026-12-01.md"), "# 2026-12-01\n\n- a fact\n");
        File.WriteAllText(Path.Combine(folder, "MEMORY.md"), "# Harness memory\n\n- the staging server is orion\n");
        File.WriteAllText(Path.Combine(folder, "automations.json"), """{"automations":[]}""");
        File.WriteAllText(Path.Combine(folder, "task-queue.json"), """{"chats":{}}""");
        File.WriteAllText(Path.Combine(folder, "vault.json"), """{"entries":[]}""");
        File.WriteAllBytes(Path.Combine(folder, "vault.bin"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(folder, "settings.json"), """{"providers":[]}""");
        return folder;
    }

    [Fact]
    public void AnExportWritesEverySectionAndAManifest()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        var manifest = BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: true);

        var folder = Directory.GetDirectories(destination, "Vision-Backup-*").Single();
        Assert.True(File.Exists(Path.Combine(folder, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(folder, "data", "MEMORY.md")));
        Assert.True(File.Exists(Path.Combine(folder, "data", "conversations", "a1.json")));
        Assert.True(File.Exists(Path.Combine(folder, "data", "skills", "godot-debugging", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(folder, "data", "memory", "2026-12-01.md")));
        Assert.True(File.Exists(Path.Combine(folder, "data", "vault.bin")));
        Assert.True(File.Exists(manifest.ZippedPath!));

        Assert.Contains(manifest.Sections, s => s.Name.StartsWith("Chats") && s.Files == 1);
        Assert.Contains(manifest.Sections, s => s.Name.StartsWith("Skills") && s.Files == 1);
        Assert.Contains(manifest.Sections, s => s.Name.StartsWith("Harness memory (MEMORY.md)") && s.Files == 1);
        Assert.True(manifest.TotalBytes > 0);
        Assert.NotNull(manifest.FinishedAt);
    }

    [Fact]
    public void TheManifestReadsBack()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: false);
        var folder = Directory.GetDirectories(destination, "Vision-Backup-*").Single();

        var manifest = BackupExport.ReadManifest(folder);
        Assert.Contains(manifest.Sections, s => s.Name.StartsWith("Chats"));
        Assert.Equal(manifest.Sections.Sum(s => s.Bytes), manifest.TotalBytes);
    }

    [Fact]
    public void MissingFoldersAreNotedNotFatal()
    {
        var data = Path.Combine(_root.Path, "sparse");
        Directory.CreateDirectory(data);
        var manifest = BackupExport.ExportEverything(Path.Combine(_root.Path, "out"), data, includeOpenClaw: false, zip: false);
        Assert.Contains(manifest.Sections, s => s.Name.StartsWith("Chats") && s.Note == "not on this PC");
    }

    [Fact]
    public void ARestoreBringsTheChatsSkillsAndMemoryBackAndKeepsASafetyCopy()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: false);
        var folder = Directory.GetDirectories(destination, "Vision-Backup-*").Single();

        // A fresh install: an empty data folder with one chat of its own.
        var target = Path.Combine(_root.Path, "fresh");
        Directory.CreateDirectory(Path.Combine(target, "conversations"));
        File.WriteAllText(Path.Combine(target, "conversations", "mine.json"), """{"session":{"id":"mine"}}""");

        var report = BackupImport.Restore(folder, dataFolder: target);

        Assert.True(File.Exists(Path.Combine(target, "conversations", "a1.json")));
        Assert.True(File.Exists(Path.Combine(target, "conversations", "mine.json")));
        Assert.True(File.Exists(Path.Combine(target, "MEMORY.md")));
        Assert.True(File.Exists(Path.Combine(target, "skills", "godot-debugging", "SKILL.md")));
        Assert.NotNull(report.SafetyCopy);
        Assert.True(Directory.Exists(report.SafetyCopy!));
        // The safety copy holds what was here before.
        Assert.True(File.Exists(Path.Combine(report.SafetyCopy!, "conversations", "mine.json")));
        Assert.Empty(report.Errors);
    }

    [Fact]
    public void ANewerLocalFileIsKept()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: false);
        var folder = Directory.GetDirectories(destination, "Vision-Backup-*").Single();

        var target = Path.Combine(_root.Path, "fresh");
        Directory.CreateDirectory(Path.Combine(target, "conversations"));
        var mine = Path.Combine(target, "conversations", "a1.json");
        File.WriteAllText(mine, """{"session":{"id":"a1","title":"newer local"}}""");
        File.SetLastWriteTimeUtc(mine, DateTime.UtcNow.AddHours(1));

        var report = BackupImport.Restore(folder, dataFolder: target);

        Assert.Contains("newer local", File.ReadAllText(mine));
        Assert.True(report.FilesKeptNewer >= 1);
    }

    [Fact]
    public void AZipRestoresToo()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        var manifest = BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: true);
        var target = Path.Combine(_root.Path, "from-zip");

        var report = BackupImport.Restore(manifest.ZippedPath!, dataFolder: target);

        Assert.True(File.Exists(Path.Combine(target, "conversations", "a1.json")));
        Assert.Empty(report.Errors);
    }

    [Fact]
    public void ModulesPickWhatComesBack()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: false);
        var folder = Directory.GetDirectories(destination, "Vision-Backup-*").Single();
        var target = Path.Combine(_root.Path, "only-chats");

        BackupImport.Restore(folder, new HashSet<BackupExport.Module> { BackupExport.Module.Chats }, dataFolder: target);

        Assert.True(File.Exists(Path.Combine(target, "conversations", "a1.json")));
        Assert.False(File.Exists(Path.Combine(target, "MEMORY.md")));
        Assert.False(File.Exists(Path.Combine(target, "skills", "godot-debugging", "SKILL.md")));
    }

    [Fact]
    public void InspectNamesWhatTheBackupHolds()
    {
        var data = DataFolder();
        var destination = Path.Combine(_root.Path, "out");
        var manifest = BackupExport.ExportEverything(destination, data, includeOpenClaw: false, zip: true);

        // The folder an export wrote, and the zip beside it, read the same.
        var folder = Directory.GetDirectories(destination, "Vision-Backup-*").Single();
        var folded = BackupImport.Inspect(folder);
        Assert.NotNull(folded.Manifest);
        Assert.NotNull(folded.DataFolder);
        Assert.True(folded.SettingsFiles.Count >= 1);

        var contents = BackupImport.Inspect(manifest.ZippedPath!);
        Assert.NotNull(contents.DataFolder);
        Assert.True(contents.SettingsFiles.Count >= 1);
    }

    [Fact]
    public void SomethingThatIsNotABackupIsRefused()
    {
        var stray = Path.Combine(_root.Path, "stray");
        Directory.CreateDirectory(stray);
        Assert.Throws<BackupImport.NotABackupException>(() => BackupImport.Inspect(stray));
        Assert.Throws<BackupImport.NotABackupException>(() => BackupImport.Inspect(Path.Combine(_root.Path, "nope")));
    }

    [Fact]
    public void OpenClawsCachesAreExcluded()
    {
        var home = Path.Combine(_root.Path, "openclaw");
        Directory.CreateDirectory(Path.Combine(home, "skills", "one"));
        File.WriteAllText(Path.Combine(home, "skills", "one", "SKILL.md"), "# one\n");
        Directory.CreateDirectory(Path.Combine(home, "secrets"));
        File.WriteAllText(Path.Combine(home, "secrets", "a.json"), """{"k":"v"}""");
        Directory.CreateDirectory(Path.Combine(home, "sessions"));
        File.WriteAllText(Path.Combine(home, "sessions", "huge.json"), new string('x', 1000));
        Directory.CreateDirectory(Path.Combine(home, "logs"));
        File.WriteAllText(Path.Combine(home, "logs", "today.log"), "noise");
        File.WriteAllText(Path.Combine(home, "openclaw.json"), """{"agents":{}}""");

        var files = BackupExport.EnumerateOpenClaw(home).Select(f => f.Relative.Replace('\\', '/')).ToList();

        Assert.Contains("skills/one/SKILL.md", files);
        Assert.Contains("secrets/a.json", files);
        Assert.Contains("openclaw.json", files);
        Assert.DoesNotContain(files, f => f.StartsWith("sessions/"));
        Assert.DoesNotContain(files, f => f.StartsWith("logs/"));
    }

    [Fact]
    public void ASectionSaysHowMuchItHeld()
    {
        var data = DataFolder();
        var manifest = BackupExport.ExportEverything(Path.Combine(_root.Path, "out"), data, includeOpenClaw: false, zip: false);
        var chats = manifest.Sections.First(s => s.Name.StartsWith("Chats and prompts"));
        Assert.Equal(1, chats.Files);
        Assert.True(chats.Bytes > 10);
        Assert.Null(chats.Note);
    }
}
