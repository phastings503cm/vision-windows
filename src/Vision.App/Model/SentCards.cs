using Vision.Core;

namespace Vision.App.Model;

// MARK: - What a sent message carried, as cards under its bubble (Vision for macOS 0.22: SentMedia)
//
// Under a message you sent: the pictures it carried (kept with the chat), the pictures its lines name that didn't also travel
// as a kept copy, the files it carried, then the files and folders its lines link. A line whose picture or file also travelled
// kept (the same path, or the copy a typed path was sent as) shows once, as the kept one (PromptPaths.Covers). The bubble
// shows only the words above the block of lines.

/// <summary>One card under a sent message.</summary>
public abstract record SentCard;

/// <summary>A picture: a kept one (its badge), or one a line names (no badge). <see cref="Path"/> is where it is on disk, or
/// should be.</summary>
public sealed record SentPicture(string Name, string? Path, AttachmentBadge? Badge) : SentCard;

/// <summary>A file the message carried (or a picture sent before pictures were kept), with where its copy is kept, if it is.</summary>
public sealed record SentFile(AttachmentBadge Badge, string? Path) : SentCard;

/// <summary>A file or folder a line links by its path.</summary>
public sealed record SentLink(LinkedPath Link) : SentCard;

public static class SentCards
{
    /// <summary>The cards under <paramref name="message"/>, in order. <paramref name="keptPath"/> says where a badge's copy is
    /// kept (a picture's, or a file's), or null.</summary>
    public static IReadOnlyList<SentCard> Of(MessageEntryVM message, Func<AttachmentBadge, string?> keptPath)
    {
        if (!message.IsUser) return [];
        var badges = message.Attachments.Select(b => (Badge: b, Path: keptPath(b))).ToList();
        // A line whose picture or file also travelled kept shows once, as the kept one.
        var lines = message.Linked.Where(l => !badges.Any(b => PromptPaths.Covers(l, b.Badge, b.Path))).ToList();
        var cards = new List<SentCard>();
        cards.AddRange(badges.Where(b => b.Badge.HasPreview).Select(b => new SentPicture(b.Badge.Name, b.Path, b.Badge)));
        cards.AddRange(lines.Where(l => l.IsImage).Select(l => new SentPicture(l.Name, l.Path, null)));
        cards.AddRange(badges.Where(b => !b.Badge.HasPreview).Select(b => new SentFile(b.Badge, b.Path)));
        cards.AddRange(lines.Where(l => !l.IsImage).Select(l => new SentLink(l)));
        return cards;
    }
}
