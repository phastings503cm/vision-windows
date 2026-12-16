using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Settings › AI Models › Duplicate: the copy sits below the original with its own Credential Manager entry, and the
/// original is left exactly as it was. (The same cases as RouteDuplicationTests.swift in Vision for macOS.) Then the editor's
/// Save, which is where a copy goes next: it keeps a route in its place and never overwrites another one. Keys are kept in
/// memory (never the real Credential Manager), which is process-wide, so these run with the other secret-store tests.</summary>
[Collection(GuardianSerial.Name)]
public sealed class RouteDuplicationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-duplicate-{Guid.NewGuid():N}");
    private readonly bool _memoryOnly = SecretStore.UseMemoryOnly;
    /// <summary>Route names unique to this run, so its entries in the shared in-memory store never meet another test's.</summary>
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private readonly List<AppConfig> _configs = [];

    public RouteDuplicationTests()
    {
        Directory.CreateDirectory(_dir);
        SecretStore.UseMemoryOnly = true;
    }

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
        SecretStore.UseMemoryOnly = _memoryOnly;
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

    private ProviderProfile Route(string name, string model = "glm-5.3", bool backup = false, bool subagent = false) =>
        new(ProviderKind.OpenAICompat, Name(name), "https://inference.do-ai.run/v1", model) { Backup = backup ? true : null, SubagentWorker = subagent };

    private AppConfig Config(params ProviderProfile[] routes)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        _configs.Add(config);
        // A new settings file starts with the preset routes (Ollama, LM Studio …): these tests list only their own.
        config.Providers.Clear();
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

    // MARK: - Saving the copy from the editor

    [Fact]
    public void ChangingTheCopysModelKeepsItBelowTheOriginal()
    {
        var c = Config(Route("DigitalOcean"), Route("Spark"));
        c.SetApiKey("sk-do-secret", c.Providers[0]);
        var copy = c.DuplicateRoute(c.Providers[0])!;
        Assert.Null(c.SaveEditedRoute(copy, copy with { Model = "kimi-k3" }, "sk-do-secret"));
        Assert.Equal([Name("DigitalOcean"), Name("DigitalOcean") + " copy", Name("Spark")], c.Providers.Select(p => p.Name));
        Assert.Equal("kimi-k3", c.Providers[1].Model);
        Assert.Equal("sk-do-secret", c.ApiKey(c.Providers[1]));
        // The key moved with the copy's new id; nothing is left under the old one.
        Assert.Null(SecretStore.Read(SecretStore.ProviderTarget(copy.RouteId)));
        Assert.Equal(c.Providers[0].RouteId, c.ActiveRoute);
    }

    [Fact]
    public void RenamingTheCopyToTheOriginalIsRefused()
    {
        var c = Config(Route("DigitalOcean"), Route("Spark", subagent: true));
        var original = c.Providers[1];
        c.SetApiKey("sk-spark", original);
        var copy = c.DuplicateRoute(original)!;
        c.SetApiKey("sk-copy", copy);
        var order = c.Providers.Select(p => p.RouteId).ToList();
        var refused = c.SaveEditedRoute(copy, copy with { Name = original.Name, ReasoningEffort = "high" }, "sk-copy");
        Assert.Equal($"“{original.Name}” already serves glm-5.3. Give this route a different name (for example “{original.Name} 2”).", refused);
        // Nothing changed: the original keeps its role, its settings and its key, and the copy is still there.
        Assert.Equal(order, c.Providers.Select(p => p.RouteId));
        Assert.True(c.Providers[1].SubagentWorker);
        Assert.Null(c.Providers[1].ReasoningEffort);
        Assert.Equal("sk-spark", c.ApiKey(c.Providers[1]));
        Assert.Equal("sk-copy", c.ApiKey(c.Providers[2]));
    }

    [Fact]
    public void ANewRouteNeverOverwritesOneWithTheSameNameAndModel()
    {
        var c = Config(Route("Spark", subagent: true));
        var fresh = new ProviderProfile(ProviderKind.OpenAICompat, "New server", "http://127.0.0.1:8000/v1", "");
        Assert.NotNull(c.SaveEditedRoute(fresh, Route("Spark"), ""));
        Assert.Single(c.Providers);
        Assert.True(c.Providers[0].SubagentWorker);
        // A name of its own is saved, and becomes the primary.
        Assert.Null(c.SaveEditedRoute(fresh, Route("Spark 2"), "sk-new"));
        Assert.Equal([Name("Spark"), Name("Spark 2")], c.Providers.Select(p => p.Name));
        Assert.Equal(c.Providers[1].RouteId, c.ActiveRoute);
        Assert.Equal("sk-new", c.ApiKey(c.Providers[1]));
    }

    [Fact]
    public void RenamingThePrimaryKeepsItThePrimaryInItsPlace()
    {
        var c = Config(Route("DigitalOcean"), Route("Spark"));
        var primary = c.Providers[0];
        Assert.Null(c.SaveEditedRoute(primary, primary with { Name = Name("Gradient") }, ""));
        Assert.Equal([Name("Gradient"), Name("Spark")], c.Providers.Select(p => p.Name));
        Assert.Equal(c.Providers[0].RouteId, c.ActiveRoute);
    }
}
