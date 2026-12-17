using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Settings › AI Models › Duplicate: the copy sits below the original with its own Credential Manager entry, and the
/// original is left exactly as it was. Secrets stay in memory (never the real Credential Manager); settings go to a temporary
/// folder. The same cases as RouteDuplicationTests.swift in Vision for macOS.</summary>
[Collection(GuardianSerial.Name)]
public sealed class RouteDuplicationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-duplicate-{Guid.NewGuid():N}");
    private readonly bool _memoryOnly = SecretStore.UseMemoryOnly;
    /// <summary>Route names of their own, so no entry another test left in the shared memory store can match.</summary>
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    public RouteDuplicationTests()
    {
        Directory.CreateDirectory(_dir);
        SecretStore.UseMemoryOnly = true;
    }

    public void Dispose()
    {
        SecretStore.UseMemoryOnly = _memoryOnly;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private ProviderProfile Route(string name, string model = "glm-5.3", bool backup = false) =>
        new(ProviderKind.OpenAICompat, $"{name} {_tag}", "https://inference.do-ai.run/v1", model) { Backup = backup ? true : null };

    /// <summary>Settings holding just <paramref name="routes"/>, the first the primary.</summary>
    private AppConfig Config(params ProviderProfile[] routes)
    {
        var config = new AppConfig(SettingsPath);
        config.Providers.Clear();
        foreach (var route in routes) config.Store(route);
        config.ActiveRoute = routes.FirstOrDefault()?.RouteId;
        return config;
    }

    [Fact]
    public void TheCopyGoesBelowTheOriginalWithTheKeyCopied()
    {
        var c = Config(Route("DigitalOcean", backup: true), Route("Spark"));
        var original = c.Providers[0];
        c.SetApiKey("sk-do-secret", original);
        var copy = c.DuplicateRoute(original)!;
        Assert.Equal([$"DigitalOcean {_tag}", $"DigitalOcean {_tag} copy", $"Spark {_tag}"], c.Providers.Select(p => p.Name));
        Assert.Equal("sk-do-secret", c.ApiKey(copy));
        Assert.Equal("sk-do-secret", c.ApiKey(original));
        Assert.Equal(original.RouteId, c.ActiveRoute); // the primary stays the primary
        Assert.True(c.Providers[0].IsBackup);           // the original keeps its roles
        Assert.False(c.Providers[1].IsBackup);          // the copy has none
        Assert.Equal(3, c.Providers.Select(p => p.RouteId).Distinct().Count());
    }

    [Fact]
    public void TheKeysAreSeparateEntries()
    {
        var c = Config(Route("DigitalOcean"));
        var original = c.Providers[0];
        c.SetApiKey("sk-do-secret", original);
        var copy = c.DuplicateRoute(original)!;
        // Removing the copy (as Remove does) leaves the original's key alone, and the other way round.
        c.RemoveProvider(copy);
        c.SetApiKey("", copy);
        Assert.Equal("sk-do-secret", c.ApiKey(original));
        var again = c.DuplicateRoute(original)!;
        c.SetApiKey("sk-do-other", again);
        Assert.Equal("sk-do-secret", c.ApiKey(original));
        Assert.Equal("sk-do-other", SecretStore.Read(SecretStore.ProviderTarget(again.RouteId)));
        Assert.Equal("sk-do-secret", SecretStore.Read(SecretStore.ProviderTarget(original.RouteId)));
    }

    [Fact]
    public void EditingTheCopyLeavesTheOriginalAlone()
    {
        var c = Config(Route("DigitalOcean"));
        var original = c.Providers[0];
        c.SetApiKey("sk-do-secret", original);
        var copy = c.DuplicateRoute(original)!;
        // What the editor does with the copy on Save with another model: replace the route in place, its key moving to the
        // new identity.
        var edited = copy.DeepCopy();
        edited.Model = "kimi-k3";
        var stored = c.ReplaceProvider(copy.RouteId, edited, c.ApiKey(copy));
        Assert.Equal([original.RouteId, stored.RouteId], c.Providers.Select(p => p.RouteId));
        Assert.Equal("kimi-k3", stored.Model);
        Assert.Equal("glm-5.3", c.Providers[0].Model);
        Assert.Equal("sk-do-secret", c.ApiKey(original));
        Assert.Equal("sk-do-secret", c.ApiKey(stored));
        Assert.Null(SecretStore.Read(SecretStore.ProviderTarget(copy.RouteId))); // the copy's old entry went with it
    }

    [Fact]
    public void NoKeyMeansNoKeyEvenIfARemovedRouteLeftOne()
    {
        var c = Config(Route("Spark"));
        // A key a route called "Spark … copy" left behind.
        SecretStore.Write(SecretStore.ProviderTarget($"Spark {_tag} copy|glm-5.3"), "stale");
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
        c.SaveNow();
        var reloaded = new AppConfig(SettingsPath);
        Assert.Equal([$"DigitalOcean {_tag}", $"DigitalOcean {_tag} copy"], reloaded.Providers.Select(p => p.Name));
        Assert.Equal("sk-do-secret", reloaded.ApiKey(copy));
    }
}
