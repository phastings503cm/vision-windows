using System.IO;
using System.Text;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Pasting a picture: the HTML shape a browser gives, and the settings that decide what Ctrl+V does.</summary>
public sealed class PastePromptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-paste-{Guid.NewGuid():N}");

    public PastePromptTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A real one-pixel PNG, made by the app's own encoder.</summary>
    private static byte[] OnePixelPng()
    {
        var pixels = new byte[] { 0, 0, 255, 255 };
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, pixels, 4);
        bitmap.Freeze();
        return ImageTools.ToPng(bitmap)!;
    }

    [Fact]
    public void FindsTheSourceOfAnImageInHtml()
    {
        const string html = "<html><body><!--StartFragment--><img src=\"data:image/png;base64,AAAA\" width=10></body></html>";
        Assert.Equal("data:image/png;base64,AAAA", HtmlImage.Url(html));
    }

    [Fact]
    public void FindsAnImageWithSingleQuotes()
    {
        Assert.Equal("https://example.com/a.png", HtmlImage.Url("<img alt='x' src='https://example.com/a.png'>"));
    }

    [Fact]
    public void HtmlWithoutAnImageHasNoSource() =>
        Assert.Null(HtmlImage.Url("<b>no pictures here</b>"));

    [Fact]
    public void AnInlinePictureBecomesAPng()
    {
        var url = "data:image/png;base64," + Convert.ToBase64String(OnePixelPng());
        var png = HtmlImage.Png(url);
        Assert.NotNull(png);
        // And it really is a PNG.
        Assert.Equal(0x89, png![0]);
        Assert.Equal((byte)'P', png[1]);
    }

    [Fact]
    public void ARemotePictureIsNeverFetched()
    {
        // Copying a web page must not make Vision download anything on its own.
        Assert.Null(HtmlImage.Png("https://example.com/a.png"));
    }

    [Fact]
    public void ARubbishDataUrlIsNull() =>
        Assert.Null(HtmlImage.Png("data:image/png;base64,not-really-base64!!"));

    [Fact]
    public void BothPromptBoxSettingsAreOnByDefault()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        Assert.True(config.AutoCorrectPrompts);
        Assert.True(config.PasteAttachmentsEnabled);
    }

    [Fact]
    public void ThePromptBoxSettingsSurviveARestart()
    {
        var path = Path.Combine(_dir, "settings.json");
        var config = new AppConfig(path);
        config.AutoCorrectPrompts = false;
        config.PasteAttachmentsEnabled = false;
        config.Persist();
        config.SaveNow();

        var reloaded = new AppConfig(path);
        Assert.False(reloaded.AutoCorrectPrompts);
        Assert.False(reloaded.PasteAttachmentsEnabled);
    }
}
