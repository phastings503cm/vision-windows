using Vision.Core;

namespace Vision.Core.Tests.Appearance;

/// <summary>The colour themes: fifteen of them, three at each level of wildness, each one readable (ThemeCatalogTests on
/// the Mac).</summary>
public sealed class ThemeCatalogTests
{
    [Fact]
    public void FifteenThemesThreeAtEachLevel()
    {
        Assert.Equal(15, ThemeCatalog.All.Count);
        foreach (var level in ThemeWildnessText.All)
            Assert.True(ThemeCatalog.Themes(level).Count == 3, level.Label());
        Assert.Equal(15, ThemeCatalog.All.Select(t => t.Id).Distinct().Count());
        Assert.Equal(15, ThemeCatalog.All.Select(t => t.Name).Distinct().Count());
        // Calmest first.
        Assert.Equal(ThemeCatalog.All.Select(t => t.Wildness).Order(), ThemeCatalog.All.Select(t => t.Wildness));
    }

    [Fact]
    public void TheDefaultIsTheWarmVisionThemeAndUnknownIdsFallBackToIt()
    {
        Assert.Equal(ThemeCatalog.DefaultId, ThemeCatalog.Default.Id);
        Assert.Equal("vision", ThemeCatalog.Default.Id);
        Assert.Equal(ThemeAppearance.System, ThemeCatalog.Default.Appearance);
        Assert.Equal("vision", ThemeCatalog.Theme("no-such-theme").Id);
        Assert.Equal("vision", ThemeCatalog.Theme(null).Id);
        Assert.Equal(ThemeTypeface.Monospaced, ThemeCatalog.Theme("phosphor").Typeface);
    }

    /// <summary>Text on the canvas, and the label on the accent, stay readable (body text on the canvas 4.5:1; the label on
    /// the accent 2.5:1 at the least).</summary>
    [Fact]
    public void EveryThemeIsReadable()
    {
        foreach (var theme in ThemeCatalog.All)
        {
            foreach (var dark in new[] { false, true })
            {
                if (theme.Appearance != ThemeAppearance.System && theme.IsDark(dark) != dark) continue;
                var canvas = theme.Canvas.Value(dark);
                if (theme.Text is { } text)
                {
                    var ratio = ThemeCatalog.Contrast(text.Value(dark), canvas);
                    Assert.True(ratio >= 4.5, $"{theme.Name} text: {ratio:F2}");
                }
                var label = ThemeCatalog.Contrast(theme.OnAccent.Value(dark), theme.Accent.Value(dark));
                Assert.True(label >= 2.5, $"{theme.Name} label on its accent: {label:F2}");
            }
        }
    }

    [Fact]
    public void SearchMatchesNameBlurbAndLevel()
    {
        Assert.Equal(15, ThemeCatalog.Search("").Count);
        Assert.Equal(["bubblegum", "vapor"], ThemeCatalog.Search("pink").Select(t => t.Id).Order(StringComparer.Ordinal));
        Assert.Equal(3, ThemeCatalog.Search("unhinged").Count);
        Assert.Equal(["neon-sunset"], ThemeCatalog.Search("neon sun").Select(t => t.Id));
        // Any case, any spacing.
        Assert.Equal(["neon-sunset"], ThemeCatalog.Search("  NEON   Sun ").Select(t => t.Id));
        Assert.Empty(ThemeCatalog.Search("no such theme anywhere"));
    }

    [Fact]
    public void Contrast()
    {
        Assert.Equal(21, ThemeCatalog.Contrast(0x000000, 0xFFFFFF), 0.01);
        Assert.Equal(1, ThemeCatalog.Contrast(0x777777, 0x777777), 0.001);
        Assert.Equal(ThemeCatalog.Contrast(0x123456, 0xFEDCBA), ThemeCatalog.Contrast(0xFEDCBA, 0x123456), 1e-9);
    }

    [Fact]
    public void ASwatchGivesItsLightOrDarkValue()
    {
        var vision = ThemeCatalog.Theme("vision");
        Assert.Equal(0xFAF9F5u, vision.Canvas.Value(dark: false));
        Assert.Equal(0x262624u, vision.Canvas.Value(dark: true));
        Assert.Equal(0xFFFFFFu, vision.OnAccent.Value(dark: true)); // white on the accent unless a theme says otherwise
        Assert.True(ThemeCatalog.Theme("graphite").IsDark(systemIsDark: false));
        Assert.False(ThemeCatalog.Theme("paper").IsDark(systemIsDark: true));
        Assert.True(vision.IsDark(systemIsDark: true));
        Assert.Null(vision.Sidebar);
        Assert.Null(vision.Text);
    }
}
