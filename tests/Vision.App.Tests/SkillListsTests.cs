using System.Collections.Specialized;
using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from ChatResponsivenessTests.swift (testSkillListsAreSharedPerProjectAndRevision) and the Skills review
/// (3266bab): skill lists are read off the UI thread once per project and revision, fresh again after 30 s, and the drafts list
/// is replaced only when it changed.</summary>
public sealed class SkillListsTests : RunControlHarness
{
    private static Skill Named(string name) => new() { Path = $@"C:\skills\{name}\SKILL.md", Name = name, Description = name };

    private static (SkillListCache Cache, List<string?> Asked) Counting(Func<string?, IReadOnlyList<Skill>>? read = null)
    {
        var asked = new List<string?>();
        var cache = new SkillListCache((project, _) =>
        {
            lock (asked) asked.Add(project);
            return read?.Invoke(project) ?? [Named(project is null ? "none" : Path.GetFileName(project))];
        });
        return (cache, asked);
    }

    [Fact]
    public async Task SkillListsAreSharedPerProjectAndRevision()
    {
        var (cache, asked) = Counting();
        Assert.Null(cache.Cached(null, 9_999, SkillSources.All));
        var loaded = await cache.GetAsync(null, 9_999, SkillSources.All);
        Assert.Same(loaded, cache.Cached(null, 9_999, SkillSources.All));
        Assert.Null(cache.Cached(null, 10_000, SkillSources.All));
        Assert.Null(cache.Cached(null, 9_999, SkillSources.Agents)); // other sources, another list

        Assert.Same(loaded, await cache.GetAsync(null, 9_999, SkillSources.All));
        Assert.Single(asked); // read once
    }

    [Fact]
    public async Task AListThirtySecondsOldIsReadAgain()
    {
        var (cache, asked) = Counting();
        var now = DateTimeOffset.UtcNow;
        cache.Clock = () => now;
        await cache.GetAsync(@"C:\code\app", 1, SkillSources.All);
        now += SkillListCache.Lifetime - TimeSpan.FromSeconds(1);
        Assert.NotNull(cache.Cached(@"C:\code\app", 1, SkillSources.All));
        now += TimeSpan.FromSeconds(2);
        // Skills added on disk outside the app don't move the revision: a list this old is read again.
        Assert.Null(cache.Cached(@"C:\code\app", 1, SkillSources.All));
        await cache.GetAsync(@"C:\code\app", 1, SkillSources.All);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task ARevisionBumpReadsAgainAndDropsTheOlderLists()
    {
        var (cache, asked) = Counting();
        await cache.GetAsync(@"C:\code\one", 1, SkillSources.All);
        await cache.GetAsync(@"C:\code\two", 1, SkillSources.All);
        await cache.GetAsync(@"C:\code\one", 2, SkillSources.All);
        Assert.Equal(3, asked.Count);
        Assert.Null(cache.Cached(@"C:\code\two", 1, SkillSources.All)); // stale for good
        Assert.NotNull(cache.Cached(@"C:\code\one", 2, SkillSources.All));
    }

    [Fact]
    public async Task EachProjectHasItsOwnListWhateverItsSpelling()
    {
        var (cache, asked) = Counting();
        var one = await cache.GetAsync(@"C:\code\one", 1, SkillSources.All);
        var two = await cache.GetAsync(@"C:\code\two", 1, SkillSources.All);
        Assert.NotEqual(one[0].Name, two[0].Name);
        Assert.Same(one, cache.Cached(@"c:\CODE\one\", 1, SkillSources.All));
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task AskingWhileAReadIsUnderWayJoinsIt()
    {
        var gate = new ManualResetEventSlim();
        var (cache, asked) = Counting(_ =>
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            return [Named("slow")];
        });
        var first = cache.GetAsync(null, 1, SkillSources.All);
        var second = cache.GetAsync(null, 1, SkillSources.All);
        Assert.False(first.IsCompleted); // the caller doesn't wait on the disk
        gate.Set();
        Assert.Same(await first, await second);
        Assert.Single(asked);
    }

    [Fact]
    public async Task FreshReadsTheDiskWhateverIsCached()
    {
        var (cache, asked) = Counting();
        await cache.GetAsync(null, 1, SkillSources.All);
        await cache.GetAsync(null, 1, SkillSources.All, fresh: true);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public void TheHostsListIsTheCatalogsReadOffTheUiThread() => Run(async host =>
    {
        var project = Project();
        var skill = Path.Combine(project, ".vision", "skills", "deploy");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: deploy\ndescription: Ship it\n---\nSteps");
        var vm = host.NewSession(project);
        var uiThread = Environment.CurrentManagedThreadId;

        Assert.Null(host.CachedSkills(vm));
        var read = await host.SkillsAsync(vm);
        Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
        Assert.Equal(host.Skills(vm).Select(s => s.Id), read.Select(s => s.Id));
        Assert.Same(read, host.CachedSkills(vm));

        host.RefreshDrafts(); // moves the revision
        Assert.Null(host.CachedSkills(vm));
    });

    [Fact]
    public void RefreshingAnUnchangedDraftsListTellsNoOne() => Run(host =>
    {
        var changes = 0;
        NotifyCollectionChangedEventHandler count = (_, _) => changes++;
        host.PendingDrafts.CollectionChanged += count;
        var revision = host.SkillsRevision;
        host.RefreshDrafts();
        host.RefreshDrafts();
        Assert.Equal(0, changes);
        Assert.Equal(revision + 2, host.SkillsRevision); // the revision still moves: skills may have changed on disk
        host.PendingDrafts.CollectionChanged -= count;
        return Task.CompletedTask;
    });

    [Fact]
    public void DraftListsCompareByTheirDrafts()
    {
        SkillDraft Draft(string name) => new() { Directory = $@"C:\drafts\{name}", Name = name, Description = "d", Source = "agent" };
        Assert.True(AgentHost.SameDrafts([Draft("a"), Draft("b")], [Draft("a"), Draft("b")]));
        Assert.False(AgentHost.SameDrafts([Draft("a")], [Draft("a"), Draft("b")]));
        Assert.False(AgentHost.SameDrafts([Draft("b"), Draft("a")], [Draft("a"), Draft("b")]));
    }
}
