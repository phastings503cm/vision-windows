using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Vision.App.Model;

namespace Vision.App.Views;

/// <summary>A clip in a popup of its own, playing round and round, with Save… and Done (Vision for macOS 0.26: ClipSheet). The popup opens
/// as large as the clip, as far as the screen has room for it; the file stays where the chat keeps it and is played from there. Windows'
/// own player plays it (WPF's MediaElement, on Media Foundation); a GIF plays as its own pictures (GifPlayer).</summary>
public sealed class ClipWindow : Window
{
    private readonly string _file;
    private readonly string _name;
    private readonly MediaElement _player;
    private readonly TextBlock _problem;
    private readonly Border _stage = new() { CornerRadius = new CornerRadius(8), ClipToBounds = true };
    private readonly bool _isGif;

    private ClipWindow(string file, string name)
    {
        _file = file;
        _name = name;
        Title = name;
        Width = 1280;
        Height = 800;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        _player = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close,
            Stretch = Stretch.Uniform,
            IsMuted = true,
            Source = new Uri(file),
        };
        _player.MediaOpened += (_, _) => FitToClip();
        // Round and round.
        _player.MediaEnded += (_, _) =>
        {
            _player.Position = TimeSpan.Zero;
            _player.Play();
        };
        _player.MediaFailed += (_, _) => ShowProblem(File.Exists(_file) ? ClipFiles.Unreadable : ClipFiles.Gone);
        _problem = new TextBlock { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var save = new Button { Content = "Save…", Padding = new Thickness(12, 4, 12, 4) };
        save.Click += (_, _) => Save();
        var done = new Button { Content = "Done", Padding = new Thickness(12, 4, 12, 4), IsDefault = true, IsCancel = true };
        done.Click += (_, _) => Close();
        var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        DockPanel.SetDock(done, Dock.Right);
        buttons.Children.Add(save);
        buttons.Children.Add(done);

        _isGif = string.Equals(Path.GetExtension(file), ".gif", StringComparison.OrdinalIgnoreCase);
        _stage.Child = _isGif ? null : _player;
        var stage = new Grid();
        stage.Children.Add(_stage);
        stage.Children.Add(_problem);
        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(stage);
        Content = root;
        Loaded += (_, _) =>
        {
            if (!File.Exists(_file))
            {
                ShowProblem(ClipFiles.Gone);
                save.IsEnabled = false;
                return;
            }
            if (_isGif) _ = PlayGifAsync();
            else _player.Play();
        };
        Closed += (_, _) =>
        {
            _player.Stop();
            _player.Close();
        };
    }

    /// <summary>Open <paramref name="file"/> in a popup over <paramref name="owner"/>, playing.</summary>
    public static void Show(Window? owner, string file, string name)
    {
        var window = new ClipWindow(file, name) { Owner = owner };
        window.Show();
    }

    /// <summary>A GIF: its pictures are read off the UI thread, then go round.</summary>
    private async Task PlayGifAsync()
    {
        var file = _file;
        var read = await Task.Run(() => GifPlayer.Read(file));
        if (read is not { } gif)
        {
            ShowProblem(ClipFiles.Unreadable);
            return;
        }
        _stage.Child = GifPlayer.Playing(gif.Frames, gif.Delays);
        FitTo(gif.Frames[0].PixelWidth, gif.Frames[0].PixelHeight);
    }

    private void ShowProblem(string text)
    {
        _problem.Text = text;
        _problem.Visibility = Visibility.Visible;
        _stage.Visibility = Visibility.Collapsed;
    }

    /// <summary>As large as the clip, as far as the screen has room for it.</summary>
    private void FitToClip() => FitTo(_player.NaturalVideoWidth, _player.NaturalVideoHeight);

    private void FitTo(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var fit = ImageFit.For(new Size(width / dpi, height / dpi + 50),
                               new Size(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height));
        Width = fit.Size.Width;
        Height = fit.Size.Height;
    }

    /// <summary>Ask where, then copy the file there (off the UI thread).</summary>
    private void Save()
    {
        var extension = Path.GetExtension(_file);
        var stem = Path.GetFileNameWithoutExtension(_name);
        var dialog = new SaveFileDialog
        {
            FileName = (stem.Length == 0 ? "Video" : stem) + extension,
            Filter = _isGif ? "GIF image (*.gif)|*.gif" : $"Video (*{extension})|*{extension}",
            DefaultExt = extension,
        };
        if (dialog.ShowDialog(this) != true) return;
        var target = dialog.FileName;
        var file = _file;
        _ = Task.Run(() => ClipFiles.Copy(file, target));
    }
}
