using System.IO;
using System.Windows;
using System.Windows.Media;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views;
using Vision.App.Views.Settings;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Colour themes in the app: the setting (saved, an unknown one loading as Vision), the resources ThemeService puts
/// over the Fluent theme (and takes away again), previews that save nothing, Settings › Themes, and the Ctrl+Alt+T picker.
/// Each test has its own resources and settings file: nothing touches the app's own or the user's.</summary>
public sealed class ThemeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-themes-{Guid.NewGuid():N}");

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

    /// <summary>Settings in the test's folder, written first so loading them migrates nothing.</summary>
    private AppConfig Config(string? colorTheme = null, string theme = "system")
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        var stored = colorTheme is null
            ? $$"""{"theme":"{{theme}}","swapperConnections":[],"legacyAwsProfilePinned":true}"""
            : $$"""{"theme":"{{theme}}","colorTheme":"{{colorTheme}}","swapperConnections":[],"legacyAwsProfilePinned":true}""";
        File.WriteAllText(path, stored);
        return new AppConfig(path);
    }

    private static Color ColorOf(ResourceDictionary resources, string key) => Assert.IsType<SolidColorBrush>(resources[key]).Color;

    private static Color Rgb(uint rgb, byte alpha = 0xFF) => Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    // MARK: - The setting

    [Fact]
    public void TheColourThemeIsSavedAndAnUnknownOneLoadsAsVision()
    {
        Assert.Equal("vision", Config().ColorTheme); // settings from before colour themes
        Assert.Equal("vision", Config("no-such-theme").ColorTheme);

        var config = Config("vision");
        config.ColorTheme = "abyss";
        config.SaveNow();
        Assert.Equal("abyss", new AppConfig(Path.Combine(_dir, "settings.json")).ColorTheme);
        Assert.Contains("\"colorTheme\": \"abyss\"", File.ReadAllText(Path.Combine(_dir, "settings.json")));
    }

    // MARK: - ThemeService

    [Fact]
    public void AFixedDarkThemeSetsDarkModeAndItsColours()
    {
        UiThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var service = new ThemeService(resources, systemIsDark: false);
            service.ApplyColorTheme(ThemeCatalog.Theme("graphite"), "light");

            Assert.Equal(ThemeMode.Dark, service.AppliedMode);
            Assert.True(service.IsDark);
            Assert.Equal(Rgb(0x1E1F22), ColorOf(resources, "CanvasBrush"));
            Assert.Equal(Rgb(0x1E1F22), ColorOf(resources, "SolidBackgroundFillColorBaseBrush"));
            Assert.Equal(Rgb(0x2A2C30), ColorOf(resources, "ComposerBrush"));
            Assert.Equal(Rgb(0x2F3238), ColorOf(resources, "UserBubbleBrush"));
            Assert.Equal(Rgb(0x18191B), ColorOf(resources, "EditorBackgroundBrush"));
            Assert.Equal(Rgb(0x1A1B1E), ColorOf(resources, "LayerFillColorDefaultBrush"));
            Assert.Equal(Rgb(0x8AB4F8), ColorOf(resources, "AccentFillColorDefaultBrush"));
            Assert.Equal(Rgb(0x8AB4F8, 0xE6), ColorOf(resources, "AccentFillColorSecondaryBrush"));
            Assert.Equal(Rgb(0x8AB4F8, 0xCC), ColorOf(resources, "AccentFillColorTertiaryBrush"));
            Assert.Equal(Rgb(0x8AB4F8), Assert.IsType<Color>(resources["SystemAccentColor"]));
            // Fluent's own names for what it draws in the accent: selection in a text box, a selected list item.
            Assert.Equal(Rgb(0x8AB4F8), ColorOf(resources, "TextControlSelectionHighlightColor"));
            Assert.Equal(Rgb(0x8AB4F8), ColorOf(resources, "ListBoxItemSelectedBackgroundThemeBrush"));
            Assert.Equal(Rgb(0x0B1A33), ColorOf(resources, "ListBoxItemSelectedForegroundThemeBrush"));
            Assert.Equal(Rgb(0x0B1A33), ColorOf(resources, "TextOnAccentFillColorPrimaryBrush"));
            // Selected text sits on the accent: dark on Graphite's light blue, not white.
            Assert.Equal(Rgb(0x0B1A33), ColorOf(resources, "TextOnAccentFillColorSelectedTextBrush"));
            Assert.False(resources.Contains("TextFillColorPrimaryBrush")); // Graphite keeps Windows' text colour
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ATextColourTintsPrimarySecondaryAndTertiaryText()
    {
        UiThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var service = new ThemeService(resources);
            service.ApplyColorTheme(ThemeCatalog.Theme("fjord"), "system");

            Assert.Equal(Rgb(0xECEFF4), ColorOf(resources, "TextFillColorPrimaryBrush"));
            Assert.Equal(Rgb(0xECEFF4), ColorOf(resources, "WindowForeground")); // what text without a colour of its own inherits
            Assert.Equal(Rgb(0xECEFF4, 0xC0), ColorOf(resources, "TextFillColorSecondaryBrush"));
            Assert.Equal(Rgb(0xECEFF4, 0x8C), ColorOf(resources, "TextFillColorTertiaryBrush"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void GoingBackToVisionTakesTheOtherThemesOverridesAway()
    {
        UiThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var service = new ThemeService(resources, systemIsDark: false);
            service.ApplyColorTheme(ThemeCatalog.Theme("nightshade"), "system");
            Assert.True(resources.Contains("LayerFillColorDefaultBrush"));
            Assert.True(resources.Contains("TextFillColorPrimaryBrush"));

            service.ApplyColorTheme(ThemeCatalog.Theme("vision"), "system");
            Assert.False(service.Overrides.Contains("LayerFillColorDefaultBrush"));
            Assert.False(resources.Contains("LayerFillColorDefaultBrush"));
            Assert.False(resources.Contains("TextFillColorPrimaryBrush"));
            Assert.False(resources.Contains("SidebarBrush"));
            // One dictionary, swapped in place, not one per theme.
            Assert.Single(resources.MergedDictionaries);
            Assert.Same(service.Overrides, resources.MergedDictionaries[0]);
            Assert.Equal(ThemeMode.System, service.AppliedMode);
            Assert.Equal(Rgb(0xFAF9F5), ColorOf(resources, "CanvasBrush"));
            Assert.Equal(Rgb(0xD97757), ColorOf(resources, "AccentFillColorDefaultBrush"));
            Assert.Equal(Rgb(0xFFFFFF), ColorOf(resources, "TextOnAccentFillColorPrimaryBrush"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void VisionFollowsTheLightOrDarkChoice()
    {
        UiThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var service = new ThemeService(resources, systemIsDark: false);
            service.ApplyColorTheme(ThemeCatalog.Default, "dark");
            Assert.Equal(ThemeMode.Dark, service.AppliedMode);
            Assert.True(service.IsDark);
            Assert.Equal(Rgb(0x262624), ColorOf(resources, "CanvasBrush"));
            Assert.Equal(Rgb(0x1F1E1D), ColorOf(resources, "EditorBackgroundBrush"));

            service.Apply("light");
            Assert.Equal(ThemeMode.Light, service.AppliedMode);
            Assert.False(service.IsDark);
            Assert.Equal(Rgb(0xFAF9F5), ColorOf(resources, "CanvasBrush"));

            // A theme with its own appearance ignores the choice.
            service.ApplyColorTheme(ThemeCatalog.Theme("paper"), "dark");
            Assert.Equal(ThemeMode.Light, service.AppliedMode);
            Assert.False(service.IsDark);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void APreviewStandsInForTheChosenThemeUntilItIsCleared()
    {
        UiThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var service = new ThemeService(resources, systemIsDark: false);
            var changes = 0;
            service.Changed += () => changes++;
            service.ApplyColorTheme(ThemeCatalog.Default, "system");
            Assert.Equal(1, changes);

            service.Preview(ThemeCatalog.Theme("abyss"));
            Assert.Equal("abyss", service.Current.Id);
            Assert.Equal("vision", service.Chosen.Id);
            Assert.Equal(ThemeMode.Dark, service.AppliedMode);
            Assert.Equal(Rgb(0x0F1A2B), ColorOf(resources, "CanvasBrush"));
            Assert.Equal(2, changes);

            service.Preview(null);
            Assert.Equal("vision", service.Current.Id);
            Assert.Null(service.Previewing);
            Assert.Equal(ThemeMode.System, service.AppliedMode);
            Assert.Equal(Rgb(0xFAF9F5), ColorOf(resources, "CanvasBrush"));
            Assert.Equal(3, changes);

            // Nothing changes, nothing is redrawn.
            service.Preview(null);
            service.Preview(ThemeCatalog.Default);
            Assert.Equal(3, changes);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void TheServiceFollowsTheSettings()
    {
        UiThread.Run(() =>
        {
            var config = Config("vision");
            var resources = new ResourceDictionary();
            var service = new ThemeService(resources, systemIsDark: false);
            service.Attach(config);
            Assert.Equal("vision", service.Current.Id);

            config.ColorTheme = "evergreen";
            Assert.Equal("evergreen", service.Current.Id);
            Assert.Equal(Rgb(0x1B2620), ColorOf(resources, "CanvasBrush"));

            config.ColorTheme = "vision";
            config.Theme = "dark";
            Assert.Equal(ThemeMode.Dark, service.AppliedMode);
            Assert.Equal(Rgb(0x262624), ColorOf(resources, "CanvasBrush"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void TitleBarColoursAreColorRefs()
    {
        Assert.Equal(0x00332211u, ThemeService.ColorRef(0x112233));
        Assert.Equal(0x005777D9u, ThemeService.ColorRef(0xD97757));
    }

    // MARK: - Settings › Themes

    [Fact]
    public void TheThemesPageShowsFifteenCardsAndAClickChoosesOne()
    {
        UiThread.Run(() =>
        {
            var config = Config("vision");
            var page = new ThemesPage(config);
            Assert.Equal(15, page.Cards.Count);
            Assert.Equal(ThemeCatalog.All.Select(t => t.Id), page.Cards.Select(c => (string)c.Tag));
            Assert.Equal(["vision"], page.Cards.Where(c => c.IsChecked == true).Select(c => (string)c.Tag));

            page.Cards.Single(c => (string)c.Tag == "paper").IsChecked = true;
            Assert.Equal("paper", config.ColorTheme);
            return Task.CompletedTask;
        });
    }

    // MARK: - The picker (Ctrl+Alt+T)

    private (AppConfig Config, ThemeService Service, ThemePickerWindow Picker) Picker(string chosen = "vision")
    {
        var config = Config(chosen);
        var service = new ThemeService(new ResourceDictionary(), systemIsDark: false);
        service.Attach(config);
        return (config, service, new ThemePickerWindow(config, service));
    }

    [Fact]
    public void DownPreviewsTheNextThemeWithoutSavingAndEscGoesBack()
    {
        UiThread.Run(() =>
        {
            var (config, service, picker) = Picker();
            Assert.Equal("vision", picker.Highlighted);

            picker.Move(1);
            Assert.Equal("paper", picker.Highlighted);
            Assert.Equal("paper", service.Current.Id);
            Assert.Equal("vision", config.ColorTheme);

            picker.Cancel();
            Assert.Equal("vision", service.Current.Id);
            Assert.Null(service.Previewing);
            Assert.Equal("vision", config.ColorTheme);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void DownDownEnterKeepsTheThirdTheme()
    {
        UiThread.Run(() =>
        {
            var (config, service, picker) = Picker();
            picker.Move(1);
            picker.Move(1);
            picker.Commit();
            Assert.Equal("graphite", config.ColorTheme);
            Assert.Equal("graphite", service.Current.Id);
            Assert.Null(service.Previewing);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void UpFromTheFirstThemeWrapsToTheLast()
    {
        UiThread.Run(() =>
        {
            var (_, service, picker) = Picker();
            picker.Move(-1);
            Assert.Equal("vapor", picker.Highlighted);
            Assert.Equal("vapor", service.Current.Id);
            picker.Move(1);
            Assert.Equal("vision", picker.Highlighted);
            Assert.Null(service.Previewing); // back on the saved one: nothing to preview
            picker.Cancel();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void TypingFiltersAndPreviewsTheFirstMatch()
    {
        UiThread.Run(() =>
        {
            var (config, service, picker) = Picker();
            picker.Query = "pink";
            Assert.Equal(["bubblegum", "vapor"], picker.Shown);
            Assert.Equal("bubblegum", picker.Highlighted);
            Assert.Equal("bubblegum", service.Current.Id);

            picker.Move(1);
            Assert.Equal("vapor", picker.Highlighted);
            // Still in the results: typing more keeps it.
            picker.Query = "pink serif";
            Assert.Equal(["vapor"], picker.Shown);
            Assert.Equal("vapor", picker.Highlighted);

            // Nothing matches: the list says so, and Enter keeps the theme last shown.
            picker.Query = "no such theme";
            Assert.Empty(picker.Shown);
            Assert.True(picker.ShowsNothing);
            picker.Commit();
            Assert.Equal("vapor", config.ColorTheme);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ThePickerStartsOnTheSavedTheme()
    {
        UiThread.Run(() =>
        {
            var (_, service, picker) = Picker("ember");
            Assert.Equal("ember", picker.Highlighted);
            Assert.Equal(15, picker.Shown.Count);
            picker.Move(1);
            Assert.Equal("bubblegum", service.Current.Id);
            picker.Cancel();
            Assert.Equal("ember", service.Current.Id);
            return Task.CompletedTask;
        });
    }
}
