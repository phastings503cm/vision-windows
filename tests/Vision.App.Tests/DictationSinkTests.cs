using System.Windows;
using System.Windows.Controls;
using Vision.App.Model.Voice;

namespace Vision.App.Tests;

/// <summary>Dictated words typed into a real WPF text box: at the caret with a space, revised in place, carried on at the caret
/// after an edit underneath, replacing a selection, and gone in one Ctrl+Z. Vision for macOS's TextViewSink behaviour.</summary>
public sealed class DictationSinkTests
{
    private static TextBox Box(string text, int caret)
    {
        var box = new TextBox { Text = text, AcceptsReturn = true };
        box.Select(caret, 0);
        return box;
    }

    /// <summary>The box on screen, as the prompt is: WPF keeps a text box's undo history only once its template has given it a
    /// text view, and a box never shown clears the history at every change.</summary>
    private static TextBox Shown(TextBox box)
    {
        var window = new Window { Content = box, Width = 400, Height = 200, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -10_000 };
        window.Show();
        window.UpdateLayout();
        return box;
    }

    [Fact]
    public void TypesAtTheCaretWithASpace() => UiThread.Run(() =>
    {
        var box = Box("Fix the", 7);
        var sink = new TextBoxSink(box);
        sink.Show("bug");
        Assert.Equal("Fix the bug", box.Text);
        Assert.Equal(11, box.CaretIndex);
        return Task.CompletedTask;
    });

    [Fact]
    public void RevisionsReplaceTheirOwnWords() => UiThread.Run(() =>
    {
        var box = Box("Fix the", 7);
        var sink = new TextBoxSink(box);
        sink.Show("bug");
        sink.Show("bug in the parser");
        Assert.Equal("Fix the bug in the parser", box.Text);
        sink.Show("bug in the parser");
        Assert.Equal("Fix the bug in the parser", box.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void AnEditUnderneathCarriesOnAtTheCaret() => UiThread.Run(() =>
    {
        var box = Box("", 0);
        var sink = new TextBoxSink(box);
        sink.Show("one two");
        Assert.Equal("one two", box.Text);
        // The person types at the end while the recognizer is still going.
        box.Select(box.Text.Length, 0);
        box.SelectedText = " and";
        box.Select(box.Text.Length, 0);
        sink.Show("one two three");
        Assert.Equal("one two and three", box.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void ASelectionIsReplaced() => UiThread.Run(() =>
    {
        var box = Box("Fix the bug now", 0);
        box.Select(8, 3);
        var sink = new TextBoxSink(box);
        sink.Show("parser");
        Assert.Equal("Fix the parser now", box.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void UndoAfterFinishRemovesTheDictation() => UiThread.Run(() =>
    {
        var box = Shown(Box("Fix the", 7));
        var sink = new TextBoxSink(box);
        sink.Show("bug");
        sink.Show("bug in the");
        sink.Show("bug in the parser");
        sink.Finish("bug in the parser.");
        Assert.Equal("Fix the bug in the parser.", box.Text);
        Assert.True(box.CanUndo);
        box.Undo();
        Assert.Equal("Fix the", box.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void NoSpaceAfterAnOpeningBracket() => UiThread.Run(() =>
    {
        var box = Box("Call (", 6);
        new TextBoxSink(box).Show("this");
        Assert.Equal("Call (this", box.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void WordsInFrontOfAWordKeepASpaceBetween() => UiThread.Run(() =>
    {
        var box = Box("and report", 0);
        var sink = new TextBoxSink(box);
        sink.Show("quickly");
        Assert.Equal("quickly and report", box.Text);
        Assert.Equal(7, box.CaretIndex);
        return Task.CompletedTask;
    });

    [Fact]
    public void AHandlerGetsEveryChangeThenTheFinalWords()
    {
        var heard = new List<(string, bool)>();
        var sink = new HandlerSink((text, final) => heard.Add((text, final)));
        sink.Show("one");
        sink.Finish("one two");
        Assert.Equal([("one", false), ("one two", true)], heard);
        Assert.False(sink.CanSubmit);
    }
}
