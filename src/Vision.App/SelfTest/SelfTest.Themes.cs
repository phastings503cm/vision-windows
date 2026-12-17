using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;

namespace Vision.App;

// MARK: - Colour themes: --color-theme, the quick picker, and the chat in two loud themes

public sealed partial class SelfTest
{
    /// <summary><c>--color-theme &lt;id&gt;</c>: every scene drawn in this colour theme (an id from <see cref="ThemeCatalog"/>). Null:
    /// Vision, and the pictures keep their usual names.</summary>
    public string? ColorTheme { get; init; }

    /// <summary>What the run's pictures and report are named after: "light", "dark", or "light-phosphor" with a colour theme.</summary>
    private string RunName => ColorTheme is null ? Theme ?? "light" : $"{Theme ?? "light"}-{ColorTheme}";

    private static string? ColorThemeArgument(string[] args)
    {
        var index = Array.FindIndex(args, a => a.Equals("--color-theme", StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal) ? args[index + 1] : null;
    }

    /// <summary>The Color Theme picker over the demo chat, the Down key moving it on to Neon Sunset, which the window behind
    /// it shows (nothing saved), then Esc going back; and the chat in Phosphor (everything monospaced) and Vapor (serif text, code
    /// still monospaced). Each check reads back what the app actually shows.</summary>
    private async Task CaptureThemes(MainWindow window, AppModel model, SessionVM chat)
    {
        var themes = ThemeService.Instance;
        var saved = model.Config.ColorTheme;
        model.Mode = WorkspaceMode.Chat;
        model.Select(chat.Id);
        await Settle(600);

        var picker = new ThemePickerWindow(model.Config);
        try
        {
            picker.ShowOver(window);
            await Settle(600);
            const string target = "neon-sunset";
            var ids = ThemeCatalog.All.Select(t => t.Id).ToList();
            var steps = (ids.IndexOf(target) - ids.IndexOf(saved) + ids.Count) % ids.Count;
            for (var i = 0; i < steps; i++) picker.Move(1);
            await Settle(900);
            if (picker.Highlighted != target) throw new InvalidOperationException($"the picker is on {picker.Highlighted}");
            if (themes.Current.Id != target) throw new InvalidOperationException($"the window shows {themes.Current.Id}, not the previewed {target}");
            if (model.Config.ColorTheme != saved) throw new InvalidOperationException("previewing a theme saved it");
            CaptureOver(window, picker, "theme-picker");

            picker.Query = "pink";
            await Settle(300);
            var pink = string.Join(", ", picker.Shown);
            if (pink != "bubblegum, vapor") throw new InvalidOperationException($"\"pink\" lists {pink}");
            Note($"theme picker: {steps} steps down showed {target} without saving it; \"pink\" lists {pink} and previews {themes.Current.Id}");

            picker.Cancel();
            await Settle(600);
            if (themes.Current.Id != saved) throw new InvalidOperationException($"Esc left the window in {themes.Current.Id}");
            if (model.Config.ColorTheme != saved) throw new InvalidOperationException("Esc saved a theme");
        }
        catch (Exception error)
        {
            Fail("theme-picker", error);
        }
        finally
        {
            picker.Cancel();
        }

        foreach (var id in new[] { "phosphor", "vapor" })
        {
            if (id == saved) continue;
            try
            {
                model.Config.ColorTheme = id;
                await Settle(900);
                var theme = ThemeCatalog.Theme(id);
                if (themes.Current.Id != id) throw new InvalidOperationException($"choosing {id} shows {themes.Current.Id}");
                var canvas = (Application.Current.TryFindResource("CanvasBrush") as SolidColorBrush)?.Color;
                if (canvas != ThemeService.ToColor(theme.Canvas.Value(themes.IsDark)))
                    throw new InvalidOperationException($"the canvas is {canvas} in {id}");
                var expected = ThemeService.FontFor(theme.Typeface).Source;
                if (window.FontFamily.Source != expected) throw new InvalidOperationException($"the window's text is in {window.FontFamily.Source}, not {expected}");
                var mono = ((FontFamily)Application.Current.FindResource("MonoFont")).Source;
                var code = MonoTextBlocks(window).ToList();
                if (code.FirstOrDefault(t => t.FontFamily.Source != mono) is { } lost)
                    throw new InvalidOperationException($"\"{lost.Text}\" lost its monospaced font in {id} ({lost.FontFamily.Source})");
                Note($"colour theme {id}: canvas {canvas}, text in {window.FontFamily.Source}, {code.Count} code lines still in {mono}");
                Capture(window, $"chat-theme-{id}");
            }
            catch (Exception error)
            {
                Fail($"chat-theme-{id}", error);
            }
        }
        model.Config.ColorTheme = saved;
        await Settle(600);
    }

    /// <summary>Text the app sets in its code style (MonoText) in <paramref name="root"/>'s visual tree.</summary>
    private static IEnumerable<TextBlock> MonoTextBlocks(DependencyObject root)
    {
        var style = Application.Current.TryFindResource("MonoText") as Style;
        if (style is null) yield break;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is TextBlock { IsVisible: true } block && ReferenceEquals(block.Style, style) && block.Text.Length > 0) yield return block;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) stack.Push(VisualTreeHelper.GetChild(node, i));
        }
    }

    /// <summary>One picture of <paramref name="front"/> where it sits over <paramref name="back"/>'s client area (a picker is a
    /// window of its own, so a capture of the main window alone doesn't show it).</summary>
    private void CaptureOver(Window back, Window front, string name)
    {
        try
        {
            back.UpdateLayout();
            front.UpdateLayout();
            if (VisualTreeHelper.GetChildrenCount(back) == 0 || VisualTreeHelper.GetChild(back, 0) is not FrameworkElement root)
                throw new InvalidOperationException("The window has no content.");
            var dpi = VisualTreeHelper.GetDpi(back);
            var size = new Size(root.ActualWidth, root.ActualHeight);
            var origin = PresentationSource.FromVisual(root)?.CompositionTarget is { } target
                ? target.TransformFromDevice.Transform(root.PointToScreen(new Point(0, 0)))
                : new Point(back.Left, back.Top);

            BitmapSource Render(Visual visual, Size of)
            {
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(of.Width * dpi.DpiScaleX), (int)Math.Ceiling(of.Height * dpi.DpiScaleY),
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                return bitmap;
            }
            var behind = Render(back, size);
            var over = Render(front, new Size(front.ActualWidth, front.ActualHeight));

            var drawing = new DrawingVisual();
            using (var dc = drawing.RenderOpen())
            {
                dc.DrawImage(behind, new Rect(size));
                dc.DrawImage(over, new Rect(front.Left - origin.X, front.Top - origin.Y, front.ActualWidth, front.ActualHeight));
            }
            var picture = Render(drawing, size);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(picture));
            var path = Path.Combine(Output, $"{name}-{RunName}.png");
            using (var stream = File.Create(path)) encoder.Save(stream);
            Note($"captured {Path.GetFileName(path)} ({picture.PixelWidth}x{picture.PixelHeight})");
        }
        catch (Exception error)
        {
            Fail(name, error);
        }
    }
}
