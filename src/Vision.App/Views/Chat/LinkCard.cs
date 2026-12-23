using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

/// <summary>A card in the composer's tray for something named by its path: a folder or file linked by a chip, or — dashed — a
/// picture or file the prompt's own text names by a line (<see cref="IsReferenced"/>). What it says about the file (there or
/// not, its size, a picture's thumbnail) is read off the UI thread.</summary>
public sealed partial class LinkCard(LinkedPath link, bool isReferenced) : ObservableObject
{
    public LinkedPath Link { get; } = link;

    /// <summary>Named by a line in the prompt's text, not a chip: a dashed outline, and × takes the line out of the text.</summary>
    public bool IsReferenced { get; } = isReferenced;

    /// <summary>Null until looked up (and for a path on a network share, which is never looked up from here).</summary>
    [ObservableProperty] private bool? _exists;
    [ObservableProperty] private bool _isFolder = link.IsFolder;
    [ObservableProperty] private long? _bytes;
    /// <summary>A picture's small preview; null until decoded, and for anything else.</summary>
    [ObservableProperty] private BitmapSource? _thumbnail;
    /// <summary>Why a picture can't be shown, or go with the prompt: not there, too large, or not a picture; null when it can.</summary>
    [ObservableProperty] private NamedProblem? _problem;
    /// <summary>It is being read to go with the prompt.</summary>
    [ObservableProperty] private bool _isReading;

    public bool IsImage => Link.IsImage;

    /// <summary>The name the card shows.</summary>
    public string Name => Link.Name;

    /// <summary>The line under the name: the size, "Folder", or "Not found".</summary>
    public string Secondary => Exists == false ? "Not found"
        : IsFolder ? "Folder"
        : Bytes is { } bytes ? AttachmentFormat.Bytes(bytes)
        : " ";

    partial void OnExistsChanged(bool? value) => OnPropertyChanged(nameof(Secondary));
    partial void OnIsFolderChanged(bool value) => OnPropertyChanged(nameof(Secondary));
    partial void OnBytesChanged(long? value) => OnPropertyChanged(nameof(Secondary));

    /// <summary>Look the path up (and a picture's preview) off the UI thread.</summary>
    public async Task LoadAsync()
    {
        if (PromptPaths.IsNetwork(Link.Path)) return;
        var path = Link.IsFolder ? Link.Bare : Link.Path;
        if (IsImage)
        {
            var problem = await Task.Run(() => NamedAttachments.ProblemAt(path));
            var picture = problem is null ? await ImageThumbnails.LoadAsync(path, ImageThumbnails.ChipEdge) : null;
            Thumbnail = picture;
            Problem = problem ?? (picture is null ? NamedProblem.Unreadable : null);
            Exists = Problem is not NamedProblem.NotFound;
            return;
        }
        var (exists, folder, bytes) = await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(path)) return (true, true, (long?)null);
                var info = new FileInfo(path);
                return info.Exists ? (true, false, (long?)info.Length) : (false, false, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return (false, false, null);
            }
        });
        Exists = exists;
        IsFolder = folder || Link.IsFolder;
        Bytes = bytes;
    }
}
