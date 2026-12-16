using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Views.Chat;

/// <summary>One attachment waiting in the composer, as its chip shows it: "report.pdf  PDF · 42 pages · sent as text",
/// or for a large paste "Pasted text · 10,214 lines · 412 KB · sent as text in 13 parts" (view, edit, remove).</summary>
public sealed partial class ComposerChip : ObservableObject
{
    public ComposerChip(MessageAttachment attachment) => _attachment = attachment;

    /// <summary>The attachment, read (its digest filled in) once reading finishes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(IsReading), nameof(IsPasted), nameof(ShowsName), nameof(Summary), nameof(Label),
        nameof(Glyph), nameof(Tooltip), nameof(TypeLabel), nameof(Size), nameof(Detail))]
    private MessageAttachment _attachment;

    /// <summary>A picture's small preview, shown in place of its glyph (click it for the whole picture); null until it is
    /// decoded, and for files.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasThumbnail), nameof(Tooltip))] private BitmapSource? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public bool IsImage => Attachment.Kind == AttachmentKind.Image;

    /// <summary>How it will be sent on the current route ("sent as text", "sent as image" …); empty while it is read.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Label), nameof(Tooltip), nameof(Detail))] private string _delivery = "";

    public string Name => Attachment.Name;

    /// <summary>A file Vision is still reading (a big PDF can take a moment).</summary>
    public bool IsReading => Attachment.Digest is null && Attachment.Kind == AttachmentKind.File;

    public bool IsPasted => Attachment.Digest?.Format == DigestFormat.Pasted;

    /// <summary>A paste's file name means nothing to the user; the chip names it by its summary alone.</summary>
    public bool ShowsName => !IsPasted;

    public string Summary => Attachment.Digest?.Summary ?? (Attachment.Kind == AttachmentKind.Image ? "Image" : "Reading…");

    public string Label => Delivery.Length > 0 && !IsReading ? $"{Summary} · {Delivery}" : Summary;

    /// <summary>The file card's tile: its type in capitals ("PDF"); "TXT" for a large paste.</summary>
    public string TypeLabel => IsPasted ? "TXT" : AttachmentFormat.TypeLabel(Name);

    /// <summary>"412 KB".</summary>
    public string Size => AttachmentFormat.Bytes(Attachment.Data.LongLength);

    /// <summary>The card's second line: its size, then what it is and how it goes (a paste's summary has its size already).</summary>
    public string Detail => IsPasted ? Label : $"{Size} · {Label}";

    public string Glyph => IsPasted ? Icons.Document : Attachment.Kind == AttachmentKind.Image ? Icons.Picture : Icons.Attach;

    public string Tooltip
    {
        get
        {
            var lines = new List<string> { IsPasted ? "Pasted text" : Name, Detail };
            if (Attachment.Digest?.Problem is { } problem) lines.Add(problem);
            if (IsPasted) lines.Add("Click to view or edit it.");
            if (HasThumbnail) lines.Add("Click the picture to enlarge it.");
            return string.Join("\n", lines);
        }
    }

    // The part count for the chip's label, kept per part size (splitting a long text costs a pass over it).
    private (int Inline, int Part) _partsFor = (-1, -1);
    private int _parts = 1;
    private AttachmentDigest? _partsDigest;

    /// <summary>How many parts its text makes under <paramref name="budget"/>.</summary>
    public int PartCount(AttachmentBudget budget)
    {
        if (Attachment.Digest is not { } digest) return 1;
        if (_partsFor != (budget.InlineChars, budget.PartChars) || !ReferenceEquals(_partsDigest, digest))
        {
            _parts = AttachmentPrep.PartCount(digest, budget);
            _partsFor = (budget.InlineChars, budget.PartChars);
            _partsDigest = digest;
        }
        return _parts;
    }
}

/// <summary>A picture or file the prompt's text names by path ("Attached image: C:\…", "Attached file: C:\…" — a recalled
/// prompt), shown as a card while the line is in the box: sending the prompt attaches it again. × takes its line out.</summary>
public sealed partial class ReferenceCard(AttachedPath link) : ObservableObject
{
    public AttachedPath Link { get; } = link;

    public string Name => Link.Name;

    public bool IsImage => Link.IsImage;

    public string TypeLabel => AttachmentFormat.TypeLabel(Name);

    /// <summary>The picture, small; null until it is read, and for files.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasThumbnail))] private BitmapSource? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>"412 KB" once read off the disk; "Not found" when nothing is there; empty while it is read.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Detail), nameof(Tooltip))] private string _size = "";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Detail), nameof(Tooltip))] private bool _missing;

    public string Detail => Missing ? "Not found: goes as its path only"
        : Size.Length == 0 ? (IsImage ? "Picture" : "File")
        : $"{Size} · attached again when sent";

    public string Tooltip => $"{Link.Path}\n{Detail}\nNamed by a line in the prompt; × takes the line out.";
}
