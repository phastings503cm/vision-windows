using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

// MARK: - A picture of a finished goal
//
// Above the prompt box when a goal has just finished with something to look at: "Want to see the result?", why there is something
// to see on one line, Take Screenshot and Not Now (AgentHost.GoalScreenshot.cs). In the transcript, the pictures the agent then
// took: a click on one opens it as large as the picture and the screen allow, with Copy and Save As… (ImageViewerWindow); the
// right-click menu copies or saves it without opening it. Vision for macOS: ScreenshotOfferBanner and WorkShotsCard.

public partial class ChatView
{
    /// <summary>The bar follows the open chat's offer, and steps aside while it works (or its background agents do), and while the
    /// work isn't to be shown at all (Settings › General › Show the work after each iteration: Off).</summary>
    private void OnScreenshotOfferChanged(string? property)
    {
        if (property is nameof(SessionVM.ScreenshotOffer) or nameof(SessionVM.Running) or nameof(SessionVM.RunningBackgroundJobs)) UpdateScreenshotOffer();
        // The plan's line above the prompt box follows the same chat (ChatView.Plan.cs).
        OnPlanStripChanged(property);
    }

    private void UpdateScreenshotOffer()
    {
        var offer = _session is { Running: false } session && session.RunningBackgroundJobs.Count == 0 && _model.Config.WorkPictures != WorkPictures.Off
            ? session.ScreenshotOffer
            : null;
        ScreenshotOfferBanner.Visibility = offer is null ? Visibility.Collapsed : Visibility.Visible;
        if (offer is null) return;
        ScreenshotOfferText.Text = offer.Line;
        ScreenshotOfferBanner.ToolTip = offer.Goal;
        // Take Screenshot, or Record Video for what has to be seen moving.
        TakeScreenshotButton.Content = offer.Button;
        TakeScreenshotButton.ToolTip = offer.ButtonHelp;
        ScreenshotOfferGlyph.Text = offer.Moves ? Icons.Video : Icons.Camera;
    }

    private void TakeScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.Host.TakeGoalScreenshot(session);
    }

    private void NotNowScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.Host.DismissScreenshotOffer(session);
    }

    /// <summary>A picture of the card comes into view: its preview is decoded now, off the UI thread.</summary>
    private void ShotPicture_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ShotThumbnailVM picture) _ = picture.LoadAsync();
    }

    private void ShotPicture_Click(object sender, MouseButtonEventArgs e)
    {
        EnlargeShot(sender);
        e.Handled = true;
    }

    private void OpenShotPicture_Click(object sender, RoutedEventArgs e) => EnlargeShot(sender);

    private void CopyShotPicture_Click(object sender, RoutedEventArgs e)
    {
        // (Not a clip: that would read a whole video here, for nothing.)
        if (ShotOf(sender) is { IsClip: false, Path: { } path } && File.Exists(path) && ImageTools.Load(File.ReadAllBytes(path)) is { } image)
            ImageClipboard.Copy(image, path);
    }

    /// <summary>A card's menu says what its item is: a picture opens, copies and saves as one; a clip (or a GIF that plays) plays, and a
    /// clip saves as a video and shows in Explorer, as on its tool's card.</summary>
    private void ShotMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu, DataContext: ShotThumbnailVM picture }) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "open": item.Header = picture.IsClip || picture.Plays ? "Play" : "Open Image"; break;
                case "copy": item.Visibility = picture.IsClip ? Visibility.Collapsed : Visibility.Visible; break;
                case "save": item.Header = picture.IsClip ? "Save Video…" : "Save As…"; break;
                case "reveal": item.Visibility = picture.IsClip ? Visibility.Visible : Visibility.Collapsed; break;
            }
        }
    }

    private void SaveShotPicture_Click(object sender, RoutedEventArgs e)
    {
        if (ShotOf(sender) is not { Path: { } path } picture || !File.Exists(path)) return;
        if (picture.IsClip) SaveClip(path, picture.Name);
        else _ = ImageClipboard.SaveAsync(Window.GetWindow(this), picture.Name + Path.GetExtension(path), path);
    }

    private void RevealShotPicture_Click(object sender, RoutedEventArgs e)
    {
        if (ShotOf(sender) is { Path: { } path } && File.Exists(path)) ShellIntegration.RevealInExplorer(path);
    }

    /// <summary>Save Video…: where, then the file copied there off the UI thread.</summary>
    private void SaveClip(string path, string name)
    {
        var extension = Path.GetExtension(path);
        var stem = Path.GetFileNameWithoutExtension(name);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = (stem.Length == 0 ? "Video" : stem) + extension,
            Filter = $"Video (*{extension})|*{extension}",
            DefaultExt = extension,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var target = dialog.FileName;
        _ = Task.Run(() => ClipFiles.Copy(path, target));
    }

    /// <summary>The picture whole, at the size it was captured, in a popup of its own; a clip playing round and round in one
    /// (ClipWindow).</summary>
    private void EnlargeShot(object sender)
    {
        if (ShotOf(sender) is not { Path: { } path } picture) return;
        if (!File.Exists(path))
        {
            picture.Missing = true;
            return;
        }
        // (A GIF the work made plays there too.)
        if (picture.IsClip || picture.Plays) ClipWindow.Show(Window.GetWindow(this), path, picture.Name);
        else ImageViewerWindow.Show(Window.GetWindow(this), path, picture.Name);
    }

    /// <summary>The picture a row or its menu item belongs to.</summary>
    private static ShotThumbnailVM? ShotOf(object sender) => sender switch
    {
        FrameworkElement { DataContext: ShotThumbnailVM picture } => picture,
        _ => null,
    };
}
