using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The composer's cards, the pictures its lines name, and what a sent message carried (Vision for macOS 0.22/0.23)
//
// Everything waiting to go out sits above the prompt as cards in one sideways-scrolling row (ComposerTray): attached pictures,
// the pictures the prompt's text names by "Attached image:" lines (dashed), folders, linked files, attached files, then the
// files the text names by "@path" lines (dashed). × on a dashed card takes its line out of the text. Sending a prompt whose
// lines name pictures, or kept documents only Vision can read, reads them off the UI thread first and attaches each one again —
// on the way to the task list too; one that can't go goes as its line, and the chat says why. A prompt recalled with Up in an
// empty box writes the pictures and files it carried back as lines. Under a sent message, the same cards, compact
// (SentCardsView). A paste is a picture only when the clipboard's text is empty or one address (ComposerPaste).

public partial class ChatView
{
    /// <summary>Waits after typing stops before the prompt's lines are read for cards.</summary>
    private static readonly TimeSpan ReferencePause = TimeSpan.FromMilliseconds(120);

    private DispatcherTimer? _referenceTimer;
    /// <summary>Bumped by each change of the text, so a slow read of an older text is dropped.</summary>
    private int _referenceRead;
    /// <summary>The pictures and files the prompt's text names by lines (PromptPaths.Referenced), as last read.</summary>
    private IReadOnlyList<LinkedPath> _referencedLinks = [];
    /// <summary>Cards for linked paths, kept while their link is in the box (so a size or a thumbnail isn't read again).</summary>
    private readonly Dictionary<string, LinkCard> _linkCards = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Holds a prompt back while what its lines name is read (Send and "Add to tasks" are off meanwhile).</summary>
    private readonly NamedAttachmentHold<ReferencedPictures.Loaded> _named;
    /// <summary>What the composer last sent in each chat, for Try Again when the failed turn kept no copy of its pictures.</summary>
    private readonly Dictionary<string, (string Text, IReadOnlyList<MessageAttachment> Attachments)> _lastSent = new(StringComparer.Ordinal);

    private void InitComposer()
    {
        _referenceTimer = new DispatcherTimer(ReferencePause, DispatcherPriority.Background, (_, _) => ReadReferences(), Dispatcher);
        _referenceTimer.Stop();
        // The drafts on disk are read into memory now, off the UI thread, so opening a chat never waits on the disk.
        _ = _model.Host.ComposerDrafts;
        _model.Host.ShuttingDown += SaveDraftOnQuit;
        // A picture dragged onto the prompt (a browser's picture with its address beside it) attaches, by the paste rule.
        Composer.PreviewDragOver += OnComposerPictureDragOver;
        Composer.PreviewDrop += OnComposerPictureDrop;
        RebuildTray();
    }

    /// <summary>A chip or a link was added or taken off: the tray, and the draft that spells them out.</summary>
    private void OnTrayChanged()
    {
        RebuildTray();
        KeepTrayForDraft();
    }

    /// <summary>The prompt's text changed (Composer_TextChanged): the draft, the eraser, and — a moment later, off the UI thread —
    /// the cards for the lines it names.</summary>
    private void OnComposerTextChangedForComposer()
    {
        OnDraftTextChanged();
        _referenceRead++;
        _referenceTimer?.Stop();
        if (!PromptPaths.MayName(Composer.Text))
        {
            SetReferenced([]);
            return;
        }
        _referenceTimer?.Start();
    }

    private async void ReadReferences()
    {
        _referenceTimer?.Stop();
        var text = Composer.Text;
        var read = _referenceRead;
        var links = await Task.Run(() => PromptPaths.Referenced(text));
        if (read != _referenceRead || Composer.Text != text) return;
        SetReferenced(links);
    }

    private void SetReferenced(IReadOnlyList<LinkedPath> links)
    {
        if (links.SequenceEqual(_referencedLinks)) return;
        _referencedLinks = links;
        RebuildTray();
    }

    /// <summary>The tray in the Mac's order: attached pictures, pictures the text names, folders, linked files, attached files,
    /// files the text names (less those a chip already shows).</summary>
    private void RebuildTray()
    {
        var chips = _links.Select(l => CardFor(l, referenced: false)).ToList();
        var referenced = _referencedLinks
            .Where(l => l.IsImage || !_links.Any(c => string.Equals(c.Bare, l.Bare, StringComparison.OrdinalIgnoreCase)))
            .Select(l => CardFor(l, referenced: true)).ToList();
        var items = new List<object>();
        items.AddRange(_attachments.Where(c => c.IsImage));
        items.AddRange(referenced.Where(c => c.IsImage));
        items.AddRange(chips.Where(c => c.Link.IsFolder));
        items.AddRange(chips.Where(c => !c.Link.IsFolder));
        items.AddRange(_attachments.Where(c => !c.IsImage));
        items.AddRange(referenced.Where(c => !c.IsImage));
        var used = new HashSet<LinkCard>(chips.Concat(referenced));
        foreach (var key in _linkCards.Where(p => !used.Contains(p.Value)).Select(p => p.Key).ToList()) _linkCards.Remove(key);
        Tray.Show(items, BuildTrayCard);
    }

    private LinkCard CardFor(LinkedPath link, bool referenced)
    {
        var key = (referenced ? "line|" : "chip|") + (link.IsImage ? "image|" : "path|") + link.Path;
        if (_linkCards.TryGetValue(key, out var card)) return card;
        _linkCards[key] = card = new LinkCard(link, referenced);
        _ = card.LoadAsync();
        return card;
    }

    private FrameworkElement BuildTrayCard(object item) => item switch
    {
        ComposerChip { IsImage: true } chip => ChipPictureCard(chip),
        ComposerChip chip => ChipFileCard(chip),
        LinkCard { IsImage: true } link => LinkPictureCard(link),
        LinkCard link => LinkFileCard(link),
        _ => new FrameworkElement(),
    };

    // MARK: Cards in the tray

    private PictureCard ChipPictureCard(ComposerChip chip)
    {
        void Remove() => _attachments.Remove(chip);
        var card = new PictureCard(chip.Name, AttachmentCard.CardHeight, new CardActions
        {
            Open = () => EnlargeChip(chip),
            Remove = Remove,
            Menu =
            [
                ("Enlarge", () => EnlargeChip(chip)),
                ("Copy Image", () => CopyChip(chip)),
                ("Save Image…", () => _ = ImageClipboard.SaveAsync(Window.GetWindow(this), chip.Name, data: chip.Attachment.Data)),
                ("-", null),
                ("Remove", Remove),
            ],
        }, namedByLine: false);
        void Refresh()
        {
            card.Update(chip.Thumbnail, null);
            card.SetReading(chip.IsReading);
        }
        Follow(card, chip, Refresh);
        return card;
    }

    private FileCard ChipFileCard(ComposerChip chip)
    {
        void Remove() => _attachments.Remove(chip);
        var card = new FileCard(chip.Name, compact: false, new CardActions
        {
            Open = () => OpenChip(chip),
            Remove = Remove,
            Edit = chip.IsPasted ? () => EditPasted(chip) : null,
            Menu = chip.IsPasted
                ? [("View or Edit…", () => EditPasted(chip)), ("-", null), ("Remove", Remove)]
                : [("Open", () => OpenChip(chip)), ("-", null), ("Remove", Remove)],
        }, namedByLine: false);
        void Refresh()
        {
            var name = chip.IsPasted ? "Pasted text" : chip.Name;
            var secondary = chip.IsReading ? "Reading…" : WithoutPastedPrefix(chip.Label);
            card.SetName(name, chip.IsPasted ? "TXT" : null);
            card.SetSecondary(secondary, reading: chip.IsReading);
            var tip = chip.IsPasted
                ? chip.Tooltip
                : $"{chip.Name} — sent with your message\n{chip.Label}" + (chip.Attachment.Digest?.Problem is { } problem ? "\n" + problem : "") + "\nClick to open";
            card.Describe(tip, $"File {name}, {secondary}");
        }
        Follow(card, chip, Refresh);
        return card;
    }

    private PictureCard LinkPictureCard(LinkCard link)
    {
        var path = link.Link.Path;
        void Remove() => RemoveLink(link);
        var card = new PictureCard(link.Name, AttachmentCard.CardHeight, new CardActions
        {
            Open = () => EnlargeFile(path),
            Remove = Remove,
            Menu = PictureFileMenu(path, link.Name, Remove),
        }, namedByLine: link.IsReferenced, path: path);
        void Refresh()
        {
            card.Update(link.Thumbnail, link.Problem);
            card.SetReading(link.IsReading);
            card.ContextMenu = AttachmentCard.Menu(link.Problem is not null ? [("Copy Path", () => Copy(path)), ("-", null), ("Remove", Remove)] : PictureFileMenu(path, link.Name, Remove));
        }
        Follow(card, link, Refresh);
        return card;
    }

    private FileCard LinkFileCard(LinkCard link)
    {
        var path = link.Link.IsFolder ? link.Link.Bare : link.Link.Path;
        void Remove() => RemoveLink(link);
        var card = new FileCard(link.Name, compact: false, new CardActions
        {
            Open = () => OpenPath(path, link.IsFolder),
            Remove = Remove,
            Menu = [("Open", () => OpenPath(path, link.IsFolder)), ("Reveal in Explorer", () => ShellIntegration.RevealInExplorer(path)), ("Copy Path", () => Copy(link.Link.Path)), ("-", null), ("Remove", Remove)],
        }, namedByLine: link.IsReferenced);
        void Refresh()
        {
            var missing = link.Exists == false;
            card.SetFolder(link.IsFolder);
            card.SetSecondary(link.IsReading ? "Reading…" : link.Secondary, missing, reading: link.IsReading);
            var note = NamedAttachments.GoesAlong(link.Link) ? "named in the prompt: attached again when it is sent"
                : link.IsReferenced ? "named in the prompt by its full path" : "linked by its path: the agent reads it from there";
            card.Describe(missing ? $"Not found: {link.Link.Path}" : $"{link.Link.Path} — {note}\nClick to open",
                $"{(link.IsFolder ? "Folder" : "File")} {link.Name}, {link.Secondary}");
        }
        Follow(card, link, Refresh);
        return card;
    }

    /// <summary>A tray card shows what its item says now, and stops listening once it leaves the tray (a chip stashed with its
    /// chat while another is open outlives its card).</summary>
    private static void Follow(AttachmentCard card, System.ComponentModel.INotifyPropertyChanged item, Action refresh)
    {
        System.ComponentModel.PropertyChangedEventHandler changed = (_, _) => refresh();
        item.PropertyChanged += changed;
        card.Released = () => item.PropertyChanged -= changed;
        refresh();
    }

    /// <summary>A picture on disk's right-click menu (Remove only on a card that can be taken off).</summary>
    private IReadOnlyList<(string, Action?)> PictureFileMenu(string path, string name, Action? remove)
    {
        List<(string, Action?)> menu =
        [
            ("Enlarge", () => EnlargeFile(path)),
            ("Copy Image", () => ImageClipboard.CopyFile(path)),
            ("Save Image…", () => _ = ImageClipboard.SaveAsync(Window.GetWindow(this), name, path)),
            ("-", null),
            ("Open", () => OpenFile(path)),
            ("Reveal in Explorer", () => ShellIntegration.RevealInExplorer(path)),
            ("Copy Path", () => Copy(path)),
        ];
        if (remove is not null) menu.AddRange([("-", null), ("Remove", remove)]);
        return menu;
    }

    /// <summary>A card's ×: a chip goes, or — on a line the prompt's text names — the line comes out of the text.</summary>
    private void RemoveLink(LinkCard card)
    {
        if (!card.IsReferenced)
        {
            _links.Remove(card.Link);
            return;
        }
        Composer.Text = PromptPaths.Removing(card.Link, Composer.Text);
        Composer.CaretIndex = Composer.Text.Length;
    }

    private static string WithoutPastedPrefix(string label)
    {
        var prefix = DigestFormat.Pasted.Label() + " · ";
        return label.StartsWith(prefix, StringComparison.Ordinal) ? label[prefix.Length..] : label;
    }

    private void EnlargeChip(ComposerChip chip)
    {
        if (ImageTools.Load(chip.Attachment.Data) is { } image) ImageViewerWindow.Show(Window.GetWindow(this), image, chip.Name);
    }

    private static void CopyChip(ComposerChip chip)
    {
        if (ImageTools.Load(chip.Attachment.Data) is { } image) ImageClipboard.Copy(image);
    }

    private void EnlargeFile(string path) => ImageViewerWindow.Show(Window.GetWindow(this), path);

    /// <summary>A file or folder opened the way Explorer would (stands in for the Mac's Quick Look). A folder that isn't there
    /// opens nothing (it is never made by looking at it).</summary>
    private static void OpenPath(string path, bool folder)
    {
        if (!folder) OpenFile(path);
        else if (PromptPaths.IsNetwork(path) || Directory.Exists(path)) ShellIntegration.Open(path);
    }

    /// <summary>A file opened in its app — or, when opening it would run something (a program, a script, a shortcut), shown in
    /// Explorer instead: a card's click stands in for Quick Look, which only looks (AttachmentOpening).</summary>
    private static void OpenFile(string path)
    {
        if (AttachmentOpening.RunsWhenOpened(path)) ShellIntegration.RevealInExplorer(path);
        else ShellIntegration.Open(path);
    }

    /// <summary>A file waiting in the box opened in its app: written first, off the UI thread, to %TEMP%\Vision\Preview\&lt;hash&gt;\…
    /// (once by content, so opening it again doesn't copy it again); a pasted text opens in the viewer to edit.</summary>
    private void OpenChip(ComposerChip chip)
    {
        if (chip.IsPasted)
        {
            EditPasted(chip);
            return;
        }
        var attachment = chip.Attachment;
        _ = Task.Run(() =>
        {
            try
            {
                var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(attachment.Data))[..16];
                var folder = Path.Combine(Path.GetTempPath(), "Vision", "Preview", hash);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, AttachmentStoreName(attachment.Name));
                if (!File.Exists(path)) File.WriteAllBytes(path, attachment.Data);
                return path;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }).ContinueWith(written =>
        {
            if (written.IsCompletedSuccessfully && written.Result is { } path) OpenFile(path);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>A name that is a file name (an attachment's could be anything).</summary>
    private static string AttachmentStoreName(string name)
    {
        var last = Path.GetFileName(name.Replace('/', '\\'));
        var clean = new string(last.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length == 0 ? "Attachment" : clean;
    }

    private void EditPasted(ComposerChip chip)
    {
        if (!chip.IsPasted) return;
        var current = chip.Attachment.Digest?.Text ?? TextUtil.Utf8NoBom.GetString(chip.Attachment.Data);
        if (TextViewerWindow.Edit(Window.GetWindow(this), "Pasted text", current) is not { } edited || edited == current) return;
        if (edited.Trim().Length == 0)
        {
            _attachments.Remove(chip);
            return;
        }
        chip.Attachment = AttachmentReader.Pasted(edited, chip.Name);
        RefreshChipDeliveries();
        KeepBox();
    }

    // MARK: Under a sent message

    /// <summary>Where a sent badge's copy is kept with the open chat (a picture's or a file's), whether or not it is still there.</summary>
    internal string? SentKeptPath(AttachmentBadge badge) =>
        _session is { } session ? AgentHost.KeptPathOf(_model.Host.AttachmentStoreFor(session.Id), badge) : null;

    /// <summary>The card for one thing a sent message carried: no ×, file cards compact.</summary>
    internal FrameworkElement SentCardVisual(SentCard card) => card switch
    {
        SentPicture picture when picture.Path is { } path => SentPictureCard(picture.Name, path),
        SentPicture picture => SentFileCard(picture.Name, "Image", picture.Badge?.Tooltip ?? picture.Name, null),
        SentFile file => SentFileCard(file.Badge.IsPasted ? "Pasted text" : file.Badge.Name, WithoutPastedPrefix(file.Badge.Label),
            file.Badge.Tooltip + (file.Path is null ? "" : "\nClick to open"), file.Path, file.Badge.IsPasted ? "TXT" : null),
        SentLink link => SentLinkCard(link.Link),
        _ => new FrameworkElement(),
    };

    private PictureCard SentPictureCard(string name, string path)
    {
        var card = new PictureCard(name, AttachmentCard.CardHeight, new CardActions
        {
            Open = () => EnlargeFile(path),
            Menu = PictureFileMenu(path, name, null),
        }, namedByLine: false, path: path);
        _ = LoadSentPicture(card, path);
        return card;
    }

    private static async Task LoadSentPicture(PictureCard card, string path)
    {
        var image = await ImageThumbnails.LoadAsync(path, ImageThumbnails.ChipEdge);
        card.Update(image, image is null ? await Task.Run(() => NamedAttachments.ProblemAt(path)) ?? NamedProblem.Unreadable : null);
        if (image is null) card.ContextMenu = AttachmentCard.Menu([("Copy Path", () => Copy(path))]);
    }

    private FileCard SentFileCard(string name, string secondary, string tooltip, string? path, string? tile = null)
    {
        var card = new FileCard(name, compact: true, new CardActions
        {
            Open = path is null ? null : () => OpenFile(path),
            Menu = path is null ? [] : [("Open", () => OpenFile(path)), ("Reveal in Explorer", () => ShellIntegration.RevealInExplorer(path)), ("Copy Path", () => Copy(path))],
        }, namedByLine: false);
        card.SetName(name, tile);
        card.SetSecondary(secondary);
        card.Describe(tooltip, $"File {name}, {secondary}");
        if (path is null) card.Cursor = null;
        return card;
    }

    /// <summary>A file or folder a sent message linked by its path: click reveals it in Explorer.</summary>
    private FileCard SentLinkCard(LinkedPath link)
    {
        var path = link.IsFolder ? link.Bare : link.Path;
        var info = new LinkCard(link, isReferenced: false);
        var card = new FileCard(link.Name, compact: true, new CardActions
        {
            Open = () => ShellIntegration.RevealInExplorer(path),
            Menu = [("Open", () => OpenPath(path, info.IsFolder)), ("Reveal in Explorer", () => ShellIntegration.RevealInExplorer(path)), ("Copy Path", () => Copy(link.Path))],
        }, namedByLine: false);
        void Refresh()
        {
            card.SetFolder(info.IsFolder);
            card.SetSecondary(info.Secondary, info.Exists == false);
            card.Describe(info.Exists == false ? $"Not found: {link.Path}" : link.Tooltip, $"{(info.IsFolder ? "Folder" : "File")} {link.Name}, {info.Secondary}");
        }
        info.PropertyChanged += (_, _) => Refresh();
        Refresh();
        _ = info.LoadAsync();
        return card;
    }

    // MARK: Pictures and documents a prompt names, attached again

    /// <summary>Send and "Add to tasks": when the prompt names pictures, or documents only Vision can read, they are read off the UI
    /// thread first and <paramref name="go"/> runs again with them (NamedAttachmentHold). True while that waits; false when it can
    /// go on now. The prompt changed, or another chat is up, once they are read: nothing goes, the box keeps what it has, and a
    /// chat that was left says so.</summary>
    private bool HoldsForNamed(SessionVM session, bool forTaskList, Action go) => _named.Holds(session.Id, ComposedText(), forTaskList, go);

    /// <summary>The chat was left before what its prompt names had been read, so the prompt didn't go: the chat says so, unless the
    /// prompt was changed, cleared or sent after all before it was left.</summary>
    private void NoteLeftUnsent(string chatId, string prompt, bool forTaskList)
    {
        if (_model.Host.Session(chatId) is { } session && Boxes.StillHolds(chatId, prompt)) session.Note(NamedAttachments.LeftNote(forTaskList));
    }

    /// <summary>Reading what the prompt names began or ended: the buttons, and the cards of what is being read.</summary>
    private void ShowNamedReading()
    {
        UpdateSendState();
        foreach (var card in _linkCards.Values) card.IsReading = _named.Reading && NamedAttachments.GoesAlong(card.Link);
    }

    /// <summary>What goes out with the prompt: the box's attachments, and what its lines name not already among them.</summary>
    private List<MessageAttachment> OutgoingAttachments()
    {
        var waiting = _attachments.Select(c => c.Attachment);
        return _named.Ready is { } named ? ReferencedPictures.Merge(waiting, named.Attachments) : waiting.ToList();
    }

    /// <summary>The prompt went (sent, into the running turn, or onto the task list): the chat says what its lines named that
    /// couldn't go with it, and why.</summary>
    private void NoteSkipped(SessionVM session)
    {
        if (_named.Ready is not { } named) return;
        foreach (var note in NamedAttachments.SkippedNotes(named.Skipped)) session.Note(note);
    }

    /// <summary>The prompt was sent, or went into the running turn: a line for what couldn't go with it, the draft on disk cleared,
    /// and what it carried remembered for Try Again.</summary>
    private void AfterComposerSent(SessionVM session, string text, IReadOnlyList<MessageAttachment> attachments)
    {
        NoteSkipped(session);
        _lastSent[session.Id] = (text, attachments);
        ClearDraftAfterSend(session);
    }

    // MARK: Recall

    /// <summary>A sent message as Up in an empty box brings it back: its words and the pictures and files it carried, as lines
    /// with their kept paths.</summary>
    private string RecallTextOf(MessageEntryVM message) =>
        _session is { } session ? _model.Host.RecallText(session.Id, message.Text, message.Attachments) : message.Text;

    // MARK: What a paste is

    /// <summary>Whether the clipboard's paste is its text (ComposerPaste): files win, a picture wins only over no text or a lone
    /// address. False with no text at all, so the picture branches still get their go.</summary>
    private static bool ClipboardPasteIsText()
    {
        try
        {
            return Clipboard.GetDataObject() is { } data && DataObjectPasteIsText(data);
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    /// <summary><see cref="ClipboardPasteIsText"/> for a paste's or a drop's data.</summary>
    private static bool DataObjectPasteIsText(IDataObject data)
    {
        try
        {
            var text = data.GetDataPresent(DataFormats.UnicodeText, autoConvert: true) ? data.GetData(DataFormats.UnicodeText, autoConvert: true) as string : null;
            if (string.IsNullOrEmpty(text)) return false;
            return ComposerPaste.Choice(data.GetFormats(autoConvert: true), text) == PasteKind.Text;
        }
        catch (ExternalException)
        {
            return true;
        }
    }

    private void OnComposerPictureDragOver(object sender, DragEventArgs e)
    {
        if (e.Handled || !DropIsPicture(e.Data)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnComposerPictureDrop(object sender, DragEventArgs e)
    {
        if (e.Handled || !DropIsPicture(e.Data)) return;
        e.Handled = true;
        AttachFromDataObject(e.Data);
    }

    /// <summary>A drop that is a picture by the paste rule (files are the window's own drop), carrying the picture itself.</summary>
    private bool DropIsPicture(IDataObject data)
    {
        if (!_model.Config.PasteAttachmentsEnabled || _session is not { Running: false }) return false;
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) || !data.GetDataPresent(DataFormats.Bitmap)) return false;
            var text = data.GetDataPresent(DataFormats.UnicodeText, autoConvert: true) ? data.GetData(DataFormats.UnicodeText, autoConvert: true) as string : null;
            return ComposerPaste.Choice(data.GetFormats(autoConvert: true), text) == PasteKind.Image;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    // MARK: Self-test hooks

    /// <summary>The tray's cards, for the self-test.</summary>
    internal int SelfTestTrayCards => Tray.Items.Count;

    /// <summary>The tray's height, for the self-test (one row, whatever it holds).</summary>
    internal double SelfTestTrayHeight => Tray.ActualHeight;

    /// <summary>Dashed cards for pictures and files the text names by lines, for the self-test.</summary>
    internal int SelfTestReferencedCards => Tray.Items.OfType<LinkCard>().Count(c => c.IsReferenced);

    /// <summary>Those of them showing their picture, for the self-test.</summary>
    internal int SelfTestReferencedThumbnails => Tray.Items.OfType<LinkCard>().Count(c => c.IsReferenced && c.Thumbnail is not null);

    // MARK: Save Image…

    private void SaveToolImage_Click(object sender, RoutedEventArgs e)
    {
        if (ToolPicture(sender) is { } image) _ = ImageClipboard.SaveAsync(Window.GetWindow(this), "screenshot.png", image: image);
    }
}
