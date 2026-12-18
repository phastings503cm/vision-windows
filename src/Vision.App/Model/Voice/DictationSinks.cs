using System.Windows.Controls;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using Vision.Core;

namespace Vision.App.Model.Voice;

// MARK: - Where dictated words land
//
// The prompt, any other text box that has the keyboard (Ctrl+Shift+Space types into whatever has the focus, as Vision for
// macOS's ⇧⌘S does), the code editor, or a closure (the launcher's microphone, later). A text box gets the words at its
// caret, replacing its own words as they're revised (DictationTyping works out each edit); when the person edits the box
// meanwhile, what was typed stays and the rest goes in at the new caret. Once listening ends the whole dictation is made one
// Ctrl+Z. Only the prompt can send. All on the UI thread.

/// <summary>A place for dictated words.</summary>
public interface IDictationSink
{
    /// <summary>Everything heard so far.</summary>
    void Show(string transcript);

    /// <summary>Listening stopped; <paramref name="transcript"/> is final.</summary>
    void Finish(string transcript);

    /// <summary>Whether this place can send what it holds (the prompt).</summary>
    bool CanSubmit { get; }

    /// <summary>Send it, as Enter would, once the final words are in.</summary>
    void Submit();

    /// <summary>Whether the words go into a Sensitive chat, which Microsoft's online dictation mustn't hear.</summary>
    bool IsSensitive => false;

    /// <summary>Whether this is <paramref name="element"/>'s text (the composer asks before auto-correcting under the words).</summary>
    bool Owns(object element) => false;
}

/// <summary>Types into a WPF text box at the caret.</summary>
public class TextBoxSink(TextBox box) : IDictationSink
{
    private readonly DictationTyping _typing = new(box.Text, box.SelectionStart, box.SelectionLength);
    /// <summary>Edits put into the box, for making them one undo step at the end.</summary>
    private int _applied;

    protected TextBox Box => box;

    public virtual bool CanSubmit => false;
    public virtual void Submit() { }
    public virtual bool IsSensitive => false;
    public bool Owns(object element) => ReferenceEquals(element, box);

    /// <summary>Whether the words still go in (the composer stops when its chat leaves the screen).</summary>
    protected virtual bool Accepts => true;

    public void Show(string transcript)
    {
        if (!Accepts) return;
        if (_typing.Show(box.Text, box.CaretIndex, transcript) is not { } edit) return;
        Apply(edit);
        _applied++;
    }

    public void Finish(string transcript)
    {
        if (!Accepts) return;
        if (transcript.Length > 0) Show(transcript);
        MergeUndo();
        // What's typed next is an undo step of its own, not part of the dictation.
        box.LockCurrentUndoUnit();
    }

    /// <summary>One edit, through the box's own change (so it can be undone, where setting Text would clear the history).</summary>
    private void Apply(DictationEdit edit)
    {
        if (edit.Start + edit.Length > box.Text.Length) return;
        box.BeginChange();
        try
        {
            box.Select(edit.Start, edit.Length);
            box.SelectedText = edit.Replacement;
        }
        finally
        {
            box.EndChange();
        }
        var caret = Math.Min(edit.Caret, box.Text.Length);
        box.Select(caret, 0);
        try
        {
            box.ScrollToLine(box.GetLineIndexFromCharacterIndex(caret));
        }
        catch (ArgumentOutOfRangeException)
        {
            // Not laid out yet: nothing to scroll.
        }
    }

    /// <summary>One dictation, one Ctrl+Z. Each guess went into the box as an edit of its own, so once the words are final the
    /// guesses are undone back to the text listening started on, and the final words go in as a single edit. Only when they
    /// went in at one place and nothing was typed since; if the undo history doesn't lead back to that text, what was undone
    /// is redone and the box is left as it was.</summary>
    private void MergeUndo()
    {
        if (_applied < 2 || _typing.Whole is not { } whole || !_typing.IsCurrent(box.Text)) return;
        var undone = 0;
        while (undone < _applied && box.Text != _typing.Original && box.CanUndo)
        {
            box.Undo();
            undone++;
        }
        if (box.Text == _typing.Original)
        {
            Apply(whole);
            return;
        }
        while (undone-- > 0 && box.CanRedo) box.Redo();
    }
}

/// <summary>Types into the code editor (AvalonEdit) at the caret. The editor's document can be large, so it isn't copied on
/// every guess: the words' own span is checked, and any other change to the document (its version) means it was edited
/// underneath, as in <see cref="DictationTyping"/>.</summary>
public sealed class EditorSink : IDictationSink
{
    private readonly TextArea _area;
    private TextDocument? _document;
    private int _anchor;
    private string _placed;
    private string _consumed = "";
    private string _lastTranscript = "";
    private ITextSourceVersion? _version;
    /// <summary>Whether the words already made an undo step that the next revision can join.</summary>
    private bool _grouped;

    public EditorSink(TextArea area)
    {
        _area = area;
        _document = area.Document;
        var selection = area.Selection;
        if (!selection.IsEmpty && selection.SurroundingSegment is { } segment && _document is not null)
        {
            _anchor = segment.Offset;
            _placed = _document.GetText(segment.Offset, segment.Length);
        }
        else
        {
            _anchor = area.Caret.Offset;
            _placed = "";
        }
        _version = _document?.Version;
    }

    public bool CanSubmit => false;
    public void Submit() { }
    public bool Owns(object element) => ReferenceEquals(element, _area);

    public void Show(string transcript)
    {
        if (_area.Document is not { } document || _area.ReadOnlySectionProvider is null) return;
        var length = document.TextLength;
        var edited = !ReferenceEquals(document, _document)
                     || _version is null || document.Version is not { } version || !version.BelongsToSameDocumentAs(_version)
                     || version.CompareAge(_version) != 0;
        if (edited || _anchor + _placed.Length > length || document.GetText(_anchor, _placed.Length) != _placed)
        {
            // Edited underneath (or another file came up): keep what's there, carry on at the caret.
            edited = true;
            _document = document;
            _consumed = _lastTranscript;
            _anchor = Math.Clamp(_area.Caret.Offset, 0, length);
            _placed = "";
        }
        _lastTranscript = transcript;
        var words = DictationInsertion.Remainder(transcript, _consumed);
        char? preceding = _anchor > 0 ? document.GetCharAt(_anchor - 1) : null;
        var text = DictationInsertion.Spaced(words, preceding);
        var wordsEnd = _anchor + text.Length;
        var after = _anchor + _placed.Length;
        if (DictationInsertion.NeedsSpaceAfter(text, after < length ? document.GetCharAt(after) : null)) text += " ";
        if (text == _placed)
        {
            _version = document.Version;
            return;
        }
        if (!_area.ReadOnlySectionProvider.CanInsert(_anchor)) return;
        // One dictation, one Ctrl+Z: each revision joins the undo step of the one before, while nothing came between.
        var undo = document.UndoStack;
        if (_grouped && !edited) undo.StartContinuedUndoGroup();
        else undo.StartUndoGroup();
        try
        {
            document.Replace(_anchor, _placed.Length, text);
        }
        finally
        {
            undo.EndUndoGroup();
        }
        _grouped = true;
        _placed = text;
        _version = document.Version;
        _area.Caret.Offset = Math.Min(wordsEnd, document.TextLength);
        _area.Caret.BringCaretToView();
    }

    public void Finish(string transcript)
    {
        if (transcript.Length > 0) Show(transcript);
    }
}

/// <summary>Hands the words to a closure: everything heard so far each time it changes, then once with <c>final</c> true.</summary>
public sealed class HandlerSink(Action<string, bool> handler) : IDictationSink
{
    public void Show(string transcript) => handler(transcript, false);
    public void Finish(string transcript) => handler(transcript, true);
    public bool CanSubmit => false;
    public void Submit() { }
}
