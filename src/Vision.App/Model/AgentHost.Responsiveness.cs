using System.Collections.Specialized;
using System.IO;
using System.Text.Json;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The shell keeps up while several chats work (Vision for macOS 0.22/0.23)
//
// - The sidebar's steady order: every chat carries its place in the list (SessionVM.ListOrder), kept here as the list changes;
//   the sidebar sorts working chats first, then by that place. The list itself is re-sorted newest first when a turn ends, and
//   a re-sort that changes nothing tells no one.
// - Projects are cached: instructions, skills and plugins read once per project folder (and skill sources). A project seen
//   before comes back at once and is read again off the UI thread; a change applies when it has been read. Engines are made
//   again only when what they were built from changed — a chat's own project instructions are its own whichever project is
//   open, so hopping between projects alone rebuilds nothing. A re-read that finds the project changed after another project
//   was opened still drops the engines (they carry the stale copy). AppTransport.adoptProject, 8c01cf2.
// - Deleting the chat on screen opens the next chat of the same kind the way a click opens it (its timeline loads), as
//   archiving does.

public sealed partial class AgentHost
{
    // MARK: The sidebar's order

    private void InitResponsiveness() => Sessions.CollectionChanged += KeepListOrder;

    /// <summary>Number the chats from where the list changed: an append numbers one, an insert at the top all of them, a removal
    /// the rows after it (left as they were, the last row's number would come back with the next chat appended, and two rows
    /// sharing a number may sort either way), a move the rows between its two places.</summary>
    private void KeepListOrder(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var from = e.Action switch
        {
            NotifyCollectionChangedAction.Add => e.NewStartingIndex,
            NotifyCollectionChangedAction.Move => Math.Min(e.OldStartingIndex, e.NewStartingIndex),
            NotifyCollectionChangedAction.Replace => e.NewStartingIndex,
            NotifyCollectionChangedAction.Remove => e.OldStartingIndex,
            _ => 0,
        };
        if (from < 0) return;
        var to = e.Action == NotifyCollectionChangedAction.Move ? Math.Max(e.OldStartingIndex, e.NewStartingIndex) : Sessions.Count - 1;
        for (var i = Math.Max(0, from); i <= to && i < Sessions.Count; i++) Sessions[i].ListOrder = i;
    }

    // MARK: Projects, cached

    /// <summary>A project as read from disk: its instructions and skills, its plugins, and a fingerprint of all of it (worked
    /// out where it was read, so comparing two reads costs a string compare on the UI thread).</summary>
    private sealed record LoadedProject(ProjectContext Context, IReadOnlyList<PluginManifest> Plugins, IReadOnlyList<string> Errors,
                                        string Fingerprint);

    /// <summary>Projects read before, by folder and skill sources.</summary>
    private readonly Dictionary<string, LoadedProject> _loadedProjects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bumped by every adoption: a background re-read applies only if no other project was adopted since.</summary>
    private int _adoptionGeneration;

    /// <summary>The background re-read of a project seen before (tests wait for it).</summary>
    internal Task ProjectRecheck { get; private set; } = Task.CompletedTask;

    private string LoadedProjectKey(string path) => $"{Path.GetFullPath(path).TrimEnd('\\', '/')}|{(int)Config.SkillSources}";

    private static LoadedProject ReadProject(string path, SkillLocations locations, SkillSources sources)
    {
        var context = ProjectContext.Load(path, locations, sources);
        var (plugins, errors) = PluginLoader.Load(path);
        var fingerprint = JsonSerializer.Serialize(new
        {
            context.Root,
            Instructions = context.Instructions.Select(i => new { i.Path, i.Label, i.Text }),
            context.Skills,
            Plugins = plugins,
            Errors = errors,
        });
        return new LoadedProject(context, plugins, errors, fingerprint);
    }

    /// <summary>Adopt a project folder. <paramref name="fresh"/>: read its files again now (Reload Context, a skill or plugin
    /// changed), and make every engine again.</summary>
    public void AdoptProject(string? path, bool fresh)
    {
        var generation = ++_adoptionGeneration;
        if (path is null)
        {
            ProjectContext = null;
            Plugins = [];
            PluginErrors = [];
            return;
        }
        var key = LoadedProjectKey(path);
        var locations = SkillLocations;
        var sources = Config.SkillSources;
        if (!fresh && _loadedProjects.TryGetValue(key, out var cached))
        {
            ApplyProject(cached, changed: false);
            // Checked again off the UI thread; a change (an instruction file edited) applies when it has been read.
            ProjectRecheck = RecheckProjectAsync(path, key, cached, generation, locations, sources);
            return;
        }
        var loaded = ReadProject(path, locations, sources);
        _loadedProjects[key] = loaded;
        ApplyProject(loaded, changed: fresh);
    }

    private async Task RecheckProjectAsync(string path, string key, LoadedProject cached, int generation, SkillLocations locations,
                                           SkillSources sources)
    {
        LoadedProject loaded;
        try
        {
            loaded = await Task.Run(() => ReadProject(path, locations, sources)).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"project {path} couldn't be read again: {error.GetType().Name}");
            return;
        }
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_loadedProjects.GetValueOrDefault(key)?.Fingerprint != loaded.Fingerprint) _loadedProjects[key] = loaded;
                if (loaded.Fingerprint == cached.Fingerprint) return;
                if (generation == _adoptionGeneration)
                {
                    ApplyProject(loaded, changed: true);
                }
                else
                {
                    // Another project was opened meanwhile, so this one isn't applied; but engines built while the stale copy
                    // was current still carry it, and the next adoption finds the fresh copy cached (the same, so no rebuild
                    // then). They are made again now.
                    _engines.Clear();
                    _systemPrompts.Clear();
                }
            });
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    /// <summary>Make <paramref name="loaded"/> the open project's. Engines are made again only when what they were built from
    /// changed: the open project's plugin tools go into every project chat's engine, but a chat's own instructions are its own.</summary>
    private void ApplyProject(LoadedProject loaded, bool changed)
    {
        var samePlugins = SamePlugins(Plugins, loaded.Plugins);
        var rebuild = changed || !samePlugins;
        ProjectContext = loaded.Context;
        if (!samePlugins) Plugins = loaded.Plugins;
        if (!PluginErrors.SequenceEqual(loaded.Errors, StringComparer.Ordinal)) PluginErrors = loaded.Errors;
        if (!rebuild) return;
        // Sessions pick the new context up on their next turn.
        _engines.Clear();
        _systemPrompts.Clear();
    }

    private static bool SamePlugins(IReadOnlyList<PluginManifest> a, IReadOnlyList<PluginManifest> b) =>
        ReferenceEquals(a, b) || (a.Count == b.Count && JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b));

    /// <summary>Forget every project read so far (a restore brought other files in): the next adoption reads them again.</summary>
    internal void ForgetLoadedProjects() => _loadedProjects.Clear();

    // MARK: The chat on screen was deleted

    /// <summary>Raised when the chat on screen was deleted: its id, and the chat opened in its place (null when none was left).</summary>
    public event Action<string, string?>? ChatDeleted;

    /// <summary>The chat on screen was deleted: the next chat of the same kind opens the way a click opens it — its timeline read
    /// (a long one off the UI thread) and counted among the chats opened lately.</summary>
    private void OpenNextAfterDeleting(string id, bool wasAgent)
    {
        var next = Sessions.FirstOrDefault(s => s.IsAgent == wasAgent)?.Id;
        SelectedId = next;
        if (Selected is { } opened)
        {
            HydrateAsync(opened);
            NoteOpened(opened);
            RememberOpened(opened);
        }
        ChatDeleted?.Invoke(id, next);
    }
}
