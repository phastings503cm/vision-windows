using System.Windows;
using System.Windows.Controls;
using Vision.App.Views.Chat;

namespace Vision.App.Tests;

/// <summary>Vision for macOS 0.26 (NewChatTests.testClearingThePromptCanBeUndone): the eraser beside Send, and Session › Clear
/// Prompt, empty the prompt as an edit of it, so Ctrl+Z brings the text back; another chat's box coming up drops what could be
/// undone, so Ctrl+Z never brings the chat before's text into it. On a real WPF text box, shown off screen as the prompt is.</summary>
public sealed class ClearPromptTests
{
    /// <summary>The box on screen: WPF keeps a text box's undo history only once its template has given it a text view.</summary>
    private static (TextBox Box, Window Window) Shown()
    {
        var box = new TextBox { AcceptsReturn = true };
        var window = new Window { Content = box, Width = 400, Height = 200, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -10_000 };
        window.Show();
        window.UpdateLayout();
        return (box, window);
    }

    /// <summary>A chat's box coming up, as ChatView.OpenBox puts it in the field.</summary>
    private static void Open(TextBox box, string text)
    {
        box.Text = text;
        ChatView.ForgetUndo(box);
    }

    [Fact]
    public void ClearingThePromptCanBeUndone() => UiThread.Run(() =>
    {
        var (box, window) = Shown();
        try
        {
            Open(box, "half an idea");
            Assert.False(box.CanUndo); // nothing from before the box came up
            ChatView.ClearAsEdit(box);
            Assert.Equal("", box.Text);
            Assert.True(box.CanUndo);
            box.Undo();
            Assert.Equal("half an idea", box.Text);

            // An empty box: nothing to clear, and nothing to undo afterwards.
            Open(box, "");
            ChatView.ClearAsEdit(box);
            Assert.False(box.CanUndo);
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void AnotherChatsBoxCantBeUndoneIntoThisOne() => UiThread.Run(() =>
    {
        var (box, window) = Shown();
        try
        {
            Open(box, "half an idea");
            ChatView.ClearAsEdit(box);
            // Another chat comes up before Ctrl+Z: its box is what shows, and stays.
            Open(box, "the other chat's");
            Assert.False(box.CanUndo);
            box.Undo();
            Assert.Equal("the other chat's", box.Text);
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });
}
