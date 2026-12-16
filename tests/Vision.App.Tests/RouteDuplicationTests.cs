using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Settings › AI Models › Duplicate: the copy sits below the original with its own Credential Manager entry, and the
/// original is left exactly as it was. (The same cases as RouteDuplicationTests.swift in Vision for macOS.)</summary>
public sealed class RouteDuplicationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-duplicate-{Guid.NewGuid():N}");
    /// <summary>Route names unique to this run, so the real Credential Manager entries never meet another test's.</summary>
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private readonly List<AppConfig> _configs = [];

    public RouteDuplicationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Every key a test wrote, under any name it used.
        foreach (var config in _configs)
            foreach (var route in config.Providers.ToList())
                try { SecretStore.Delete(SecretStore.ProviderTarget(route.RouteId)); } catch (Exception) { }
        foreach (var name in new[] { "DigitalOcean", "Spark" })
            foreach (var suffix in new[] { "", " copy", " copy 2" })
                foreach (var model in new[] { "glm-5.3", "kimi-k3" })
                    try { SecretStore.Delete(SecretStore.ProviderTarget($"{Name(name)}{suffix}|{model}")); } catch (Exception) { }
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string Name(string name) => $"{name} {_tag}";

    private ProviderProfile Route(string name, string model = "glm-5.3", bool backup = false) =>
        new(ProviderKind.OpenAICompat, Name(name), "https://inference.do-ai.run/v1", model) { Backup = backup ? true : null };

    private AppConfig Config(params ProviderProfile[] routes)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        _configs.Add(config);
        if (routes.Length > 0) config.Activate(routes[0]);
        foreach (var route in routes.Skip(1)) config.Store(route);
        return config;
    }

    [Fact]
    public void TheCopyGoesBelowTheOriginalWithTheKeyCopied()
    {
        var c = Config(Route("DigitalOcean", backup: true), Route("Spark"));
        var original = c.Providers[0];
        c.SetApiKey("sk-do-secret", original);
        var copy = c.DuplicateRoute(original);
        Assert.NotNull(copy);
        Assert.Equal([Name("DigitalOcean"), Name("DigitalOcean") + " copy", Name("Spark")], c.Providers.Select(p => p.Name));
        Assert.Equal("sk-do-secret", c.ApiKey(copy!));
        Assert.Equal("sk-do-secret", c.ApiKey(original));
        Assert.Equal(original.RouteId, c.ActiveRoute); // the primary stays the primary
        Assert.True(c.Providers[0].IsBackup); // the original keeps its roles
        Assert.False(c.Providers[1].IsBackup); // the copy has none
        Assert.True(c.Providers[1].IsEnabled);
        Assert.Equal(3, c.Providers.Select(p => p.RouteId).Distinct().Count());
    }

    [Fact]
    public void TheKeysAreSeparateEntries()
    {
        var c = Config(Route("DigitalOcean"));
        var original = c.Providers[0];
        c.SetApiKey("sk-do-secret", original);
        var copy = c.DuplicateRoute(original)!;
        Assert.Equal("sk-do-secret", SecretStore.Read(SecretStore.ProviderTarget(copy.RouteId)));
        // Removing the copy (as Remove does) leaves the original's key alone…
        c.RemoveProvider(copy);
        SecretStore.Delete(SecretStore.ProviderTarget(copy.RouteId));
        Assert.Equal("sk-do-secret", SecretStore.Read(SecretStore.ProviderTarget(original.RouteId)));
        // …and a new key on a copy never reaches the original.
        var again = c.DuplicateRoute(original)!;
        c.SetApiKey("sk-do-other", again);
        Assert.Equal("sk-do-secret", SecretStore.Read(SecretStore.ProviderTarget(original.RouteId)));
    }

    [Fact]
    public void NoKeyMeansNoKeyEvenIfARemovedRouteLeftOne()
    {
        var c = Config(Route("Spark"));
        // A key a route called "Spark … copy" left behind.
        SecretStore.Write(SecretStore.ProviderTarget($"{Name("Spark")} copy|glm-5.3"), "stale");
        var copy = c.DuplicateRoute(c.Providers[0])!;
        Assert.Equal("", c.ApiKey(copy));
        Assert.Null(SecretStore.Read(SecretStore.ProviderTarget(copy.RouteId)));
    }

    [Fact]
    public void ARouteNotInTheListIsNotDuplicated()
    {
        var c = Config(Route("Spark"));
        Assert.Null(c.DuplicateRoute(Route("Elsewhere")));
        Assert.Single(c.Providers);
    }

    [Fact]
    public void TheCopySurvivesARestart()
    {
        var c = Config(Route("DigitalOcean"));
        c.SetApiKey("sk-do-secret", c.Providers[0]);
        var copy = c.DuplicateRoute(c.Providers[0])!;
        var reloaded = new AppConfig(Path.Combine(_dir, "settings.json"));
        Assert.Equal([Name("DigitalOcean"), Name("DigitalOcean") + " copy"], reloaded.Providers.Select(p => p.Name));
        Assert.Equal("sk-do-secret", reloaded.ApiKey(copy));
    }
}
