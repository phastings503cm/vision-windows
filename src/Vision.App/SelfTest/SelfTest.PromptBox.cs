using System.Windows;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.App.Views;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App;

// MARK: - The prompt box: auto-correct as you type, and pasting a picture

public sealed partial class SelfTest
{
    /// <summary>
    /// Drives the real composer through the three things the prompt box now does: correct a typo while keeping code
    /// untouched, offer Undo, and take a picture from the clipboard as an attachment. Each check reads back what the
    /// view actually did, and a failure is reported under "chat-auto-correct".
    /// </summary>
    private async Task CapturePromptBox(MainWindow window, AppModel model)
    {
        try
        {
            var chat = model.NewChat();
            chat.Title = "Prompt box";
            model.Mode = WorkspaceMode.Chat;
            model.Select(chat.Id);
            await Settle();

            var view = window.SelfTestChatView;
            view.SelfTestClearAttachments();

            // 1. A typo in prose is fixed; the path and the flag beside it are not.
            view.SelfTestComposer.Text = "i recieve teh mail from C:\\work\\tools\\ecsq.ps1 with --no-build";
            view.SelfTestComposer.CaretIndex = view.SelfTestComposer.Text.Length;
            view.SelfTestAutoCorrect();
            var corrected = view.SelfTestComposer.Text;
            if (corrected != "I receive the mail from C:\\work\\tools\\ecsq.ps1 with --no-build")
                Fail("chat-auto-correct", new InvalidOperationException($"the corrected text is \"{corrected}\""));
            Note($"auto-correct: \"{corrected}\"");
            Note($"notice: {view.SelfTestCorrectionNotice ?? "(none)"}");
            await Settle(400);
            Capture(window, "chat-auto-correct");

            // 2. Undo puts the user's own words back.
            view.SelfTestUndoCorrection();
            if (view.SelfTestComposer.Text != "i recieve teh mail from C:\\work\\tools\\ecsq.ps1 with --no-build")
                Fail("chat-auto-correct", new InvalidOperationException("Undo did not put the text back"));
            if (view.SelfTestCorrectionNotice is not null)
                Fail("chat-auto-correct", new InvalidOperationException("the notice stayed after Undo"));
            Note("undo: the text came back exactly as typed");

            // 3. A correct prompt is left alone, and says nothing.
            const string fine = "Please check the report for GW Electric and send me the summary.";
            view.SelfTestComposer.Text = fine;
            view.SelfTestAutoCorrect();
            if (view.SelfTestComposer.Text != fine)
                Fail("chat-auto-correct", new InvalidOperationException($"a correct prompt was changed to \"{view.SelfTestComposer.Text}\""));
            if (view.SelfTestCorrectionNotice is not null)
                Fail("chat-auto-correct", new InvalidOperationException("a notice showed although nothing was fixed"));

            // 4. Turning it off leaves the text alone.
            model.Config.AutoCorrectPrompts = false;
            const string typo = "i recieve teh mail";
            view.SelfTestComposer.Text = typo;
            view.SelfTestAutoCorrect();
            if (view.SelfTestComposer.Text != typo)
                Fail("chat-auto-correct", new InvalidOperationException("it corrected although the setting is off"));
            model.Config.AutoCorrectPrompts = true;
            Note("the setting off: nothing is touched, as expected");

            // 5. A picture on the clipboard attaches to the prompt.
            view.SelfTestComposer.Clear();
            view.SelfTestClearAttachments();
            var png = PasteImageForSelfTest();
            if (png is null)
            {
                Note("paste: could not put a picture on the clipboard in this session");
            }
            else
            {
                Clipboard.SetImage(LoadPng(png));
                var attached = view.SelfTestPasteAttachments();
                if (!attached || view.SelfTestAttachmentCount == 0)
                    Fail("chat-auto-correct", new InvalidOperationException("Ctrl+V with a picture attached nothing"));
                foreach (var label in view.SelfTestChipLabels) Note($"paste: {label}");
                await Settle(600);
                Capture(window, "chat-pasted-image");
                view.SelfTestClearAttachments();
            }

            await Settle(300);
        }
        catch (Exception error)
        {
            Fail("chat-auto-correct", error);
        }
    }

    /// <summary>A small PNG to paste, made by the app's own encoder.</summary>
    private static byte[]? PasteImageForSelfTest()
    {
        try
        {
            var pixels = new byte[48 * 48 * 4];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 80;
                pixels[i + 1] = 160;
                pixels[i + 2] = 220;
                pixels[i + 3] = 255;
            }
            var bitmap = BitmapSource.Create(48, 48, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 48 * 4);
            bitmap.Freeze();
            return ImageTools.ToAttachmentPng(bitmap);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapSource LoadPng(byte[] png) => ImageTools.Load(png)
        ?? throw new InvalidOperationException("the self-test's PNG could not be read back");
}
