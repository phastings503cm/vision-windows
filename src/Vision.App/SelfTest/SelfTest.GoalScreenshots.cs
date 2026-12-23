using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.App.Views;
using Vision.App.Views.Settings;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App;

// MARK: - A picture of a finished goal: the offer, the card, the popup; and the turn cap

public sealed partial class SelfTest
{
    /// <summary>A goal that built a landing page: the bar above the prompt box reads "Want to see the result?" over "The agent changed
    /// index.html and site.css.", with Take Screenshot and Not Now; then the card with the picture the agent took, the picture enlarged
    /// in its popup, and Settings › General with the turn cap on. Reported under "goal-screenshot".</summary>
    private async Task CaptureGoalScreenshot(MainWindow window, AppModel model)
    {
        try
        {
            const string goal = "build the landing page for the bakery";
            var chat = model.NewChat();
            chat.Title = "Bakery site";
            model.Mode = WorkspaceMode.Chat;
            model.Select(chat.Id);
            var at = DateTimeOffset.Now.AddMinutes(-12);
            chat.AppendMessage(MessageRole.User, GoalRecall.KickoffPrefix + goal, at);
            chat.AddFinishedTool("selftest-shot-write", WriteFileTool.ToolName, Path.Combine(Project, "index.html"), "Wrote index.html",
                "Created index.html (42 lines)", true, at.AddMinutes(3));
            chat.AppendMessage(MessageRole.Assistant, "The page is built: a hero with the opening hours, the menu and a map.", at.AddMinutes(9));
            chat.Note("✅ Goal complete after 2 rounds.");
            chat.ScreenshotOffer = new ScreenshotOffer(goal, new VisualWork.Reason.Files(["index.html", "site.css"]));
            await Settle();

            var view = window.SelfTestChatView;
            if (view.ScreenshotOfferBanner.Visibility != Visibility.Visible) throw new InvalidOperationException("the offer is not showing");
            // (The line under it says why, the way Vision for macOS 0.26 says it: the offer comes after a plain message too.)
            if (view.ScreenshotOfferText.Text != "The agent changed index.html and site.css.")
                throw new InvalidOperationException($"the offer reads \"{view.ScreenshotOfferText.Text}\"");
            Note($"goal-screenshot: {view.ScreenshotOfferText.Text}");
            Capture(window, "goal-screenshot-offer");

            // Taken: the picture is a card in the chat, kept in the chat's folder.
            chat.ScreenshotOffer = null;
            chat.AppendMessage(MessageRole.User, GoalScreenshot.Prompt);
            chat.AppendMessage(MessageRole.Assistant, "The picture shows the finished landing page in the browser: the hero, the opening hours and the menu.");
            var store = model.Host.AttachmentStoreFor(chat.Id);
            var kept = store.SaveImage(new MessageAttachment(AttachmentKind.Image, "finished-work.png", PageShot(1280, 800)));
            chat.AppendShots(new WorkShots(goal, [new ShotPicture("finished-work.png", kept)]), model.Host.ShotResolver(chat.Id));
            await Settle(1200);
            if (view.ScreenshotOfferBanner.Visibility == Visibility.Visible) throw new InvalidOperationException("the offer stayed after it was taken");
            Capture(window, "goal-screenshot-card");

            // A click on the picture: as large as the picture and the screen allow.
            if (store.ImagePath(kept) is not { } path) throw new InvalidOperationException("the picture was not kept");
            if (ImageViewerWindow.For(path, "Finished work") is not { } popup) throw new InvalidOperationException("the picture can't be opened");
            popup.Owner = window;
            await ShowAndCapture(popup, "goal-screenshot-popup");

            // Settings › General with the turn cap on.
            model.Config.TurnStepCap = AppConfig.SuggestedTurnStepCap;
            await ShowAndCapture(new SettingsWindow(model, SettingsTab.General, null) { Owner = window, Width = 1000, Height = 720 }, "settings-turn-cap");
            model.Config.TurnStepCap = null;
        }
        catch (Exception error)
        {
            Fail("goal-screenshot", error);
        }
    }

    /// <summary>A stand-in for a web page's picture: a header band, a hero and three cards.</summary>
    private static byte[] PageShot(int width, int height)
    {
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xFA, 0xF6, 0xF0)), null, new Rect(0, 0, width, height));
            draw.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x7A, 0x4E, 0x2D)), null, new Rect(0, 0, width, 72));
            draw.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x9B)), null, new Rect(64, 120, width - 128, 300));
            for (var i = 0; i < 3; i++)
                draw.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(0xDD, 0xD2, 0xC4)), 1),
                    new Rect(64 + i * ((width - 128) / 3.0), 460, (width - 128) / 3.0 - 24, 260), 12, 12);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
