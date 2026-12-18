using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The composer's side of the timeline (Vision for macOS 0.22/0.23)
//
// A message sent while the agent works shows what it carried, added as each copy is kept (a late one still lands); and a
// turn that ended in an error offers Try Again and Edit and Resend right under it.

public sealed partial class MessageEntryVM
{
    /// <summary>On a failed turn's error, while it is the chat's last entry and nothing runs: Try Again and Edit and Resend.</summary>
    [ObservableProperty] private bool _canRetry;
}

public sealed partial class SessionVM
{
    /// <summary>Add badges under a message (a message sent while the agent works: its pictures and files, as each is kept). Badges
    /// already there stay, and one already there isn't added twice, so a copy that lands late is never lost.</summary>
    public void AddAttachments(string entryId, IReadOnlyList<AttachmentBadge> badges)
    {
        if (badges.Count == 0 || Entries.FirstOrDefault(e => e.Id == entryId) is not MessageEntryVM message) return;
        var merged = message.Attachments.ToList();
        foreach (var badge in badges)
        {
            if (!merged.Contains(badge)) merged.Add(badge);
        }
        if (merged.Count != message.Attachments.Count) message.Attachments = merged;
    }
}
