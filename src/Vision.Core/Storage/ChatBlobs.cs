using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vision.Core;

// MARK: - Large tool output, kept beside a chat's file
//
// A chat's file is rewritten whole each time it is saved. Tool output is most of its bytes, so a long chat used to rewrite
// megabytes of output that never changed, every time a row was added. Output over `Threshold` is written once, to a file named
// by the SHA-256 of its bytes, in a folder next to the chat's file (`<id>.json` → `<id>.blobs\<hash>.txt`); the row keeps only
// the hash. The same bytes always land in the same file, so writing one again is a no-op, and a file is never changed once
// written. (The same scheme, names and folder as Vision for macOS.)
//
// Shared by the conversation log, which writes and reads these, and `chat_search`, which reads them.

/// <summary>Long tool output and sealed runs of older rows, kept as write-once files beside a chat's file.</summary>
public static class ChatBlobs
{
    /// <summary>Output at least this many UTF-8 bytes long goes to a blob; anything shorter stays in the row.</summary>
    public const int Threshold = 4 * 1024;

    /// <summary>What a row shows when its blob is gone (deleted by hand, a partial backup): a short note, never a failure.</summary>
    public const string UnavailableNote = "(This output is no longer available: its stored copy is missing.)";

    /// <summary>The note a row shows in place of blob <paramref name="reference"/> it couldn't read. The blob's name rides along
    /// at its end, so the next write of the chat stores the reference again rather than the note: a blob that was only
    /// unreadable for a moment (a virus scanner or indexer holding it, out of handles) is back at the next load instead of being
    /// swept away. The note goes through the timeline, the model's transcript and a resync's rebuilt rows as plain text, which
    /// is why the name is in the text and not beside it.</summary>
    public static string Unavailable(string reference) =>
        IsValidRef(reference) ? $"{UnavailableNote} [{reference}]" : UnavailableNote;

    /// <summary>The blob a row's text says couldn't be read (<see cref="Unavailable"/>), if that is what the text is.</summary>
    public static string? UnavailableRef(string text)
    {
        const int tail = 67; // " [" + 64 hex digits + "]"
        if (text.Length != UnavailableNote.Length + tail || !text.StartsWith(UnavailableNote + " [", StringComparison.Ordinal)
            || !text.EndsWith(']')) return null;
        var reference = text.Substring(UnavailableNote.Length + 2, 64);
        return IsValidRef(reference) ? reference : null;
    }

    /// <summary>The folder a chat file's blobs live in: <c>&lt;id&gt;.json</c> → <c>&lt;id&gt;.blobs</c>.</summary>
    public static string Directory(string chatFile) => Path.ChangeExtension(chatFile, ".blobs");

    /// <summary>The file one blob is stored in.</summary>
    public static string PathOf(string reference, string directory) => Path.Combine(directory, reference + ".txt");

    /// <summary>Whether <paramref name="text"/> is long enough to be stored as a blob.</summary>
    public static bool BelongsInBlob(string text) => text.Length >= Threshold / 3 && Encoding.UTF8.GetByteCount(text) >= Threshold;

    /// <summary>The blob name for <paramref name="text"/>: the SHA-256 of all its UTF-8 bytes, in lowercase hex.</summary>
    public static string Ref(string text) => Ref(Encoding.UTF8.GetBytes(text));

    /// <summary>The blob name for raw bytes: the SHA-256 of all of them, in lowercase hex.</summary>
    public static string Ref(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A name this build could have written: 64 lowercase hex digits. Anything else in a row is ignored rather than
    /// turned into a path.</summary>
    public static bool IsValidRef(string? reference) =>
        reference is { Length: 64 } && reference.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>A blob's text, or null when it can't be read (missing, held by another program, no permission).</summary>
    public static string? Read(string reference, string directory)
    {
        if (!IsValidRef(reference)) return null;
        return ReadShared(PathOf(reference, directory)) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;
    }

    /// <summary>Write <paramref name="text"/> as the blob <paramref name="reference"/> unless it is already there. Returns the
    /// bytes written (0 when it was there). Throws when the disk refuses.</summary>
    public static int Write(string text, string reference, string directory) =>
        Write(Encoding.UTF8.GetBytes(text), reference, directory);

    /// <summary>Write <paramref name="bytes"/> as the blob <paramref name="reference"/> unless it is already there. Returns the
    /// bytes written (0 when it was there). Throws when the disk refuses — and when the chat's own folder is gone (a blob is
    /// never written into a folder nothing reads).</summary>
    public static int Write(byte[] bytes, string reference, string directory)
    {
        var target = PathOf(reference, directory);
        if (File.Exists(target)) return 0;
        var parent = Path.GetDirectoryName(Path.GetFullPath(directory));
        if (parent is null || !System.IO.Directory.Exists(parent)) throw new DirectoryNotFoundException($"The folder of {directory} is gone.");
        System.IO.Directory.CreateDirectory(directory);
        var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllBytes(temp, bytes);
        try
        {
            File.Move(temp, target, overwrite: false);
        }
        catch (IOException) when (File.Exists(target))
        {
            // Written meanwhile (the same bytes, by name): this copy isn't needed.
            TryDelete(temp);
            return 0;
        }
        return bytes.Length;
    }

    // MARK: Sealed rows
    //
    // Rows only ever change near the end of a chat (a tool row getting its output, an answer its footer), so the older ones are
    // sealed in runs of a fixed size: each run is written once as a blob holding a JSON array of rows, and the chat's file lists
    // the runs (`sealed`) before its own `items`. A save then rewrites only the newest rows, however long the chat has grown.

    /// <summary>The rows of the sealed runs <paramref name="refs"/>, oldest first. Null when one can't be read or decoded: the
    /// chat is then incomplete, and is treated like a file that can't be read rather than shown with a gap. One failed read is
    /// tried again after a moment (a scanner holding the file for an instant shouldn't lose a chat).</summary>
    public static List<TRow>? ReadSealed<TRow>(IReadOnlyList<string> refs, string directory, JsonSerializerOptions options)
    {
        var rows = new List<TRow>();
        foreach (var reference in refs)
        {
            if (!IsValidRef(reference)) return null;
            var path = PathOf(reference, directory);
            var bytes = ReadShared(path);
            if (bytes is null)
            {
                Thread.Sleep(50);
                bytes = ReadShared(path);
            }
            if (bytes is null) return null;
            try
            {
                if (JsonSerializer.Deserialize<List<TRow>>(bytes, options) is not { } run) return null;
                rows.AddRange(run);
            }
            catch (Exception error) when (error is JsonException or NotSupportedException)
            {
                return null;
            }
        }
        return rows;
    }

    /// <summary>A file's bytes, read without stopping the log's writer from replacing it meanwhile; null when it can't be read.</summary>
    internal static byte[]? ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length > int.MaxValue) return null;
            var bytes = new byte[length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
