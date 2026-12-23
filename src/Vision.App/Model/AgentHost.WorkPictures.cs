using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - How the work looks, after each iteration (Vision for macOS 0.26)
//
// An iteration is a turn, or one round of a goal or a task-list task. When one changed something a person can see, the chat shows how
// that looks now, on a card under the reply. Mostly the agent has looked at its work already: what it captured after its last visible
// change is the picture, and costs nothing. Otherwise the run is asked once, before it ends, to bring the work up and capture it
// (ShowWork, asked by the engine together with whatever else was left open: ClosingAsk).
//
// Nobody asked for these pictures, so they never raise a question and never lend the agent anything: the run is only told of the ways it
// may use already, and what would need a yes is refused without one. Where that isn't enough, or nothing came of it, the offer above the
// prompt box takes over (AgentHost.GoalScreenshot.cs). Settings › General › Show the work after each iteration: Automatically, Ask, Off.
// The same as Vision for macOS's AppTransport+WorkPictures.swift.

public sealed partial class AgentHost
{
    /// <summary>A run whose captures are kept, to show them in the chat.</summary>
    private abstract class CapturingRun(int generation)
    {
        /// <summary>The run's own token (<see cref="SessionVM.RunGeneration"/>): captures of any other run aren't its.</summary>
        public int Generation { get; } = generation;
        public List<GoalScreenshot.Capture> Captures { get; set; } = [];
    }

    /// <summary>One iteration: what it was asked for, and what it captured so far.</summary>
    private sealed class WorkWatch(int generation, string request, DateTimeOffset start) : CapturingRun(generation)
    {
        public string Request { get; } = request;
        public DateTimeOffset Start { get; } = start;
        /// <summary>It was asked to show its work.</summary>
        public bool Asked { get; set; }
        /// <summary>What it had done when that was last judged, by how much there was to go by then.</summary>
        public (int Edits, int Calls, WorkDone? Work)? Judged { get; set; }
    }

    /// <summary>What a stretch of a chat's work is known to have done, for judging off the UI thread what it left to look at.</summary>
    internal sealed record WorkTrace(string Request, DateTimeOffset Start, string Base, IReadOnlyList<string> Roots)
    {
        /// <summary>The files its tools changed last, each once, the oldest change first, and when that was.</summary>
        public List<string> Edited { get; } = [];
        public Dictionary<string, DateTimeOffset> EditedAt { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How many changes there were.</summary>
        public int Edits { get; set; }
        /// <summary>The tools it used, and those it used once something had been changed.</summary>
        public List<string> Tools { get; } = [];
        public List<string> ToolsSinceEdit { get; } = [];
        /// <summary>The picture files it opened.</summary>
        public List<string> Viewed { get; } = [];
        /// <summary>Since when the folder is searched for files that no tool names; null: it isn't.</summary>
        public DateTimeOffset? SearchingSince { get; set; }
        /// <summary>Files that other chats changed meanwhile, which such a search would find too.</summary>
        public HashSet<string> Others { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What an iteration changed that a person can see, and when it changed the last of it.</summary>
    internal sealed record WorkDone(VisualWork.Change Change, DateTimeOffset At);

    /// <summary>The turn or round going on in each chat that shows its work by itself.</summary>
    private readonly Dictionary<string, WorkWatch> _watches = new(StringComparer.Ordinal);
    /// <summary>How often in a row a chat's agent was asked to show its work and didn't, and what it could have used.</summary>
    private readonly Dictionary<string, (GoalScreenshot.Means Means, int Times)> _missedPictures = new(StringComparer.Ordinal);

    /// <summary>Where the chats' pictures and clips are kept: each chat's own attachments folder (WorkFiles).</summary>
    internal WorkFiles WorkFiles => new(AttachmentsRootForTesting ?? AppPaths.Attachments);

    // MARK: What the chat may use

    /// <summary>Whether this PC lets the chat look at the screen without anybody being asked. Windows itself asks nothing, so it does;
    /// the app's tests say otherwise (<see cref="RecordsScreenByDefault"/>) unless they are about it, as on the Mac, whose tests can't
    /// count on the screen either (Vision for macOS: mayRecordScreen).</summary>
    internal Func<bool> MayRecordScreen { get; set; } = () => RecordsScreenByDefault;

    /// <summary>What <see cref="MayRecordScreen"/> says for a host that wasn't told: true, except in the app's tests.</summary>
    internal static bool RecordsScreenByDefault { get; set; } = true;

    /// <summary>The ways of taking a picture this chat has without a question to anybody: a page in the browser, a picture file, and
    /// the screen when the user has allowed it in this chat (or it has full access).</summary>
    internal GoalScreenshot.Means FreeMeans(SessionVM vm)
    {
        var all = CaptureMeans(vm);
        var mayLook = (vm.Preset == PermissionPreset.FullAccess || MayObserve(vm.Id)) && MayRecordScreen();
        return new GoalScreenshot.Means(all.Screen && mayLook, all.Browser, all.Device, all.Files);
    }

    /// <summary>Whether this chat's agent may use the keyboard and the mouse without a question.</summary>
    internal bool MayAct(SessionVM vm) =>
        vm.Preset == PermissionPreset.FullAccess || _grants.TryGetValue(vm.Id, out var grants) && grants.Has(ComputerAccess.Control);

    /// <summary>The ways the prompt tells the agent to show its work with (WorkingRules.Showing); null when it isn't to show it by itself.
    /// (Picture files alone are too little to tell every chat about: the run is asked when it made one.)</summary>
    internal GoalScreenshot.Means? ShowingMeans(SessionVM vm)
    {
        if (Config.WorkPictures != WorkPictures.Automatic || vm.Preset == PermissionPreset.Plan) return null;
        var means = FreeMeans(vm);
        return means.Screen || means.Browser || means.Device ? means : null;
    }

    /// <summary>The prompt's section on showing the work, and what it depends on (for the engine's key).</summary>
    private (string Section, string Stamp) ShowingSection(SessionVM vm, ProviderProfile profile)
    {
        if (ShowingMeans(vm) is not { } means) return ("", "");
        var acts = MayAct(vm);
        var sees = VisionOn(profile) && !WithholdsPictures(vm, profile);
        return ("\n\n" + WorkingRules.Showing(means, acts, sees), $"{means.Screen}{means.Browser}{means.Device}{means.Files}{acts}{sees}");
    }

    // MARK: One iteration

    /// <summary>A turn or a round begins. Null when the chat isn't to show its work by itself, or the run is taking a picture anyway.
    /// <paramref name="since"/>: when it carries on with work from before that nobody has seen, the time that began.</summary>
    private WorkWatch? WatchWork(SessionVM vm, int generation, string request, DateTimeOffset? since = null)
    {
        _watches.Remove(vm.Id);
        if (Config.WorkPictures != WorkPictures.Automatic || vm.Preset == PermissionPreset.Plan || !IsLive(vm.Id) || _shotRuns.ContainsKey(vm.Id))
            return null;
        // (What the chat has shown since isn't shown again.)
        DateTimeOffset? shown = since is { } from ? LastShotsAt(vm, from) : null;
        var watch = new WorkWatch(generation, request, shown ?? since ?? DateTimeOffset.UtcNow);
        _watches[vm.Id] = watch;
        return watch;
    }

    private void StopWatching(SessionVM vm, WorkWatch? watch)
    {
        if (watch is not null && _watches.TryGetValue(vm.Id, out var current) && ReferenceEquals(current, watch)) _watches.Remove(vm.Id);
    }

    /// <summary>When the chat last showed pictures of the work, since <paramref name="since"/>; null when it hasn't.</summary>
    private static DateTimeOffset? LastShotsAt(SessionVM vm, DateTimeOffset since)
    {
        for (var i = vm.Entries.Count - 1; i >= 0 && vm.Entries[i].At >= since; i--)
        {
            if (vm.Entries[i] is ShotsEntryVM shots) return shots.At;
        }
        return null;
    }

    /// <summary>The run is about to end: what it is to show, or null when there is nothing new to see, when the chat has a picture of it,
    /// or when it has no way to take one that needs no question. On the UI thread.</summary>
    private async Task<ShowWork?> WorkToShowAsync(SessionVM vm, WorkWatch watch, int generation)
    {
        // What the run streamed and captured up to its closing reply is the chat's before it is judged.
        DeliverRunEvents(vm.Id);
        if (!IsCurrentRun(vm, generation)) return null;
        var means = FreeMeans(vm);
        // (The user may have switched this off since the turn began.)
        if (Config.WorkPictures != WorkPictures.Automatic || watch.Asked || !means.Any || GivesUpOnPictures(vm, means)) return null;
        if (await JudgeAsync(vm, watch) is not { } work || !_watches.TryGetValue(vm.Id, out var current) || !ReferenceEquals(current, watch)) return null;
        if (!means.CanShow(work.Change) || CurrentCaptures(watch, work, vm).Count > 0) return null;
        watch.Asked = true;
        // (A goal whose verdict is in and that only shows its work now isn't offered for resuming after a quit: GoalRecall.Find reads the
        // verdict from the timeline.)
        var sees = ChatRoute(vm) is not { } route || VisionOn(route) && !WithholdsPictures(vm, route);
        return new ShowWork(work.Change.Reason.What, means, work.Change.Moves && means.Records, MayAct(vm), sees);
    }

    /// <summary><see cref="WorkToShowAsync"/> as the engine asks it, at the end of a run: a picture nobody asked for never fails the run.
    /// What couldn't be read or judged is nothing to show.</summary>
    private async Task<ShowWork?> WorkOwedAsync(SessionVM vm, WorkWatch watch, int generation)
    {
        try
        {
            return await WorkToShowAsync(vm, watch, generation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
                                       or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The run has ended by itself: put what it captured of the work as it is now on a card.</summary>
    private async Task ShowWorkAsync(SessionVM vm, WorkWatch watch)
    {
        if (Config.WorkPictures != WorkPictures.Automatic || await JudgeAsync(vm, watch) is not { } work || !IsLive(vm.Id)) return;
        var captures = GoalScreenshot.Kept(CurrentCaptures(watch, work, vm));
        var kept = await ReferencesAsync(captures, vm, asCaptured: false);
        if (!_watches.TryGetValue(vm.Id, out var current) || !ReferenceEquals(current, watch) || !IsCurrentRun(vm, watch.Generation) || !IsLive(vm.Id)) return;
        if (kept.Count == 0)
        {
            if (watch.Asked)
            {
                var means = FreeMeans(vm);
                var before = _missedPictures.TryGetValue(vm.Id, out var missed) && missed.Means == means ? missed.Times : 0;
                _missedPictures[vm.Id] = (means, before + 1);
            }
            return;
        }
        // (An offer from before has passed: this is the picture.)
        vm.ScreenshotOffer = null;
        AddShots(kept, captures, watch.Request, vm);
    }

    /// <summary>Put a card in the chat, and in its file.</summary>
    private void AddShots(IReadOnlyList<ShotPicture> kept, IReadOnlyList<GoalScreenshot.Capture> captures, string goal, SessionVM vm)
    {
        var shots = new WorkShots(goal, kept) { Subject = GoalScreenshot.SubjectOf(captures) };
        if (vm.Loaded) vm.AppendShots(shots, ShotResolver(vm.Id));
        Log.RecordItem(vm.Id, "shots", shots.Goal, argSummary: shots.Subject, output: shots.Stored);
        _missedPictures.Remove(vm.Id);
    }

    /// <summary>The agent was asked twice in a row and nothing came of it: it isn't asked again until a picture was taken, or the chat
    /// may use more than it could then.</summary>
    private bool GivesUpOnPictures(SessionVM vm, GoalScreenshot.Means means) =>
        _missedPictures.TryGetValue(vm.Id, out var missed) && missed.Times >= 2 && missed.Means == means;

    /// <summary>The captures that show the work as it is now: taken after its last visible change, and of the work rather than of
    /// something else the agent looked at (GoalScreenshot.Shows). A picture file counts when it was made in this iteration, and not when it
    /// is a mock-up the agent was given.</summary>
    private static List<GoalScreenshot.Capture> CurrentCaptures(WorkWatch watch, WorkDone work, SessionVM vm)
    {
        var folder = vm.WorkingFolder;
        return watch.Captures.Where(capture =>
        {
            if (capture.At < work.At || !GoalScreenshot.Shows(work.Change, capture)) return false;
            if (!capture.IsFile) return true;
            return Modified(Resolve(capture.Target, folder)) is { } written && written >= watch.Start;
        }).ToList();
    }

    // MARK: What was done

    private async Task<WorkDone?> JudgeAsync(SessionVM vm, WorkWatch watch)
    {
        var trace = WorkTraceOf(vm, watch.Request, watch.Start);
        // Nothing has happened since. (Once it was asked to show its work, what it runs is for that.)
        if (watch.Judged is { } judged && judged.Edits == trace.Edits && (watch.Asked || judged.Calls == trace.Tools.Count)) return judged.Work;
        if (trace.Edits == 0 && trace.Tools.Count == 0) return null;
        if (VisualWork.MayLeaveFiles(trace.Tools)) Search(trace, watch.Start, vm);
        WorkDone? work;
        try
        {
            work = await Task.Run(() => WorkDoneOfAsync(trace));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            work = null; // only a picture: nothing is lost without it
        }
        watch.Judged = (trace.Edits, trace.Tools.Count, work);
        return work;
    }

    /// <summary>What the chat's own records say was done in it since <paramref name="start"/>. (From the newest back, and only as far as
    /// that: a long chat isn't walked whole.)</summary>
    internal WorkTrace WorkTraceOf(SessionVM vm, string request, DateTimeOffset start)
    {
        var folder = vm.WorkingFolder;
        var trace = new WorkTrace(request, start, folder, [folder, .. vm.ExtraFolders]);
        // What was done to a file last is what counts: one it made and then deleted is nothing to look at.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset? firstEdit = null;
        for (var i = vm.EditRecords.Count - 1; i >= 0 && vm.EditRecords[i].At >= start; i--)
        {
            if (trace.Edited.Count == 300) break;
            var record = vm.EditRecords[i];
            trace.Edits++;
            firstEdit = record.At;
            var path = Resolve(record.Edit.Path, folder);
            if (!known.Add(path) || record.Edit.Operation == FileEditOperation.Deleted) continue;
            trace.Edited.Add(path);
            trace.EditedAt[path] = record.At;
        }
        trace.Edited.Reverse();
        for (var i = vm.Entries.Count - 1; i >= 0 && vm.Entries[i].At >= start; i--)
        {
            if (vm.Entries[i] is not ToolEntryVM tool) continue;
            trace.Tools.Add(tool.Name);
            if (firstEdit is not { } edited || tool.At >= edited) trace.ToolsSinceEdit.Add(tool.Name);
            if (tool.Name == "view_image" && tool.IsOk == true) trace.Viewed.Add(Resolve(tool.Preview, folder));
        }
        trace.Tools.Reverse();
        trace.ToolsSinceEdit.Reverse();
        trace.Viewed.Reverse();
        return trace;
    }

    /// <summary>Have the chat's folder searched too, for what was written there since <paramref name="date"/>.</summary>
    private void Search(WorkTrace trace, DateTimeOffset date, SessionVM vm)
    {
        trace.SearchingSince = date;
        foreach (var other in Sessions.Where(s => !ReferenceEquals(s, vm)))
        {
            var folder = other.WorkingFolder;
            for (var i = other.EditRecords.Count - 1; i >= 0 && other.EditRecords[i].At >= date; i--)
                trace.Others.Add(Resolve(other.EditRecords[i].Edit.Path, folder));
        }
    }

    /// <summary>The files a stretch of work left (see GoalResults). Reads the disk.</summary>
    internal static async Task<IReadOnlyList<string>> ResultsOfAsync(WorkTrace trace)
    {
        IReadOnlyList<string> made = [];
        if (trace.SearchingSince is { } date)
        {
            // (More than are needed: a git pull can bring in hundreds, which would crowd out the one the agent drew.)
            var found = VisualWork.Made(date, trace.Base, 500).Where(p => !trace.Others.Contains(p)).ToList();
            var own = await GitWritten.StripAsync(found, trace.Base, date);
            made = own.TakeLast(50).ToList();
        }
        return GoalResults(trace.Edited, trace.Viewed, made, trace.Start);
    }

    /// <summary>What a stretch of work changed that a person can see. Reads the disk.</summary>
    internal static async Task<WorkDone?> WorkDoneOfAsync(WorkTrace trace)
    {
        var files = await ResultsOfAsync(trace);
        if (VisualWork.ChangeOf(trace.Request, files, trace.ToolsSinceEdit, trace.Roots, StartOfFile) is not { } change) return null;
        var last = trace.Start;
        foreach (var path in change.Sources)
        {
            if (trace.EditedAt.TryGetValue(path, out var at) && at > last) last = at;
            if (Modified(path) is { } written && written > last) last = written;
        }
        return new WorkDone(change, last);
    }

    internal static DateTimeOffset? Modified(string path)
    {
        try
        {
            return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // MARK: Keeping the captures

    /// <summary>The captures as a card of the chat keeps them, in order: a picture is written to disk now, a clip is there already (it is
    /// put with the cards, under a second name). What couldn't be written is left out. <paramref name="asCaptured"/>: at full size;
    /// otherwise a large picture is kept no larger than the popup needs it (2000 pixels on the long side).</summary>
    private async Task<List<ShotPicture>> ReferencesAsync(IReadOnlyList<GoalScreenshot.Capture> captures, SessionVM vm, bool asCaptured)
    {
        if (captures.Count == 0) return [];
        var files = WorkFiles;
        var store = AttachmentStoreFor(vm.Id);
        var chat = vm.Id;
        return await Task.Run(() =>
        {
            var kept = new List<ShotPicture>();
            foreach (var capture in captures)
            {
                try
                {
                    if (capture.Clip is { } clip)
                    {
                        if (files.PutOnCard(clip.Path, chat) is { } onCard) kept.Add(new ShotPicture(clip.Name, onCard) { Kind = ShotPicture.ClipKind });
                    }
                    else
                    {
                        var picture = asCaptured ? capture.Picture : ForCard(capture.Picture);
                        kept.Add(new ShotPicture(picture.Name, store.SaveImage(picture)));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
                                               or InvalidOperationException or FormatException or OverflowException
                                               or System.Runtime.InteropServices.COMException)
                {
                    // Left out: the disk refused it, or the picture couldn't be made smaller (one WPF can't decode).
                }
            }
            return kept;
        });
    }

    /// <summary>A picture as a card keeps it that the chat puts there by itself, after every turn: sharp in the popup, and a tenth of what
    /// the capture of a large screen takes. A small one stays as it is, and so does a GIF, which plays.</summary>
    internal static MessageAttachment ForCard(MessageAttachment picture)
    {
        var data = picture.Data;
        if (data.Length <= 1_000_000 || data is [0x47, 0x49, 0x46, ..]) return picture;
        if (ImageTools.Load(data) is not { } image) return picture;
        var longest = Math.Max(image.PixelWidth, image.PixelHeight);
        System.Windows.Media.Imaging.BitmapSource scaled = longest <= 2_000 ? image : new System.Windows.Media.Imaging.TransformedBitmap(image,
            new System.Windows.Media.ScaleTransform(2_000.0 / longest, 2_000.0 / longest));
        // What is see-through (the corners of a window) becomes white: a JPEG would make it black. (Plain pixels: no visual tree, so any
        // thread may do it.)
        var bgra = new System.Windows.Media.Imaging.FormatConvertedBitmap(scaled, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int width = bgra.PixelWidth, height = bgra.PixelHeight;
        var pixels = new byte[width * height * 4];
        bgra.CopyPixels(pixels, width * 4, 0);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3];
            if (alpha == 255) continue;
            for (var c = 0; c < 3; c++) pixels[i + c] = (byte)((pixels[i + c] * alpha + 255 * (255 - alpha)) / 255);
            pixels[i + 3] = 255;
        }
        var flat = System.Windows.Media.Imaging.BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, pixels, width * 4);
        var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(new System.Windows.Media.Imaging.FormatConvertedBitmap(flat, System.Windows.Media.PixelFormats.Bgr24, null, 0)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var smaller = stream.ToArray();
        return smaller.Length < data.Length ? new MessageAttachment(AttachmentKind.Image, Path.ChangeExtension(picture.Name, ".jpg"), smaller) : picture;
    }

    /// <summary>Keep what the capturing run recorded (Apply hands every tool's clips here). They are on disk already.</summary>
    private void CollectClips(SessionVM vm, string toolId, IReadOnlyList<RecordedClip> clips)
    {
        if (Capturing(vm) is not { } run || clips.Count == 0) return;
        if (vm.Entries.LastOrDefault(e => e.Id == toolId) is not ToolEntryVM tool) return;
        run.Captures.Add(GoalScreenshot.Capture.OfClip(tool.Name, tool.Preview, clips[^1]));
        run.Captures = GoalScreenshot.Newest(run.Captures, 3 * GoalScreenshot.Limit).ToList();
    }

    /// <summary>The run going on in the chat, when what it captures is to be shown: it was asked for a picture, or the chat shows its work
    /// by itself.</summary>
    private CapturingRun? Capturing(SessionVM vm)
    {
        if (_shotRuns.TryGetValue(vm.Id, out var shot) && shot.Generation == vm.RunGeneration) return shot;
        if (_watches.TryGetValue(vm.Id, out var watch) && watch.Generation == vm.RunGeneration) return watch;
        return null;
    }

    /// <summary>A tool made clips: on its card, among the run's captures, and the oldest takes cleared out past 2 GB.</summary>
    private void ClipsArrived(SessionVM vm, EngineEvent.ToolClips clips)
    {
        CollectClips(vm, clips.Id, clips.Clips);
        vm.AttachClips(clips.Id, clips.Clips);
        var files = WorkFiles;
        _ = Task.Run(() => files.TrimTakes());
    }

    /// <summary>What this chat has been allowed to do with the computer (tests grant it as the user would).</summary>
    internal ComputerGrants GrantsFor(string id)
    {
        if (!_grants.TryGetValue(id, out var grants)) _grants[id] = grants = new ComputerGrants();
        return grants;
    }

    /// <summary>Whether the chat's turn is being watched to show its work, and how often in a row it didn't (tests).</summary>
    internal bool IsWatching(string id) => _watches.ContainsKey(id);
    internal int MissedPictures(string id) => _missedPictures.TryGetValue(id, out var missed) ? missed.Times : 0;

    /// <summary>A deleted chat leaves none of this behind. (Its pictures and clips go with its folder.)</summary>
    private void ForgetWorkPictures(string id)
    {
        _watches.Remove(id);
        _missedPictures.Remove(id);
    }
}
