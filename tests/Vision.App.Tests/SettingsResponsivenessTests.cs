using System.ComponentModel;
using System.IO;
using Vision.App.Model;
using Vision.App.Views.Settings;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from SettingsResponsivenessTests.swift (Vision for macOS 0.22): the custom terms commit their trimmed lines
/// once, a save seals them only when they changed, settings.json is written off the UI thread, and every setting still
/// round-trips.</summary>
public sealed class SettingsResponsivenessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-settings-responsive-{Guid.NewGuid():N}");

    private string Settings => Path.Combine(_dir, "settings.json");

    public SettingsResponsivenessTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void TheTermsBoxCommitsTrimmedNonEmptyLines()
    {
        Assert.Equal(["Acme", "Bluebird"], PrivacySettings.LinesOf("  Acme \n\n Bluebird\n   \n"));
        Assert.Equal(["Acme", "re:PRJ-\\d+"], PrivacySettings.LinesOf("  Acme \n\n re:PRJ-\\d+ \r\n"));
        Assert.Empty(PrivacySettings.LinesOf(""));
    }

    [Fact]
    public void BlankLinesAndSpacesCommitNothing()
    {
        var config = new AppConfig(Settings);
        Assert.True(config.CommitCustomTerms("Acme\nBluebird"));
        var raised = 0;
        config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppConfig.Privacy)) raised++;
        };

        Assert.False(config.CommitCustomTerms("  Acme  \n\n Bluebird \r\n\n"));
        Assert.Equal(0, raised);
        Assert.Equal(["Acme", "Bluebird"], config.Privacy.TermLines);

        Assert.True(config.CommitCustomTerms("Acme\nBluebird\nZebra"));
        Assert.Equal(1, raised);
        Assert.Equal(["Acme", "Bluebird", "Zebra"], config.Privacy.TermLines);
    }

    [Fact]
    public void ASettingChangeSealsTheTermsOnlyWhenTheyChanged()
    {
        var config = new AppConfig(Settings);
        config.CommitCustomTerms("Acme Corp\nJane Doe"); // saved, so sealed
        Assert.Equal(1, config.SealCount);

        config.EditorFontSize = 15;
        config.SidebarWidth = 300;
        config.PlanPanelWidth = 420;
        config.SaveNow();
        Assert.Equal(1, config.SealCount); // three saves, no sealing

        config.CommitCustomTerms("Acme Corp\nJane Doe\nBluebird");
        Assert.Equal(2, config.SealCount); // sealed again only for new terms

        var again = new AppConfig(Settings);
        Assert.Equal(["Acme Corp", "Jane Doe", "Bluebird"], again.Privacy.TermLines);
        Assert.Equal(15, again.EditorFontSize);
    }

    [Fact]
    public void AnUnchangedSaveDoesNotWriteTheFileAgain()
    {
        var config = new AppConfig(Settings);
        config.SaveNow();
        var writes = config.FileWrites;
        config.SaveNow();
        config.SaveNow();
        Assert.Equal(writes, config.FileWrites);

        config.EditorFontSize = 17; // a change is written
        Assert.Equal(writes + 1, config.FileWrites);
    }

    [Fact]
    public void AFileSomethingElseWroteIsWrittenAgain()
    {
        var config = new AppConfig(Settings);
        config.EditorWraps = true;
        File.WriteAllText(Settings, "{}");
        File.SetLastWriteTimeUtc(Settings, DateTime.UtcNow.AddMinutes(1));

        config.SaveNow();

        Assert.True(new AppConfig(Settings).EditorWraps);
    }

    [Fact]
    public void ABackgroundWriteLandsAndFlushWaitsForIt()
    {
        var config = new AppConfig(Settings);
        config.SaveNow();
        config.EditorFontSize = 21; // (no WPF application here: written at once; the background write below writes it again)
        File.Delete(Settings);

        config.SaveInBackground();
        config.Flush();

        Assert.Equal(21, new AppConfig(Settings).EditorFontSize);
    }

    [Fact]
    public void ALateBackgroundWriteNeverLandsOverANewerSave()
    {
        var config = new AppConfig(Settings);
        for (var i = 0; i < 20; i++)
        {
            config.EditorFontSize = 10 + i;
            config.SaveInBackground();
        }
        config.EditorFontSize = 99;
        config.SaveNow();
        config.Flush();

        Assert.Equal(99, new AppConfig(Settings).EditorFontSize);
    }

    [Fact]
    public void EverySettingStillRoundTrips()
    {
        var config = new AppConfig(Settings)
        {
            Preset = PermissionPreset.FullAccess.RawValue(),
            EditorFontSize = 15,
            EditorWraps = true,
            TerminalFontSize = 11,
            AgentShell = AgentShell.CmdPreference,
            LastMode = "code",
            CheckForUpdates = false,
            ComputerToolsEnabled = false,
            AutoCorrectPrompts = false,
            PasteAttachmentsEnabled = false,
            MachineOwnAppsOnly = true,
            SidebarWidth = 333,
            QueuePanelOpen = true,
            PlanPanelWidth = 420,
            ValidationRetryCap = 4,
            MemoryEnabled = false,
            SubagentsUsePrimary = false,
            PicturesPerRequest = 4,
            GitSyncEnabled = false,
            ApiServerPort = 9000,
            AgentSavesSkills = false,
        };
        config.RecentProjects.Add(@"C:\a");
        config.RecentProjects.Add(@"C:\b");
        config.SetSkillEnabled("x", false);
        config.SetSkillsFor("chat", new SessionSkillSelection(["s"], Auto: false));
        config.Privacy = config.Privacy with { Emails = false };
        config.CommitCustomTerms("Acme");
        config.SaveNow();

        var again = new AppConfig(Settings);
        Assert.Equal(PermissionPreset.FullAccess.RawValue(), again.Preset);
        Assert.Equal([@"C:\a", @"C:\b"], again.RecentProjects);
        Assert.Contains("x", again.DisabledSkills);
        Assert.Equal(["s"], again.SkillsFor("chat").Pinned);
        Assert.False(again.SkillsFor("chat").Auto);
        Assert.Equal(15, again.EditorFontSize);
        Assert.True(again.EditorWraps);
        Assert.Equal(11, again.TerminalFontSize);
        Assert.Equal(AgentShell.CmdPreference, again.AgentShell);
        Assert.Equal("code", again.LastMode);
        Assert.False(again.CheckForUpdates);
        Assert.False(again.ComputerToolsEnabled);
        Assert.False(again.AutoCorrectPrompts);
        Assert.False(again.PasteAttachmentsEnabled);
        Assert.True(again.MachineOwnAppsOnly);
        Assert.Equal(333, again.SidebarWidth);
        Assert.True(again.QueuePanelOpen);
        Assert.Equal(420, again.PlanPanelWidth);
        Assert.Equal(4, again.ValidationRetryCap);
        Assert.False(again.MemoryEnabled);
        Assert.False(again.SubagentsUsePrimary);
        Assert.Equal(4, again.PicturesPerRequest);
        Assert.False(again.GitSyncEnabled);
        Assert.Equal(9000, again.ApiServerPort);
        Assert.False(again.AgentSavesSkills);
        Assert.False(again.Privacy.Emails);
        Assert.Equal(["Acme"], again.Privacy.TermLines);
    }

    [Fact]
    public void TheFoldedSensitiveDataHeadingSaysWhetherMaskingIsOn()
    {
        Assert.Equal("Masked for models that aren't private", ModelsPage.PrivacyStateText(PrivacySettings.Default));
        Assert.Equal("Not masked", ModelsPage.PrivacyStateText(PrivacySettings.Default with { Mask = false }));
        Assert.Equal("Spark ×3", ModelsPage.FleetChipText("Spark", 3));
    }
}
