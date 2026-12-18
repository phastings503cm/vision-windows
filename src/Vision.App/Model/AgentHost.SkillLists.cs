using Vision.Core;

namespace Vision.App.Model;

// MARK: - Skill lists read off the UI thread, and the drafts list replaced only when it changed
//
// The "/" list, an empty chat's openers, the composer's Skills popup and Settings › Skills read the skill catalog through one
// cache (SkillListCache): per project, skills revision and skill sources, good for 30 s, read off the UI thread. Opening any of
// them no longer walks every skill folder on disk on the UI thread. (Vision for macOS 0.22: 19efd83, 3266bab.)

public sealed partial class AgentHost
{
    private SkillListCache? _skillLists;

    /// <summary>The skill lists chats see, cached (see <see cref="SkillListCache"/>).</summary>
    public SkillListCache SkillLists
    {
        get
        {
            if (_skillLists is not null) return _skillLists;
            var locations = SkillLocations;
            return _skillLists = new SkillListCache((project, sources) => SkillCatalog.LoadAll(project, locations, sources));
        }
    }

    /// <summary>The folder a chat's skills are read from: its project, or (no chat) the open project.</summary>
    private string? SkillRoot(SessionVM? vm) => vm is null ? ProjectContext?.Root : vm.WorkspacePath;

    /// <summary>Every skill visible from a chat's project (shadowed ones included), read off the UI thread unless a list from the
    /// last 30 s of this skills revision is cached. <paramref name="fresh"/>: read the disk again whatever is cached.</summary>
    public Task<IReadOnlyList<Skill>> SkillsAsync(SessionVM? vm, bool fresh = false) =>
        SkillLists.GetAsync(SkillRoot(vm), SkillsRevision, Config.SkillSources, fresh);

    /// <summary>The chat's skills when a good list is cached; null when it must be read (<see cref="SkillsAsync"/>).</summary>
    public IReadOnlyList<Skill>? CachedSkills(SessionVM? vm) => SkillLists.Cached(SkillRoot(vm), SkillsRevision, Config.SkillSources);

    /// <summary>Whether two draft lists hold the same drafts, in the same order.</summary>
    internal static bool SameDrafts(IReadOnlyList<SkillDraft> a, IReadOnlyList<SkillDraft> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First == pair.Second);
}
