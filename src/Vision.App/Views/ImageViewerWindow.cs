using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views;

/// <summary>A screenshot or image file, enlarged, with copy (the button, or right-click the picture) and zoom.</summary>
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
        Width = Math.Clamp(image.PixelWidth + 40, 480, SystemParameters.WorkArea.Width * 0.85);
        Height = Math.Clamp(image.PixelHeight + 110, 360, SystemParameters.WorkArea.Height * 0.85);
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
        var scroller = new ScrollViewer
        {
            Content = picture,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12),
        };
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
        var fit = new Button { Content = "Actual Size", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(8, 0, 0, 0) };
        fit.Click += (_, _) =>
        {
            var actual = picture.Stretch == Stretch.Uniform;
            picture.Stretch = actual ? Stretch.None : Stretch.Uniform;
            _scale.ScaleX = _scale.ScaleY = 1;
            fit.Content = actual ? "Fit" : "Actual Size";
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
        left.Children.Add(fit);
        left.Children.Add(new Border { Width = 12 });
        left.Children.Add(info);
        bar.Children.Add(left);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(scroller);
        Content = root;
    }

    private void Zoom(double factor)
    {
        var next = Math.Clamp(_scale.ScaleX * factor, 0.1, 8);
        _scale.ScaleX = _scale.ScaleY = next;
    }

    /// <summary>Save As…, suggesting the picture's own name (its file's, or the title it was opened with), its bytes kept as
    /// they are when it is a file.</summary>
    private void SaveAs() =>
        _ = ImageClipboard.SaveAsync(this, _path is not null ? Path.GetFileName(_path) : Title is { Length: > 0 } title && title != "Image" ? title : "image.png",
            _path, image: _image);

    public static void Show(Window? owner, BitmapSource image, string title = "Image", string? path = null) =>
        new ImageViewerWindow(image, title, path) { Owner = owner }.Show();

    public static void Show(Window? owner, string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (ImageTools.Load(bytes) is { } image) Show(owner, image, Path.GetFileName(path), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
