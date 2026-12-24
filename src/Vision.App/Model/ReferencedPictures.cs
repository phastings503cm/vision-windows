using System.IO;
using System.Windows.Media.Imaging;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Pictures (and kept documents) a prompt names by path, read for sending (Vision for macOS 0.22: ReferencedPictures)
//
// A prompt that names pictures by "Attached image: C:\…" lines (a recalled prompt, a draft brought back after a relaunch, a
// failed turn tried again) sends each one still on disk as a picture of the message again, so the model sees it as well as
// its path. The type is checked from the file's first bytes before it is read whole; a PNG inside the limits every model
// server takes goes as it is (so it is kept at the very same path again), anything else is re-encoded the way the composer
// attaches pictures. A kept document its lines name that only Vision can read goes along too (NamedAttachments). What isn't
// there, is too large or can't be read is listed with the reason, so the chat can say its line went as text only.

public static class ReferencedPictures
{
    /// <summary>The pictures and documents read, and those whose lines went as plain text with why, in the prompt's order.</summary>
    public sealed record Loaded(IReadOnlyList<MessageAttachment> Attachments, IReadOnlyList<NamedSkipped> Skipped)
    {
        public static readonly Loaded None = new([], []);
    }

    /// <summary><see cref="Load"/> off the UI thread.</summary>
    public static Task<Loaded> LoadAsync(IReadOnlyList<LinkedPath> links, bool withText = false) =>
        links.Count == 0 ? Task.FromResult(Loaded.None) : Task.Run(() => Load(links, withText));

    /// <summary>Read each picture and document a prompt names (<see cref="NamedAttachments.In"/>), to send with it;
    /// <paramref name="withText"/> reads a document's text out too, for a running turn. Reads files: call it off the UI thread.</summary>
    public static Loaded Load(IReadOnlyList<LinkedPath> links, bool withText = false)
    {
        var attachments = new List<MessageAttachment>();
        var skipped = new List<NamedSkipped>();
        foreach (var link in links)
        {
            var (attachment, problem) = link.IsImage ? Read(link.Path) : NamedAttachments.ReadDocument(link.Path, withText);
            if (attachment is not null) attachments.Add(attachment);
            else skipped.Add(new NamedSkipped(link, problem ?? NamedProblem.Unreadable));
        }
        return new Loaded(attachments, skipped);
    }

    private static (MessageAttachment? Picture, NamedProblem? Problem) Read(string path)
    {
        if (NamedAttachments.ProblemAt(path) is { } problem) return (null, problem);
        try
        {
            var info = new FileInfo(path);
            var head = new byte[12];
            int read;
            using (var stream = info.OpenRead()) read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (PictureType(head.AsSpan(0, read)) is not { } type) return (null, NamedProblem.Unreadable);
            var bytes = File.ReadAllBytes(path);
            var name = info.Name;
            if (type == "png" && bytes.Length <= MaxPngBytes && Sides(bytes) is { } sides && Math.Max(sides.Width, sides.Height) <= MaxSide)
                return (new MessageAttachment(AttachmentKind.Image, name, bytes), null);
            return ImageTools.ToAttachmentPng(bytes) is { } png
                ? (new MessageAttachment(AttachmentKind.Image, Path.ChangeExtension(name, ".png"), png), null)
                : (null, NamedProblem.Unreadable);
        }
        catch (Exception error) when (NamedAttachments.IsFileError(error))
        {
            return (null, NamedAttachments.ProblemOf(error));
        }
    }

    /// <summary>The limits the composer attaches pictures within (<see cref="ImageTools.ToAttachmentPng(BitmapSource, int, int)"/>).</summary>
    private const int MaxSide = 2048;
    private const int MaxPngBytes = 3_750_000;

    /// <summary>A picture's size from its header (the pixels aren't decoded); null when it can't be read.</summary>
    private static (int Width, int Height)? Sides(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>What kind of picture a file's first bytes say it is ("png", "jpeg", "gif", "bmp", "tiff", "webp"); null when
    /// they say it isn't one.</summary>
    public static string? PictureType(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])) return "png";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "jpeg";
        if (head.StartsWith("GIF8"u8)) return "gif";
        if (head.StartsWith("BM"u8)) return "bmp";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00]) || head.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A])) return "tiff";
        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return "webp";
        return null;
    }

    /// <summary>What goes out: <paramref name="existing"/> (the box's attachments), then each one loaded that isn't already there by
    /// its bytes — so a picture named by two paths, or also waiting in the box, goes once.</summary>
    public static List<MessageAttachment> Merge(IEnumerable<MessageAttachment> existing, IEnumerable<MessageAttachment> loaded)
    {
        var output = existing.ToList();
        foreach (var attachment in loaded)
        {
            if (!output.Any(a => a.Data.AsSpan().SequenceEqual(attachment.Data))) output.Add(attachment);
        }
        return output;
    }
}
