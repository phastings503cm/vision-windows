using System.Windows;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Unsent drafts, kept on disk (Vision for macOS: scheduleDraftSave, forDisk, keepTrayForDraft, restoredDraft)
//
// Each chat's unsent prompt is saved 700 ms after the last keystroke — and at once when another chat is opened, and when the
// app closes — to drafts\<chat id>.txt (AgentHost.ComposerDrafts, written off the UI thread). Without chips the draft is kept
// exactly as typed; with chips it spells them out as lines: linked files and folders, and every picture and file waiting in the
// box, kept with the chat (off the UI thread) and named by its kept path ("Attached image: C:\…"). Adding or taking off a chip
// saves it too, even with nothing typed. A chat opened after a relaunch with an empty box gets its draft back, lines and all
// (the tray shows them as cards; sending makes the pictures pictures again), with an eraser that clears it. Sending clears it.
// Switching chats inside one run keeps the chips themselves in memory, as before.

public partial class ChatView
{
    public const string ClearDraftTooltip =
        "Clear the draft brought back from last time (unsent prompts are saved automatically every few seconds)";

    /// <summary>How long after the last change a draft is saved.</summary>
    private static readonly TimeSpan DraftPause = TimeSpan.FromMilliseconds(700);

    private DispatcherTimer? _draftTimer;
    /// <summary>The chat the pending save is for.</summary>
    private string? _draftFor;
    /// <summary>The box holds a draft brought back from disk (the eraser shows) until it is edited.</summary>
    private bool _restoredDraft;
    /// <summary>Set while a saved draft is put in the box, so that change isn't an edit.</summary>
    private bool _restoringDraft;
    /// <summary>Where each picture and file waiting in the box is kept with its chat, for the lines the saved draft names them by.</summary>
    private readonly Dictionary<ComposerChip, string> _keptForDraft = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ComposerChip> _keepingForDraft = new(ReferenceEqualityComparer.Instance);

    private DraftStore Drafts => _model.Host.ComposerDrafts;

    /// <summary>Save the open chat's draft once typing (or the chips) settle.</summary>
    private void ScheduleDraftSave()
    {
        if (_session is not { } session) return;
        _draftTimer ??= new DispatcherTimer(DraftPause, DispatcherPriority.Background, (_, _) =>
        {
            _draftTimer!.Stop();
            if (_session is { } open && open.Id == _draftFor) SaveDraftNow(open);
        }, Dispatcher);
        _draftTimer.Stop();
        _draftFor = session.Id;
        _draftTimer.Start();
    }

    /// <summary>Save what the box holds as <paramref name="session"/>'s draft now (the box shows that chat).</summary>
    private void SaveDraftNow(SessionVM session)
    {
        _draftTimer?.Stop();
        // A chat just deleted (the box leaves it afterwards): its draft went with it and stays gone.
        if (!_model.Host.KeepsDraftFor(session.Id)) return;
        var text = ForDisk(Composer.Text);
        if (Drafts.Load(session.Id) != text) Drafts.Save(session.Id, text);
    }

    /// <summary>The draft as it is kept on disk: as typed with no chips; with chips, their lines written out.</summary>
    private string ForDisk(string text)
    {
        var links = new List<LinkedPath>(_links);
        foreach (var chip in _attachments)
        {
            if (_keptForDraft.TryGetValue(chip, out var path)) links.Add(chip.IsImage ? LinkedPath.Image(path) : new LinkedPath(path));
        }
        return PromptPaths.DraftForDisk(text, links);
    }

    /// <summary>The box's text changed: an edit hides the eraser and saves the draft a moment later.</summary>
    private void OnDraftTextChanged()
    {
        if (_restoringDraft) return;
        if (_restoredDraft)
        {
            _restoredDraft = false;
            UpdateClearDraftButton();
        }
        ScheduleDraftSave();
    }

    /// <summary>Another chat is about to show (Detach): this one's draft is saved now, not after the pause.</summary>
    private void DetachComposer(SessionVM old)
    {
        old.Entries.CollectionChanged -= OnEntriesChangedForRetry;
        old.PropertyChanged -= OnSessionChangedForRetry;
        old.PromptsChanged -= UpdateRetry;
        SaveDraftNow(old);
        _restoredDraft = false;
        UpdateClearDraftButton();
    }

    /// <summary>The chat just shown (Attach), its box filled: Try Again follows its runs.</summary>
    private void AttachComposer(SessionVM session)
    {
        session.Entries.CollectionChanged += OnEntriesChangedForRetry;
        session.PropertyChanged += OnSessionChangedForRetry;
        // (A failed prompt's record says so only after the run has ended.)
        session.PromptsChanged += UpdateRetry;
        UpdateRetry();
    }

    /// <summary>A chat opened with nothing kept in memory for its box: its draft from disk (empty when it has none), the lines of
    /// any chips still in the box taken off. One brought back shows the eraser.</summary>
    private void RestoreDraft(SessionVM session)
    {
        var saved = PromptPaths.Restore(Drafts.Load(session.Id), _links.ToList());
        _restoringDraft = true;
        try
        {
            Composer.Text = saved;
        }
        finally
        {
            _restoringDraft = false;
        }
        _restoredDraft = saved.Length > 0;
        UpdateClearDraftButton();
    }

    /// <summary>The app is closing: the open chat's draft goes to the writer before it is drained.</summary>
    private void SaveDraftOnQuit()
    {
        if (_session is { } session) SaveDraftNow(session);
    }

    /// <summary>The prompt went: its draft is forgotten.</summary>
    private void ClearDraftAfterSend(SessionVM session)
    {
        _draftTimer?.Stop();
        Drafts.Clear(session.Id);
        _restoredDraft = false;
        UpdateClearDraftButton();
    }

    /// <summary>The eraser: the draft brought back goes, from the box and from the disk (chips added since stay, as on the Mac).</summary>
    private void ClearDraft_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        _restoredDraft = false;
        Composer.Clear();
        _draftTimer?.Stop();
        Drafts.Clear(session.Id);
        UpdateClearDraftButton();
        FocusComposer();
    }

    private void UpdateClearDraftButton() =>
        ClearDraftButton.Visibility = _restoredDraft ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Keep each picture and file waiting in the box with its chat (off the UI thread), so the saved draft can name it by
    /// its kept path; the draft is saved again once they are kept. A paste is its text, already in the draft's chip.</summary>
    private void KeepTrayForDraft()
    {
        foreach (var gone in _keptForDraft.Keys.Where(c => !_attachments.Contains(c)).ToList()) _keptForDraft.Remove(gone);
        if (_session is not { } session) return;
        var waiting = _attachments.Where(c => !c.IsPasted && !_keptForDraft.ContainsKey(c) && _keepingForDraft.Add(c)).ToList();
        if (waiting.Count == 0) return;
        var store = _model.Host.AttachmentStoreFor(session.Id);
        var chat = session.Id;
        _ = KeepAsync();

        async Task KeepAsync()
        {
            var kept = await Task.Run(() => waiting
                .Select(chip => (Chip: chip, Path: AgentHost.KeptPathOf(store, AgentHost.KeepForBubble(store, chip.Attachment))))
                .ToList());
            foreach (var (chip, path) in kept)
            {
                _keepingForDraft.Remove(chip);
                if (path is not null) _keptForDraft[chip] = path;
            }
            if (_session?.Id == chat && kept.Any(k => k.Path is not null && _attachments.Contains(k.Chip))) ScheduleDraftSave();
        }
    }
}
