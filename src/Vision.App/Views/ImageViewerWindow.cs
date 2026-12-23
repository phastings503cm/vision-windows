using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views;

/// <summary>A screenshot or image file, enlarged, with copy (the button, or right-click the picture) and zoom. It opens as large as
/// the picture, as far as the screen has room for it (<see cref="ImageFit"/>): the picture's own size when that fits, as large as
/// fits when it doesn't, and a full-length page as wide as there is room for, scrolled.</summary>
public sealed class ImageViewerWindow : Window
{
    private readonly BitmapSource _image;
    /// <summary>The file it was opened from, if any: Copy puts it on the clipboard too.</summary>
    private readonly string? _path;
    private readonly ScaleTransform _scale = new(1, 1);

    private ImageViewerWindow(BitmapSource image, string title, string? path)
    {
        _image = image;
        _path = path;
        Title = title;
        // A pixel of the picture is a pixel of the screen: on a high-DPI screen that is less than a unit of the window.
        var dpi = Application.Current?.MainWindow is { } main ? VisualTreeHelper.GetDpi(main).DpiScaleX : 1.0;
        var fit = ImageFit.For(new Size(image.PixelWidth / dpi, image.PixelHeight / dpi),
                               new Size(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height));
        Width = fit.Size.Width;
        Height = fit.Size.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        var picture = new Image { Source = image, Stretch = Stretch.Uniform, LayoutTransform = _scale };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        var menu = new ContextMenu();
        var copyItem = new MenuItem { Header = "Copy Image" };
        copyItem.Click += (_, _) => ImageClipboard.Copy(_image, _path);
        var saveItem = new MenuItem { Header = "Save As…" };
        saveItem.Click += (_, _) => SaveAs();
        menu.Items.Add(copyItem);
        menu.Items.Add(saveItem);
        picture.ContextMenu = menu;
        // Fitted, the picture fills the window (a tall page: its width, scrolled down); at its actual size or zoomed, it scrolls.
        var scroller = new ScrollViewer
        {
            Content = picture,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = fit.Scrolls ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            Padding = new Thickness(12),
        };
        _scroller = scroller;
        _scrolls = fit.Scrolls;
        if (fit.Scrolls) picture.MaxWidth = image.PixelWidth / dpi;
        scroller.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            Zoom(e.Delta > 0 ? 1.15 : 1 / 1.15);
            e.Handled = true;
        };

        var copy = new Button { Content = "Copy", Padding = new Thickness(12, 4, 12, 4) };
        copy.Click += (_, _) => ImageClipboard.Copy(_image, _path);
        var save = new Button { Content = "Save As…", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0) };
        save.Click += (_, _) => SaveAs();
        var fitButton = new Button { Content = "Actual Size", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0) };
        fitButton.Click += (_, _) =>
        {
            var actual = picture.Stretch == Stretch.Uniform;
            picture.Stretch = actual ? Stretch.None : Stretch.Uniform;
            _scale.ScaleX = _scale.ScaleY = 1;
            fitButton.Content = actual ? "Fit" : "Actual Size";
            Scrolling(actual);
        };
        var done = new Button { Content = "Done", Padding = new Thickness(14, 4, 14, 4), IsDefault = true, IsCancel = true };
        done.SetResourceReference(StyleProperty, "AccentButtonStyle");
        done.Click += (_, _) => Close();
        var info = new TextBlock { Text = $"{image.PixelWidth} × {image.PixelHeight}", VerticalAlignment = VerticalAlignment.Center };
        info.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var bar = new DockPanel { Margin = new Thickness(12, 8, 12, 12) };
        DockPanel.SetDock(done, Dock.Right);
        bar.Children.Add(done);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(copy);
        left.Children.Add(save);
        left.Children.Add(fitButton);
        left.Children.Add(new Border { Width = 12 });
        left.Children.Add(info);
        bar.Children.Add(left);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(scroller);
        Content = root;
    }

    private readonly ScrollViewer _scroller;
    /// <summary>The picture is a full-length page, fitted to the window's width and scrolled down.</summary>
    private readonly bool _scrolls;

    private void Zoom(double factor)
    {
        var next = Math.Clamp(_scale.ScaleX * factor, 0.1, 8);
        _scale.ScaleX = _scale.ScaleY = next;
        Scrolling(Math.Abs(next - 1) > 0.001);
    }

    /// <summary>Both ways when the picture may be larger than the window (its actual size, zoomed); else as fitted.</summary>
    private void Scrolling(bool free)
    {
        _scroller.HorizontalScrollBarVisibility = free ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _scroller.VerticalScrollBarVisibility = free || _scrolls ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    /// <summary>Save As…, suggesting the picture's own name (its file's, or the title it was opened with), its bytes kept as
    /// they are when it is a file.</summary>
    private void SaveAs() =>
        _ = ImageClipboard.SaveAsync(this, _path is not null ? Path.GetFileName(_path) : Title is { Length: > 0 } title && title != "Image" ? title : "image.png",
            _path, image: _image);

    public static void Show(Window? owner, BitmapSource image, string title = "Image", string? path = null) =>
        new ImageViewerWindow(image, title, path) { Owner = owner }.Show();

    public static void Show(Window? owner, string path) => Show(owner, path, Path.GetFileName(path));

    /// <summary>The window for a picture file, not shown yet (the self-test renders it); null when it can't be read.</summary>
    internal static ImageViewerWindow? For(string path, string title)
    {
        try
        {
            return ImageTools.Load(File.ReadAllBytes(path)) is { } image ? new ImageViewerWindow(image, title, path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A picture file, under <paramref name="title"/> ("Finished work").</summary>
    public static void Show(Window? owner, string path, string title)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (ImageTools.Load(bytes) is { } image) Show(owner, image, title, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>How the enlarged picture's window opens for one picture (Vision for macOS: EnlargedImageSheet.fit, 0.25).</summary>
public static class ImageFit
{
    /// <summary>What the buttons, the margins and the window's frame take beside the picture.</summary>
    public static readonly Size Chrome = new(56, 120);
    public static readonly Size Smallest = new(480, 360);
    /// <summary>What it opens at for a small picture, which is then shown larger than it is.</summary>
    public static readonly Size Usual = new(900, 640);

    /// <param name="Size">The window's size.</param>
    /// <param name="Scrolls">A picture so tall that fitting it whole would leave a sliver (a full-length page): shown as wide as
    /// there is room for, and scrolled. A phone's or a tablet's screen is tall too, but is looked at whole.</param>
    public readonly record struct Fit(Size Size, bool Scrolls);

    /// <summary>The window for a picture of <paramref name="picture"/> (in screen units), on a screen with <paramref name="screen"/>
    /// to give: the picture's own size when that fits, as large as fits when it doesn't, never smaller than <see cref="Usual"/> if
    /// that fits.</summary>
    public static Fit For(Size picture, Size screen)
    {
        var most = new Size(Math.Max(Smallest.Width, screen.Width * 0.9), Math.Max(Smallest.Height, screen.Height * 0.85));
        var room = new Size(most.Width - Chrome.Width, most.Height - Chrome.Height);
        var wide = Math.Min(1, room.Width / Math.Max(1, picture.Width));
        var tall = Math.Min(1, room.Height / Math.Max(1, picture.Height));
        // (The tallest phone screens are about 2.4 times as high as they are wide.)
        var scrolls = tall < wide / 2 && picture.Height > picture.Width * 2.8;
        var scale = scrolls ? wide : Math.Min(wide, tall);
        var width = Math.Min(most.Width, Math.Max(Math.Min(Usual.Width, most.Width), Math.Round(picture.Width * scale + Chrome.Width)));
        var height = Math.Min(most.Height, Math.Max(Math.Min(Usual.Height, most.Height), Math.Round(picture.Height * scale + Chrome.Height)));
        return new Fit(new Size(width, height), scrolls);
    }
}
