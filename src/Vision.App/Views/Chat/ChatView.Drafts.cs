using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - What waits unsent in the prompt box (Vision for macOS 0.26: ChatComposer openBox / keepBox / closeBox / clearPrompt)
//
// The box goes through the host's prompt boxes (AgentHost.PromptBoxes, PromptBoxStore): each chat keeps its own, and a new chat
// nobody has used keeps it for its mode and project, so it waits in the next new chat there (after a relaunch too). A change is
// kept in memory at once and saved 700 ms after the last one — and at once when another chat comes up, and when the app closes —
// to the drafts folder, written off the UI thread. The cards themselves stay in memory while the app runs (switching chats keeps
// them); on disk they are lines naming them by path, kept with the box (off the UI thread), so a relaunch brings them back as
// lines the tray shows as cards. While an earlier prompt is only being looked at (Ctrl+Up), what was typed before it is what is
// kept; sent again, and waiting for the pictures and files it names to be read, the earlier prompt itself is. Sending empties the
// box. The eraser beside Send — whenever something is in the box — and Session › Clear Prompt (Ctrl+Alt+Backspace) wipe the text,
// pictures, files and folders in one go; Ctrl+Z brings the text back.

public partial class ChatView
{
    public const string ClearPromptTooltip =
        "Clear the prompt: the text, pictures, files and folders in the box (Ctrl+Alt+Backspace). Ctrl+Z brings the text back.";

    /// <summary>How long after the last change the box is saved.</summary>
    private static readonly TimeSpan DraftPause = TimeSpan.FromMilliseconds(700);

    private DispatcherTimer? _draftTimer;
    /// <summary>The chat whose box this is showing: the chat on screen, except between another chat coming up and its box being
    /// opened here (what changes then is still the chat's before).</summary>
    private string? _boxOwner;
    /// <summary>Set while a box is put in the composer, so that change isn't kept as an edit.</summary>
    private bool _openingBox;
    /// <summary>The chip each attachment was last shown with, so a box shown again has its chips back as they were (thumbnail and
    /// all) rather than read again.</summary>
    private readonly ConditionalWeakTable<MessageAttachment, ComposerChip> _chipsShown = new();

    private PromptBoxStore Boxes => _model.Host.PromptBoxes;

    /// <summary>What is kept of the box: its cards, and its words — while an earlier prompt is only being looked at (not on its way
    /// again, waiting for what it names to be read), the words typed before that, not a prompt that was sent already.</summary>
    private PromptBox Unsent => new()
    {
        Text = _boxOwner is { } owner && _named.Reading && _named.ReadsFor(owner, ComposedText())
            ? Composer.Text
            : _recall?.Typed(Composer.Text) ?? Composer.Text,
        Attachments = _attachments.Select(c => c.Attachment).ToList(),
        Links = _links.ToList(),
    };

    private bool BoxIsEmpty => Composer.Text.Length == 0 && _attachments.Count == 0 && _links.Count == 0;

    /// <summary>Show what waits unsent in the chat on screen (a new chat nobody has used: what was last typed in a new chat of this
    /// mode and project). Ctrl+Z can't bring the box before it back into this one.</summary>
    private void OpenBox(SessionVM session)
    {
        var box = Boxes.Open(session.Id);
        _openingBox = true;
        try
        {
            _attachments.Clear();
            _links.Clear();
            Composer.Text = box.Text;
            foreach (var link in box.Links) _links.Add(link);
            foreach (var attachment in box.Attachments) ShowChip(attachment);
            ForgetUndo();
        }
        finally
        {
            _openingBox = false;
        }
        _boxOwner = session.Id;
        UpdateClearPromptButton();
    }

    /// <summary>A card of the box being shown: the chip it had, or a new one read again.</summary>
    private void ShowChip(MessageAttachment attachment)
    {
        if (_chipsShown.TryGetValue(attachment, out var chip))
        {
            if (!_attachments.Contains(chip)) _attachments.Add(chip);
            return;
        }
        Add(attachment);
    }

    /// <summary>The box changed: remember it now (what is on screen, for the chat it belongs to), and have it on disk a moment after
    /// typing stops.</summary>
    private void KeepBox()
    {
        UpdateClearPromptButton();
        if (_openingBox || _boxOwner is not { } owner) return;
        RememberChips();
        Boxes.Keep(Unsent, owner);
        _draftTimer ??= new DispatcherTimer(DraftPause, DispatcherPriority.Background, (_, _) =>
        {
            _draftTimer!.Stop();
            if (_boxOwner is { } current) Boxes.Save(current);
        }, Dispatcher);
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void RememberChips()
    {
        foreach (var chip in _attachments) _chipsShown.AddOrUpdate(chip.Attachment, chip);
    }

    /// <summary>This view is done with the box it shows (another chat is coming up): everything in it is saved now.</summary>
    private void CloseBox()
    {
        _draftTimer?.Stop();
        if (_boxOwner is not { } owner) return;
        RememberChips();
        Boxes.Keep(Unsent, owner);
        Boxes.Close(owner);
        _boxOwner = null;
    }

    /// <summary>Empty the box, and forget what was saved of it: the words, pictures, files and folders, in one go (the eraser beside
    /// Send, Session › Clear Prompt). The words go as an edit of the field, so Ctrl+Z brings them back.</summary>
    public void ClearPrompt()
    {
        if (_session is not { } session || BoxIsEmpty) return;
        EndRecall();
        ClearAsEdit(Composer);
        _attachments.Clear();
        _links.Clear();
        _draftTimer?.Stop();
        Boxes.Clear(_boxOwner ?? session.Id);
        UpdateClearPromptButton();
        FocusComposer();
    }

    private void ClearPrompt_Click(object sender, RoutedEventArgs e) => ClearPrompt();

    private void UpdateClearPromptButton() =>
        ClearPromptButton.Visibility = _session is null || BoxIsEmpty ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Nothing done in the box before can be undone in the one now showing.</summary>
    private void ForgetUndo() => ForgetUndo(Composer);

    /// <summary>Empty the field as an edit of it, so Ctrl+Z brings the text back.</summary>
    internal static void ClearAsEdit(TextBox field)
    {
        if (field.Text.Length == 0) return;
        field.SelectAll();
        field.SelectedText = "";
    }

    /// <summary>Drop the field's undo history: another chat's box is showing, and Ctrl+Z must not bring the one before into it.</summary>
    internal static void ForgetUndo(TextBox field)
    {
        field.IsUndoEnabled = false;
        field.IsUndoEnabled = true;
    }

    // MARK: Called from the composer

    /// <summary>The box's text changed (Composer_TextChanged).</summary>
    private void OnDraftTextChanged() => KeepBox();

    /// <summary>A chip or a link was added or taken off (OnTrayChanged): what the saved box spells out changed, even with nothing typed.</summary>
    private void KeepTrayForDraft() => KeepBox();

    /// <summary>Another chat is about to show (Detach): this one's box is saved now, not after the pause.</summary>
    private void DetachComposer(SessionVM old)
    {
        old.Entries.CollectionChanged -= OnEntriesChangedForRetry;
        old.PropertyChanged -= OnSessionChangedForRetry;
        old.PropertyChanged -= OnSessionRunningForBox;
        old.PromptsChanged -= UpdateRetry;
        CloseBox();
    }

    /// <summary>The chat just shown (Attach), its box open: Try Again follows its runs.</summary>
    private void AttachComposer(SessionVM session)
    {
        session.Entries.CollectionChanged += OnEntriesChangedForRetry;
        session.PropertyChanged += OnSessionChangedForRetry;
        session.PropertyChanged += OnSessionRunningForBox;
        // (A failed prompt's record says so only after the run has ended.)
        session.PromptsChanged += UpdateRetry;
        UpdateRetry();
    }

    /// <summary>A new chat's first turn began (from the box or not): what is still in the box is this chat's now. (Once the send
    /// that started it is through: it empties the box the chat shared first.)</summary>
    private void OnSessionRunningForBox(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionVM.Running) || sender is not SessionVM { Running: true } vm || _boxOwner != vm.Id) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_boxOwner == vm.Id) Boxes.Save(vm.Id);
        });
    }

    /// <summary>The app is closing: the open chat's box goes to the writer before it is drained.</summary>
    private void SaveDraftOnQuit()
    {
        if (_boxOwner is not { } owner) return;
        _draftTimer?.Stop();
        RememberChips();
        Boxes.Keep(Unsent, owner);
        Boxes.Save(owner);
    }

    /// <summary>The prompt went (sent, into the running turn, or onto the chat's tasks): nothing waits in the box any more.</summary>
    private void ClearDraftAfterSend(SessionVM session)
    {
        _draftTimer?.Stop();
        Boxes.Clear(_boxOwner ?? session.Id);
        UpdateClearPromptButton();
    }
}
