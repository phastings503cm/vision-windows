namespace Vision.Core;

// MARK: - Pictures and documents a prompt names by line, attached again
//
// A prompt can name by whole lines what an earlier one carried (PromptPaths.Composer.cs): a recalled prompt, a draft after a
// relaunch, an earlier prompt quoted from the Prompts panel. Sending it, or putting it on the task list, attaches again what the
// agent couldn't get at by the path alone:
//  * every picture an "Attached image:" line names, and
//  * a document only Vision can read (PDF, Word, PowerPoint, Excel, OpenDocument) named at the copy a chat keeps of what was
//    attached to it (…\files\<hash>\report.pdf).
// Any other file line only names the file, as on the Mac: read_file opens a text file by its path, and a file somebody linked
// where it lives stays a link. What can't go goes as its line, and the chat says why.

/// <summary>Why a picture or document a prompt names didn't go with it.</summary>
public enum NamedProblem
{
    /// <summary>Nothing is at the path any more.</summary>
    NotFound,
    /// <summary>Larger than <see cref="NamedAttachments.MaxBytes"/>.</summary>
    TooLarge,
    /// <summary>It is there but can't be opened, or isn't a picture.</summary>
    Unreadable,
}

/// <summary>A picture or document whose line went as plain text, and why.</summary>
public sealed record NamedSkipped(LinkedPath Link, NamedProblem Problem);

public static class NamedAttachments
{
    /// <summary>A file larger than this isn't attached: the composer's own limit.</summary>
    public const long MaxBytes = 25L * 1024 * 1024;

    /// <summary>What <paramref name="text"/> names that goes with it, each once and in order.</summary>
    public static IReadOnlyList<LinkedPath> In(string text) => PromptPaths.Referenced(text).Where(GoesAlong).ToList();

    /// <summary>Whether what a line names is attached again: a picture, or a document only Vision can read, at the copy a chat
    /// keeps of it.</summary>
    public static bool GoesAlong(LinkedPath link) =>
        link.IsImage || (PromptPaths.KeptFileHash(link.Path) is not null && AttachmentReader.OnlyVisionReads(link.Name));

    /// <summary>Why the file at <paramref name="path"/> can't be attached, as far as looking at it says: not there, or too large;
    /// null when neither. Looks at the disk: call it off the UI thread.</summary>
    public static NamedProblem? ProblemAt(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return !info.Exists ? NamedProblem.NotFound : info.Length > MaxBytes ? NamedProblem.TooLarge : null;
        }
        catch (Exception error) when (IsFileError(error))
        {
            return ProblemOf(error);
        }
    }

    /// <summary>What a failed read means.</summary>
    public static NamedProblem ProblemOf(Exception error) =>
        error is FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException or ArgumentException or NotSupportedException
            ? NamedProblem.NotFound
            : NamedProblem.Unreadable;

    /// <summary>The errors reading a file at any path somebody typed can end in.</summary>
    public static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    /// <summary>Read a document to attach again, or say why not. <paramref name="withText"/> reads its text out too, for a message
    /// going into a running turn, where nothing reads it on the way (a prompt's attachments are read as it is sent). Never
    /// throws. Reads files: call it off the UI thread.</summary>
    public static (MessageAttachment? Attachment, NamedProblem? Problem) ReadDocument(string path, bool withText)
    {
        if (ProblemAt(path) is { } problem) return (null, problem);
        try
        {
            var document = new MessageAttachment(AttachmentKind.File, new LinkedPath(path).Name, File.ReadAllBytes(path));
            return (withText ? AttachmentReader.Digested(document) : document, null);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return (null, ProblemOf(error));
        }
    }

    /// <summary>A problem as a card's tooltip says it, before the path.</summary>
    public static string Label(this NamedProblem problem) => problem switch
    {
        NamedProblem.NotFound => "Not found",
        NamedProblem.TooLarge => $"Too large to attach (over {LimitText})",
        _ => "Can't be read",
    };

    private static readonly string LimitText = $"{MaxBytes / (1024 * 1024)} MB";

    /// <summary>The chat's lines for what went as plain text, one per reason: "Picture not found, so its line went as plain text:
    /// `C:\…`", "File too large to attach (over 25 MB), so its line went as plain text: `C:\…`", or the plural for several.</summary>
    public static IReadOnlyList<string> SkippedNotes(IEnumerable<NamedSkipped> skipped) =>
        skipped.GroupBy(s => (s.Link.IsImage, s.Problem)).Select(group =>
        {
            var paths = group.Select(s => $"`{s.Link.Path}`").ToList();
            var what = (group.Key.IsImage ? "Picture" : "File") + (paths.Count == 1 ? "" : "s");
            var why = group.Key.Problem switch
            {
                NamedProblem.NotFound => "not found",
                NamedProblem.TooLarge => $"too large to attach (over {LimitText})",
                _ => "couldn't be read",
            };
            var went = paths.Count == 1 ? "its line went" : "their lines went";
            return $"{what} {why}, so {went} as plain text: {string.Join(", ", paths)}";
        }).ToList();

    /// <summary>What a chat says when it was left before what its prompt names had been read, so the prompt didn't go.</summary>
    /// <param name="forTaskList">It was on its way to the chat's tasks.</param>
    public static string LeftNote(bool forTaskList) =>
        (forTaskList ? "Not added to this chat's tasks" : "Not sent") +
        ": you left this chat before the pictures and files your message names had been read. It is still in the box.";
}

/// <summary>Holds a prompt back while the pictures and documents its lines name are read, then lets it go once, with them. The
/// composer's Send and "Add to tasks" both come through here, so neither sends without what is still being read, or twice. All of
/// it runs on the thread that owns the box; only <paramref name="read"/> works off it.</summary>
/// <param name="read">Reads what the lines name (its text too, when told to).</param>
/// <param name="box">The chat and the prompt in its box now; null with no chat open.</param>
/// <param name="intoTurn">Whether a message sent in the chat now goes into its running turn.</param>
/// <param name="readingChanged">Reading began or ended.</param>
/// <param name="left">The prompt didn't go, because its chat wasn't on screen once it was read: the chat, the prompt, and whether
/// it was on its way to the task list.</param>
public sealed class NamedAttachmentHold<T>(Func<IReadOnlyList<LinkedPath>, bool, Task<T>> read, Func<(string Chat, string Text)?> box,
                                           Func<string, bool> intoTurn, Action? readingChanged = null,
                                           Action<string, string, bool>? left = null) where T : class
{
    private sealed record Prompt(string Chat, string Text, bool ForTaskList, bool WithText);

    private Prompt? _reading;
    private (Prompt For, T Loaded)? _ready;

    /// <summary>What a prompt names is being read.</summary>
    public bool Reading => _reading is not null;

    /// <summary>Whether this very prompt is what is being read for (Send is off for it): once it is changed, or another chat's box
    /// is up, there is nothing to wait for.</summary>
    public bool ReadsFor(string chat, string text) => _reading is { } now && now.Chat == chat && now.Text == text;

    /// <summary>What was read for the prompt going now; null while none is.</summary>
    public T? Ready => _ready?.Loaded;

    /// <summary>Whether the prompt has to wait. True: what it names is being read, and <paramref name="go"/> runs once it is —
    /// once, however often it is asked for meanwhile, and not at all when another chat is up by then or the prompt changed (the
    /// box keeps it). False: it names nothing, or this is <paramref name="go"/> running, with <see cref="Ready"/> to send.</summary>
    /// <param name="forTaskList">It goes on the task list, which keeps a document's bytes and has it read when its turn comes. Only
    /// a message into a running turn has a document's text read here: a long scan can take minutes.</param>
    public bool Holds(string chat, string text, bool forTaskList, Action go)
    {
        var withText = !forTaskList && intoTurn(chat);
        if (_ready is { } ready && ready.For.Chat == chat && ready.For.Text == text && (ready.For.WithText || !withText)) return false;
        _ready = null;
        var links = NamedAttachments.In(text);
        if (links.Count == 0) return false;
        if (ReadsFor(chat, text)) return true;
        _ = ReadThenGo(new Prompt(chat, text, forTaskList, withText), links, go);
        return true;
    }

    private async Task ReadThenGo(Prompt prompt, IReadOnlyList<LinkedPath> links, Action go)
    {
        _reading = prompt;
        readingChanged?.Invoke();
        T loaded;
        try
        {
            loaded = await read(links, prompt.WithText);
        }
        finally
        {
            // (Not when another prompt was asked for meanwhile, in another chat's box: that one is being read now.)
            if (ReferenceEquals(_reading, prompt)) _reading = null;
            readingChanged?.Invoke();
        }
        // (Asked for again since another chat's prompt was: it goes with that read.)
        if (ReadsFor(prompt.Chat, prompt.Text)) return;
        var now = box();
        if (now?.Chat != prompt.Chat)
        {
            left?.Invoke(prompt.Chat, prompt.Text, prompt.ForTaskList);
            return;
        }
        if (now?.Text != prompt.Text) return;
        _ready = (prompt, loaded);
        try
        {
            go();
        }
        finally
        {
            // Sent, queued or refused: the next try reads them again, as they are then.
            _ready = null;
        }
    }
}
