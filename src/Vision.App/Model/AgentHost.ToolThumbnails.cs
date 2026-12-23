using System.Windows.Media.Imaging;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Tool screenshots are thumbnailed off the UI thread
//
// A screenshot or a picture a tool captured used to be decoded to its 720 px card thumbnail on the UI thread, while every other
// chat streamed. It is decoded on the engine's thread now, as the event leaves the run, and reaches the UI thread ready to show
// (frozen), in its place among the run's other events. A picture the thumbnailer can't make smaller is decoded whole instead.
// (Vision for macOS 0.22: ImageThumbnails, 19efd83.)

/// <summary><see cref="EngineEvent.ToolImages"/> with its thumbnails made: each frozen preview beside the picture it came from.</summary>
internal sealed record ToolThumbnails(string Id, IReadOnlyList<(BitmapSource Thumbnail, byte[]? Original)> Images) : EngineEvent
{
    /// <summary>The address of the web page each picture shows, when the browser said (one for each of <see cref="Images"/>).</summary>
    public IReadOnlyList<string?> Pages { get; init; } = [];
}

public sealed partial class AgentHost
{
    /// <summary>The longer side a tool card's picture is decoded at.</summary>
    public const int ToolCardEdge = 720;

    /// <summary>Pictures a tool captured, made into thumbnails on the calling thread; any other event as it is.</summary>
    internal static EngineEvent WithThumbnails(EngineEvent evt) =>
        evt is EngineEvent.ToolImages images ? MakeThumbnails(images) : evt;

    internal static ToolThumbnails MakeThumbnails(EngineEvent.ToolImages images)
    {
        var made = images.Images
            .Select(i => (Thumbnail: ImageThumbnails.Decode(i.Data, ToolCardEdge) ?? ImageTools.Load(i.Data), Original: (byte[]?)i.Data, i.Page))
            .Where(i => i.Thumbnail is not null)
            .ToList();
        return new ToolThumbnails(images.Id, made.Select(i => (i.Thumbnail!, i.Original)).ToList()) { Pages = made.Select(i => i.Page).ToList() };
    }
}
