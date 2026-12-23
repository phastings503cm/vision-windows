namespace Vision.Core;

// MARK: - The prompt boxes, per chat and per mode and project for new chats (Vision for macOS 0.26: PromptBox.swift)
//
// Each chat keeps what was typed in its box and not sent, under its id. A new chat nobody has used keeps it under the key the new
// chats of its mode and project share (NewChatBox), so what was typed waits for the next new chat there when this one goes — and
// the first thing done in the chat makes the text the chat's: the next save moves it over. The words reach the disk through the
// drafts folder (DraftStore: drafts\<key>.txt, written off the UI thread), with pictures, files and folders written out as lines
// that name them by path; the cards themselves stay in memory while the app runs, so they come back as cards. A box's pictures and
// files are kept in that box's own attachments folder; text moved out of a chat that may go has what it names copied along.
//
// Everything here runs on the UI thread, as the composer does (keeping the files goes off it and comes back through the host).

/// <summary>What the prompt boxes need from the app: which chats there are, which of them are new chats nobody used, and where a
/// box's pictures and files are kept.</summary>
public interface IPromptBoxChats
{
    /// <summary>Whether the chat is in the list.</summary>
    bool Exists(string chatId);

    /// <summary>The box the chat shares with the new chats of its mode and project (<see cref="NewChatBox.Key"/>) while it is a
    /// new chat nobody has used; null once it has been used, or when it is gone.</summary>
    string? NewChatKey(string chatId);

    /// <summary>The folder box <paramref name="key"/>'s pictures and files are kept in.</summary>
    string FilesFolder(string key);

    /// <summary>Keep these pictures and files of box <paramref name="key"/> on disk, off the caller's thread, then call
    /// <paramref name="done"/> back on it with where each one was kept (null: it wasn't).</summary>
    void KeepFiles(string key, IReadOnlyList<MessageAttachment> attachments, Action<IReadOnlyList<string?>> done);
}

/// <summary>Every prompt box: what each chat's composer shows and the drafts folder keeps.</summary>
public sealed class PromptBoxStore(DraftStore drafts, IPromptBoxChats chats)
{
    /// <summary>A box as the store holds it in memory.</summary>
    private sealed class HeldBox
    {
        public PromptBox Box = PromptBox.Empty;
        /// <summary>Where its pictures and files are kept on disk, by their bytes (a file read again is another card): the saved
        /// text names them there, so a relaunch brings them back as lines.</summary>
        public readonly Dictionary<byte[], string> Kept = new(ReferenceEqualityComparer.Instance);
        /// <summary>The ones being kept right now.</summary>
        public readonly HashSet<byte[]> Keeping = new(ReferenceEqualityComparer.Instance);
        /// <summary>Changed since it was last written.</summary>
        public bool Unsaved;

        /// <summary>The text as it is saved: as typed without cards; with cards, their lines written out (folders and linked files,
        /// and the pictures and files kept on disk).</summary>
        public string ForDisk
        {
            get
            {
                var links = new List<LinkedPath>(Box.Links);
                foreach (var item in Box.Attachments)
                {
                    if (Kept.TryGetValue(item.Data, out var path)) links.Add(item.Kind == AttachmentKind.Image ? LinkedPath.Image(path) : new LinkedPath(path));
                }
                return PromptPaths.DraftForDisk(Box.Text, links);
            }
        }
    }

    /// <summary>The boxes in memory, by where they are kept: a chat's id, or the key the new chats of one mode and project share.</summary>
    private readonly Dictionary<string, HeldBox> _held = new(StringComparer.Ordinal);
    /// <summary>Which of them each chat uses, from when its composer first opened (or it was given one of its own).</summary>
    private readonly Dictionary<string, string> _inUse = new(StringComparer.Ordinal);
    /// <summary>How many composers show each chat.</summary>
    private readonly Dictionary<string, int> _composers = new(StringComparer.Ordinal);

    // MARK: For the composer

    /// <summary>What waits in the chat's box, now that a composer shows it. A new chat nobody has used shows what was last typed
    /// in a new chat of its mode and project.</summary>
    public PromptBox Open(string chatId)
    {
        _composers[chatId] = _composers.GetValueOrDefault(chatId) + 1;
        return Contents(KeyFor(chatId));
    }

    /// <summary>Give a new chat a box of its own from the start, so it opens empty (what is said to voice input isn't sent along
    /// with something left unsent before; that waits for the next new chat, and so does this one's if it isn't used).</summary>
    public void StartEmpty(string chatId) => _inUse[chatId] = chatId;

    /// <summary>What the box holds changed (a keystroke, a card): in memory at once; <see cref="Save"/> puts it on disk.</summary>
    public void Keep(PromptBox box, string chatId)
    {
        string key;
        if (_inUse.TryGetValue(chatId, out var inUse)) key = inUse;
        else if (chats.Exists(chatId)) key = KeyFor(chatId);
        else return; // Deleted or archived with the box it had.
        Hold(box, key);
    }

    /// <summary>Put what the chat's box holds on disk now. (Asks again where it is kept: using the chat moves the text to it.)</summary>
    public void Save(string chatId)
    {
        if (chats.Exists(chatId)) Write(KeyFor(chatId));
        // A new chat that went: its text waits for the next one.
        else if (_inUse.TryGetValue(chatId, out var key)) Write(key);
    }

    /// <summary>A composer moved on from the chat, or went: everything in its box is saved now.</summary>
    public void Close(string chatId)
    {
        Save(chatId);
        var showing = _composers.GetValueOrDefault(chatId);
        if (showing > 1) _composers[chatId] = showing - 1;
        else _composers.Remove(chatId);
        if (!chats.Exists(chatId)) _inUse.Remove(chatId);
    }

    /// <summary>The box was sent, or cleared: nothing waits any more, here or on disk.</summary>
    public void Clear(string chatId)
    {
        if (_inUse.TryGetValue(chatId, out var key) && key != chatId) Drop(key);
        Drop(chatId);
    }

    /// <summary>Put every box on disk (the app is quitting).</summary>
    public void SaveAll()
    {
        foreach (var chatId in _inUse.Keys.ToList()) Save(chatId);
        foreach (var key in _held.Keys.ToList()) Write(key);
    }

    /// <summary>Whether <paramref name="prompt"/>, as the composer puts it together to send, is still what waits in the chat's box.</summary>
    public bool StillHolds(string chatId, string prompt)
    {
        var box = Contents(InUse(chatId) ?? chatId);
        return PromptPaths.ComposeLinks(box.Text.Trim(), box.Links) == prompt;
    }

    /// <summary>Whether a composer shows the chat now.</summary>
    public bool IsShowing(string chatId) => _composers.ContainsKey(chatId);

    // MARK: Chats that go

    /// <summary>The chat was deleted: what was typed in it goes with it. A new chat's box isn't its own, and waits for the next one.
    /// (Where its box is, is not asked again: the chat is half gone.)</summary>
    public void ChatDeleted(string chatId)
    {
        if (_inUse.TryGetValue(chatId, out var key) && key != chatId) Write(key);
        Drop(chatId);
        _held.Remove(chatId);
        if (_inUse.TryGetValue(chatId, out var own) && own == chatId) _inUse.Remove(chatId);
    }

    /// <summary>These new chats nobody used are about to go: what was typed in them waits for the next new chat of the same mode
    /// and project (<paramref name="going"/>: each chat and its shared key). What turns up for the box the chat on screen
    /// (<paramref name="onScreenChatId"/>) shows is set beside it, rather than written over by the next keystroke there.</summary>
    public void TakeIn(IReadOnlyList<(string ChatId, string Key)> going, string? onScreenChatId)
    {
        var onScreen = onScreenChatId is not null && _inUse.TryGetValue(onScreenChatId, out var shown) ? shown : null;
        foreach (var group in going.GroupBy(g => g.Key, StringComparer.Ordinal))
        {
            var key = group.Key;
            var boxes = group.Select(g => _inUse.TryGetValue(g.ChatId, out var used) ? used : g.ChatId).ToList();
            Gather(boxes, key == onScreen ? NewChatBox.Beside(key) : key);
            Write(key);
            // A composer still showing one of them puts its last words there too.
            foreach (var (chatId, _) in group)
            {
                if (_inUse.TryGetValue(chatId, out var used) && used != chatId) _inUse[chatId] = key;
            }
        }
    }

    // MARK: Where a box is kept

    /// <summary>Where the chat's unsent text is kept: with the chat, or — while nobody has used it — in the box new chats of its
    /// mode and project share. A chat with a box of its own keeps it, even when what was done in it came to nothing.</summary>
    public string KeyFor(string chatId)
    {
        _inUse.TryGetValue(chatId, out var before);
        if (before == chatId) return chatId;
        if (!chats.Exists(chatId)) return before ?? chatId;
        var key = chats.NewChatKey(chatId) ?? chatId;
        if (before != key)
        {
            // (Opened as a new chat: text an earlier version kept with the chat itself comes to the shared box, and so does what
            // the clean-up at launch set beside it. Used since: the shared box's text comes with it.)
            var from = new List<string> { before ?? chatId };
            if (key != chatId) from.Add(NewChatBox.Beside(key));
            Gather(from, key);
            _inUse[chatId] = key;
        }
        return key;
    }

    /// <summary>What is waiting under <paramref name="key"/>: as it is in memory, or as the disk has it.</summary>
    public PromptBox Contents(string key) =>
        _held.TryGetValue(key, out var held) ? held.Box : new PromptBox { Text = drafts.Load(key) };

    /// <summary>Put what is held under <paramref name="key"/> on disk, when it changed. Words alone are read back from the drafts;
    /// a box with cards stays in memory.</summary>
    public void Write(string key)
    {
        if (!_held.TryGetValue(key, out var held) || !held.Unsaved) return;
        var text = held.ForDisk;
        if (drafts.Load(key) != text) drafts.Save(key, text);
        held.Unsaved = false;
        if (!held.Box.HasCards) _held.Remove(key);
    }

    /// <summary>Forget what waits under <paramref name="key"/>, on disk too.</summary>
    public void Drop(string key)
    {
        _held.Remove(key);
        drafts.Clear(key);
    }

    /// <summary>When what is kept under <paramref name="key"/> last changed (UTC; long ago when nothing is).</summary>
    public DateTime UnsentDate(string key) =>
        _held.TryGetValue(key, out var held) && held.Unsaved ? DateTime.UtcNow : drafts.LastChanged(key);

    /// <summary>Move what waits in the boxes <paramref name="keys"/> into <paramref name="target"/>. When more than one of them
    /// (or the target itself) holds something, all of it is kept, the newest words first.</summary>
    public void Gather(IReadOnlyList<string> keys, string target)
    {
        var found = new List<(string Key, PromptBox Box, DateTime Date)>();
        var kept = new Dictionary<byte[], string>(ReferenceEqualityComparer.Instance);
        var besides = NewChatBox.Beside(target);
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            if (key == target) continue;
            var waiting = Contents(key);
            if (waiting.IsEmpty)
            {
                // Emptied here (sent or cleared) and not written yet: nothing waits there, on disk either.
                if (_held.ContainsKey(key)) Drop(key);
                continue;
            }
            // A chat's own pictures and files go with the chat: what its text names comes along, and its cards are kept again.
            var fromChat = !NewChatBox.IsKey(key) && NewChatBox.IsKey(target);
            if (fromChat) waiting = waiting with { Text = NewChats.MoveKeptFiles(waiting.Text, chats.FilesFolder(key), chats.FilesFolder(target)) };
            // (What was set beside the box is older than anything in it, whenever it was written there.)
            found.Add((key, waiting, key == besides ? DateTime.MinValue : UnsentDate(key)));
            if (!fromChat && _held.TryGetValue(key, out var held))
            {
                foreach (var (data, path) in held.Kept) kept[data] = path;
            }
        }
        if (found.Count == 0) return;
        var there = Contents(target);
        if (!there.IsEmpty) found.Add((target, there, UnsentDate(target)));
        foreach (var item in found.Where(f => f.Key != target)) Drop(item.Key);
        var into = HeldOf(target);
        into.Box = PromptBox.Joined(found.OrderByDescending(f => f.Date).Select(f => f.Box));
        foreach (var (data, path) in kept) into.Kept[data] = path;
        into.Unsaved = true;
        KeepFiles(target);
        Write(target);
    }

    private HeldBox HeldOf(string key)
    {
        if (!_held.TryGetValue(key, out var held)) _held[key] = held = new HeldBox();
        return held;
    }

    /// <summary>Take <paramref name="box"/> as what waits under <paramref name="key"/>: in memory at once.</summary>
    private void Hold(PromptBox box, string key)
    {
        var held = HeldOf(key);
        held.Box = box;
        held.Unsaved = true;
        KeepFiles(key);
    }

    /// <summary>Keep the box's pictures and files on disk (off the UI thread), so its saved text can name them. A paste is its
    /// text: nothing to keep.</summary>
    private void KeepFiles(string key)
    {
        if (!_held.TryGetValue(key, out var held) || held.Box.Attachments.Count == 0) return;
        var waiting = held.Box.Attachments
            .Where(a => a.Digest?.Format != DigestFormat.Pasted && !held.Kept.ContainsKey(a.Data) && !held.Keeping.Contains(a.Data))
            .GroupBy(a => a.Data, ReferenceEqualityComparer.Instance).Select(g => g.First())
            .ToList();
        if (waiting.Count == 0) return;
        foreach (var item in waiting) held.Keeping.Add(item.Data);
        chats.KeepFiles(key, waiting, paths =>
        {
            // (Sent, cleared or moved meanwhile: nothing to note.)
            if (!_held.TryGetValue(key, out var now)) return;
            for (var i = 0; i < waiting.Count && i < paths.Count; i++)
            {
                now.Keeping.Remove(waiting[i].Data);
                if (paths[i] is { } path) now.Kept[waiting[i].Data] = path;
            }
            now.Unsaved = true;
            Write(key);
        });
    }

    // MARK: Tests

    /// <summary>Where the box held under <paramref name="key"/> keeps its pictures and files, as far as they are on disk.</summary>
    internal IReadOnlyCollection<string> KeptPaths(string key) => _held.TryGetValue(key, out var held) ? held.Kept.Values : [];

    /// <summary>Whether a box is held in memory under <paramref name="key"/>.</summary>
    internal bool Holds(string key) => _held.ContainsKey(key);

    /// <summary>The box a chat uses, from when its composer opened it (null before that).</summary>
    public string? InUse(string chatId) => _inUse.GetValueOrDefault(chatId);
}
