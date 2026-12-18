namespace Vision.Core.Tests;

/// <summary>Ported from ChatResponsivenessTests.swift (testSkillListsAreSharedPerProjectAndRevision): the "/" hints and the empty
/// chat's openers share skill lists per project and revision, read off the UI thread.</summary>
public sealed class SkillListCacheTests
{
    [Fact]
    public async Task SkillListsAreSharedPerProjectAndRevision()
    {
        using var fixture = new SkillFixture();
        fixture.Skill(".agents/skills/deploy", "deploy", "Ship it");
        var now = DateTimeOffset.FromUnixTimeSeconds(1_797_000_000);
        var cache = new SkillListCache(() => now);

        Assert.Null(cache.Cached(fixture.Project, 9_999, SkillSources.All));
        var loaded = await cache.LoadAsync(fixture.Project, 9_999, SkillSources.All, fixture.Locations);
        Assert.Contains(loaded, s => s.Name == "deploy");
        Assert.Same(loaded, cache.Cached(fixture.Project, 9_999, SkillSources.All));
        // The same folder written another way is the same project.
        Assert.Same(loaded, cache.Cached(fixture.Project + Path.DirectorySeparatorChar, 9_999, SkillSources.All));
        Assert.Null(cache.Cached(fixture.Project, 10_000, SkillSources.All));
        Assert.Null(cache.Cached(fixture.Project, 9_999, SkillSources.Agents));
        // Skills added on disk outside the app don't move the revision: a list that old is read again.
        Assert.Null(cache.Cached(fixture.Project, 9_999, SkillSources.All, now + SkillListCache.Lifetime + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task AnotherProjectWithTheSameRevisionReadsItsOwnSkills()
    {
        using var fixture = new SkillFixture();
        var other = Path.Combine(fixture.Base, "other");
        Directory.CreateDirectory(other);
        fixture.Skill(".agents/skills/deploy", "deploy", "Ship it");
        fixture.Skill(".agents/skills/report", "report", "Write the weekly report", root: other);
        var cache = new SkillListCache();

        var mine = await cache.LoadAsync(fixture.Project, 7, SkillSources.All, fixture.Locations);
        Assert.Null(cache.Cached(other, 7, SkillSources.All)); // not the first project's list
        var theirs = await cache.LoadAsync(other, 7, SkillSources.All, fixture.Locations);
        Assert.Contains(mine, s => s.Name == "deploy");
        Assert.DoesNotContain(mine, s => s.Name == "report");
        Assert.Contains(theirs, s => s.Name == "report");
        Assert.DoesNotContain(theirs, s => s.Name == "deploy");
    }

    [Fact]
    public async Task ANewRevisionLetsTheOlderListsGo()
    {
        using var fixture = new SkillFixture();
        var cache = new SkillListCache();
        await cache.LoadAsync(fixture.Project, 1, SkillSources.All, fixture.Locations);
        await cache.LoadAsync(null, 1, SkillSources.All, fixture.Locations);
        Assert.NotNull(cache.Cached(null, 1, SkillSources.All));
        await cache.LoadAsync(fixture.Project, 2, SkillSources.All, fixture.Locations);
        Assert.Null(cache.Cached(fixture.Project, 1, SkillSources.All));
        Assert.Null(cache.Cached(null, 1, SkillSources.All));
        Assert.NotNull(cache.Cached(fixture.Project, 2, SkillSources.All));
    }

    [Fact]
    public async Task CallersAskingTogetherShareOneRead()
    {
        using var fixture = new SkillFixture();
        fixture.Skill(".agents/skills/deploy", "deploy", "Ship it");
        var cache = new SkillListCache();
        var first = cache.LoadAsync(fixture.Project, 3, SkillSources.All, fixture.Locations);
        var second = cache.LoadAsync(fixture.Project, 3, SkillSources.All, fixture.Locations);
        Assert.Same(await first, await second);
    }
}
