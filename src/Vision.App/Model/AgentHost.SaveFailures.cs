using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The app's health: saves that didn't land, chats that couldn't be read
//
// A full disk, a data folder that went read-only, a scanner holding a file: the stores used to swallow these, and the work
// just wasn't there after a restart. Now every store's write failure reaches ReportSaveFailure, which logs it and says so in
// the banner — what couldn't be saved, why, and what to check — at most once every two minutes per kind of save, so a failing
// disk doesn't keep raising a banner the user closed. A save that lands again afterwards lets the next failure speak at once
// (ClearSaveFailure). At launch, chat files that couldn't be read are named: they aren't in the sidebar, and they are left as
// they are. The same words as Vision for macOS (AppTransport.reportSaveFailure).

public sealed partial class AgentHost
{
    /// <summary>What a chat that couldn't be written is, as the banner says it.</summary>
    public const string ConversationWhat = "this conversation";

    /// <summary>A repeat of the same kind of save failure within this long raises no banner.</summary>
    public static readonly TimeSpan SaveFailureRepeat = TimeSpan.FromSeconds(120);

    /// <summary>When each kind of save failure was last put in the banner.</summary>
    private readonly Dictionary<string, DateTimeOffset> _saveFailureReported = new(StringComparer.Ordinal);
    /// <summary>The banner each kind of save failure put up, so a save that lands again can take it down.</summary>
    private readonly Dictionary<string, string> _saveFailureBanners = new(StringComparer.Ordinal);
    /// <summary>The kinds of save that failed and haven't landed since, readable from any thread: a store that reports every
    /// write that lands (the chat log does) costs nothing on the UI thread until one of its writes has failed.</summary>
    private readonly ConcurrentDictionary<string, byte> _saveFailuresOpen = new(StringComparer.Ordinal);

    /// <summary>The clock the repeat window is measured on (tests move it).</summary>
    internal Func<DateTimeOffset> SaveFailureClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>"Vision couldn't save the task queue: Not enough space on the disk. Check that the disk has room and that
    /// C:\Users\…\Vision can be written to — until then, new work may not survive a restart."</summary>
    public static string SaveFailureText(string what, string reason, string dataFolder)
    {
        var why = reason.Trim();
        if (why.Length > 0 && !why.EndsWith('.') && !why.EndsWith('!') && !why.EndsWith('?')) why += ".";
        return $"Vision couldn't save {what}: {why} Check that the disk has room and that {dataFolder} can be written to — "
               + "until then, new work may not survive a restart.";
    }

    /// <summary>Something couldn't be saved: log it and say so in the banner (see the file comment). Safe from any thread.</summary>
    /// <param name="what">What it was, as the banner says it: "this conversation", "the task queue", "the prompt history"…</param>
    public void ReportSaveFailure(string what, string reason)
    {
        _saveFailuresOpen[what] = 0;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ReportSaveFailure(what, reason));
            return;
        }
        var now = SaveFailureClock();
        if (_saveFailureReported.TryGetValue(what, out var last) && now - last < SaveFailureRepeat) return;
        _saveFailureReported[what] = now;
        // Logged with the banner: a failing disk fails every write, and the log needn't say so twice a second.
        DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save {what}: {reason}");
        var text = SaveFailureText(what, reason, DataFolder);
        _saveFailureBanners[what] = text;
        Banner = text;
    }

    /// <summary>The same, from an exception.</summary>
    public void ReportSaveFailure(string what, Exception error) => ReportSaveFailure(what, error.Message);

    /// <summary>A save of <paramref name="what"/> landed again: its next failure is reported at once, and its banner, if it is
    /// still up, comes down. Safe from any thread.</summary>
    public void ClearSaveFailure(string what)
    {
        // Nothing of this kind has failed: nothing to clear (and no trip to the UI thread for it).
        if (!_saveFailuresOpen.ContainsKey(what)) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ClearSaveFailure(what));
            return;
        }
        _saveFailuresOpen.TryRemove(what, out _);
        _saveFailureReported.Remove(what);
        if (_saveFailureBanners.Remove(what, out var text))
        {
            DiagnosticLog.Notice(DiagnosticCategory.Persistence, $"{what} saved again");
            if (Banner == text) Banner = null;
        }
    }

    /// <summary>The sentence naming the chat files that couldn't be read at launch, or null when there are none: "2 chats
    /// couldn't be read and aren't in the sidebar. The files are untouched in C:\…\conversations (a.json, b.json)."</summary>
    public static string? UnreadableChatsText(IReadOnlyList<string> files, string directory)
    {
        var count = files.Count;
        if (count == 0) return null;
        var names = string.Join(", ", files.Take(3).Select(Path.GetFileName));
        return $"{count} chat{(count == 1 ? "" : "s")} couldn't be read and {(count == 1 ? "isn't" : "aren't")} in the sidebar. "
               + $"The file{(count == 1 ? " is" : "s are")} untouched in {directory} ({names}{(count > 3 ? ", …" : "")}).";
    }

    /// <summary>At launch: hook every store this host saves through to the banner, and name the chats that couldn't be read
    /// (unless something more pressing is in the banner already).</summary>
    private void WatchSaves()
    {
        Queue.WriteFailed += (what, reason) => ReportSaveFailure(what, reason);
        Queue.WriteRecovered += ClearSaveFailure;
        PromptStore.WriteFailed += reason => ReportSaveFailure(PromptTimelineStore.What, reason);
        PromptStore.WriteRecovered += () => ClearSaveFailure(PromptTimelineStore.What);
        // The chat log says so itself at most once every two minutes, from a pool thread (ConversationLog.Writer.cs).
        Log.WriteFailed += reason => ReportSaveFailure(ConversationWhat, reason);
        Log.WriteRecovered += () => ClearSaveFailure(ConversationWhat);
        foreach (var file in Log.UnreadableFiles)
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"chat file couldn't be read, left as it is: {Path.GetFileName(file)}");
        if (Banner is null && UnreadableChatsText(Log.UnreadableFiles, Log.StorageDirectory) is { } unreadable) Banner = unreadable;
    }

    /// <summary>Write what the stores gathered and haven't written yet — the task list, the Prompts timelines — and wait until it
    /// is on disk: quitting, and before anything reads the data folder's files directly (a backup).</summary>
    public void FlushGatheredWrites()
    {
        Queue.Flush();
        PromptStore.FlushAll();
    }

    /// <summary>The checkpoint store reports its failed writes too (hooked when it is first made).</summary>
    private CheckpointStore WatchCheckpointSaves(CheckpointStore store)
    {
        store.WriteFailed += reason => ReportSaveFailure(CheckpointStore.What, reason);
        store.WriteRecovered += () => ClearSaveFailure(CheckpointStore.What);
        return store;
    }
}
