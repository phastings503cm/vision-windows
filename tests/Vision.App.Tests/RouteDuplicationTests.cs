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

    /// <summary>A Kimi Code route's membership is in settings.json with it; one nobody set isn't written.</summary>
    [Fact]
    public void TheMembershipSurvivesARestart()
    {
        var plan = SubscriptionPlans.Find(SubscriptionPlans.KimiCode)!;
        var c = Config(plan.Route("intl", "k3.1-pro", "ultra") with { Name = $"Kimi {_tag}" });
        c.SaveNow();
        var again = new AppConfig(SettingsPath);
        Assert.Equal("Ultra", SubscriptionPlans.TierOf(Assert.Single(again.Providers))!.Label);
        Assert.Equal("ultra", again.DuplicateRoute(again.Providers[0])!.PlanTier);

        // Set on a route that was saved without one (the route editor), and taken off again.
        again.Store(again.Providers[0] with { PlanTier = null });
        again.RemoveProvider(again.Providers[1]);
        again.SaveNow();
        Assert.DoesNotContain("planTier", File.ReadAllText(SettingsPath), StringComparison.OrdinalIgnoreCase);
        again.Store(again.Providers[0] with { PlanTier = "plus" });
        again.SaveNow();
        Assert.Equal("plus", Assert.Single(new AppConfig(SettingsPath).Providers).PlanTier);
    }

    /// <summary>Add ▾: a route filled in by hand with the name and model of one that is there changes nothing — not that
    /// route, its key, nor the primary — and says what to do instead.</summary>
    [Fact]
    public void ANewRouteNeverOverwritesOneWithTheSameNameAndModel()
    {
        var c = Config(Route("Main"), Route("Spark", backup: true));
        var there = c.Providers[1];
        c.SetApiKey("sk-there", there);
        var added = new ProviderProfile(ProviderKind.OpenAICompat, $"Spark {_tag}", "http://10.0.0.9:8000/v1", "glm-5.3");
        var problem = c.AddRoute(added, "sk-new");
        Assert.Equal($"“Spark {_tag}” already serves glm-5.3. Give this route a different name (for example “Spark {_tag} 2”), or cancel and choose Edit… on the one you have.", problem);
        Assert.Equal([$"Main {_tag}", $"Spark {_tag}"], c.Providers.Select(p => p.Name));
        Assert.Equal("https://inference.do-ai.run/v1", c.Providers[1].BaseUrl);
        Assert.True(c.Providers[1].IsBackup);
        Assert.Equal("sk-there", c.ApiKey(there));
        Assert.Equal($"Main {_tag}|glm-5.3", c.ActiveRoute);

        // Nor with a name that differs only in case (Credential Manager would keep both keys in one entry).
        Assert.NotNull(c.AddRoute(added with { Name = $"SPARK {_tag}" }, "sk-new"));
        Assert.Equal("sk-there", c.ApiKey(there));
        Assert.Equal(2, c.Providers.Count);

        // Under the name it suggests, or on another model, it is a route of its own and becomes the primary.
        Assert.Null(c.AddRoute(added with { Name = $"Spark {_tag} 2" }, "sk-new"));
        Assert.Equal($"Spark {_tag} 2|glm-5.3", c.ActiveRoute);
        Assert.Equal("sk-new", c.ApiKey(c.Providers[2]));
        Assert.Equal("sk-there", c.ApiKey(there));
        Assert.Null(c.AddRoute(added with { Model = "kimi-k3" }, ""));
        Assert.Equal(4, c.Providers.Count);
        Assert.Equal("sk-there", c.ApiKey(there));
    }

    /// <summary>A new route with an empty key box has no key, even when a removed route of that name left one.</summary>
    [Fact]
    public void ANewRouteWithoutAKeyHasNone()
    {
        var c = Config(Route("Main"));
        SecretStore.Write(SecretStore.ProviderTarget($"Spark {_tag}|glm-5.3"), "stale");
        Assert.Null(c.AddRoute(Route("Spark"), ""));
        Assert.Equal("", c.ApiKey(c.Providers[1]));
    }

    /// <summary>A store that, like Windows Credential Manager, doesn't tell names apart by case.</summary>
    private sealed class CaseBlindStore : ICredentialStore
    {
        private readonly Dictionary<string, CredentialEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
        public CredentialEntry? Read(string target) => _entries.GetValueOrDefault(target);
        public void Write(string target, string secret, string userName) => _entries[target] = new CredentialEntry(secret, userName);
        public void Delete(string target) => _entries.Remove(target);
    }

    /// <summary>"Spark" renamed to "SPARK": Credential Manager has one entry for both names, so the old one isn't removed after
    /// the new one is written. (The key was gone at the next start.)</summary>
    [Fact]
    public void ARouteRenamedOnlyInCaseKeepsItsKey()
    {
        var before = SecretStore.StoreOverride;
        SecretStore.StoreOverride = new CaseBlindStore();
        try
        {
            var c = Config(Route("Spark"));
            c.SetApiKey("sk-spark", c.Providers[0]);
            var renamed = c.ReplaceProvider(c.Providers[0].RouteId, c.Providers[0] with { Name = $"SPARK {_tag}" });
            c.SaveNow();
            var again = new AppConfig(SettingsPath);
            Assert.Equal($"SPARK {_tag}", Assert.Single(again.Providers).Name);
            Assert.Equal("sk-spark", again.ApiKey(renamed));
            // Any other name is another entry, and the old one goes.
            again.ReplaceProvider(renamed.RouteId, renamed with { Name = $"Box {_tag}" });
            Assert.Null(SecretStore.Read(SecretStore.ProviderTarget(renamed.RouteId)));
            Assert.Equal("sk-spark", SecretStore.Read(SecretStore.ProviderTarget($"Box {_tag}|glm-5.3")));
        }
        finally
        {
            SecretStore.StoreOverride = before;
        }
    }

    // MARK: - The setup wizard's plain steps

    /// <summary>What the wizard's steps make: their answers on the route they are given, or on a new one of the usual name.</summary>
    private static Func<ProviderProfile?, ProviderProfile> Steps(ProviderKind kind, string name, string baseUrl, string model, int? window = null) => from =>
    {
        var route = from?.DeepCopy() ?? new ProviderProfile(kind, name, baseUrl, model);
        route.BaseUrl = baseUrl;
        route.Model = model;
        route.ContextWindow = window;
        return route;
    };

    /// <summary>A fresh install's list holds presets nobody has filled in: setting up OpenAI (or OpenRouter) as the wizard
    /// suggests it fills that one in, instead of adding an "OpenAI 2" beside a keyless "OpenAI".</summary>
    [Theory]
    [InlineData(ProviderKind.OpenAI, "OpenAI", "https://api.openai.com/v1", "gpt-4o")]
    [InlineData(ProviderKind.OpenRouter, "OpenRouter", "https://openrouter.ai/api/v1", "qwen/qwen3-32b")]
    [InlineData(ProviderKind.OpenAI, "OpenAI", "https://proxy.example.com/v1", "gpt-4o")] // an address of one's own
    public void AFirstRunFillsInThePresetOfThatName(ProviderKind kind, string name, string baseUrl, string model)
    {
        var before = SecretStore.StoreOverride;
        SecretStore.StoreOverride = new CaseBlindStore();
        try
        {
            var c = new AppConfig(SettingsPath);
            var names = c.Providers.Select(p => p.RouteId).ToList();
            Assert.Contains($"{name}|{model}", names);
            var (route, key) = c.SetUpRoute(Steps(kind, name, baseUrl, model), "sk-mine", null);
            Assert.Equal($"{name}|{model}", route.RouteId);
            Assert.Equal("sk-mine", key);
            // The steps after it save the route again.
            c.SetUpRoute(from => (from ?? route) with { ContextWindow = 128_000 }, key, route);
            Assert.Equal(names, c.Providers.Select(p => p.RouteId));
            Assert.Equal(route.RouteId, c.ActiveRoute);
            Assert.Equal("sk-mine", c.ActiveProvider!.ApiKey);
            Assert.Equal(baseUrl, c.ActiveProvider.BaseUrl);
            Assert.Equal(128_000, c.ActiveProvider.ContextWindow);
        }
        finally
        {
            SecretStore.StoreOverride = before;
        }
    }

    /// <summary>The wizard run again for a server and model that is there but isn't the primary: the same route, with its other
    /// settings, the new key when one was typed and its own when not.</summary>
    [Theory]
    [InlineData("sk-new", "sk-new")]
    [InlineData("", "sk-there")]
    public void SettingUpTheSameServerAgainUpdatesItsRoute(string typed, string kept)
    {
        var there = Route("Spark", backup: true) with { CustomHeaders = new() { ["X-Team"] = "blue" } };
        var c = Config(Route("Main"), there);
        c.SetApiKey("sk-there", there);
        var (route, key) = c.SetUpRoute(Steps(there.Kind, there.Name, there.BaseUrl + "/", there.Model, 200_000), typed, null);
        Assert.Equal((there.RouteId, kept), (route.RouteId, key));
        Assert.Equal([$"Main {_tag}", $"Spark {_tag}"], c.Providers.Select(p => p.Name));
        Assert.Equal(there.RouteId, c.ActiveRoute);
        Assert.Equal(kept, c.ApiKey(there));
        Assert.Equal("blue", c.Providers[1].CustomHeaders!["X-Team"]);
        Assert.True(c.Providers[1].IsBackup);
        Assert.Equal(200_000, c.Providers[1].ContextWindow);
    }

    /// <summary>Another server's route of the same name and model is left alone, with its key: the new one gets a number. So is a
    /// preset the user has put a key in.</summary>
    [Fact]
    public void TheWizardNeverTakesAnotherServersRoute()
    {
        var there = Route("Spark");
        var c = Config(Route("Main"), there);
        c.SetApiKey("sk-there", there);
        var (route, _) = c.SetUpRoute(Steps(there.Kind, there.Name, "http://10.0.0.9:8000/v1", there.Model), "sk-new", null);
        Assert.Equal($"Spark {_tag} 2", route.Name);
        Assert.Equal(there.BaseUrl, c.Providers[1].BaseUrl);
        Assert.Equal("sk-there", c.ApiKey(there));
        Assert.Equal("sk-new", c.ApiKey(route));
        Assert.Equal(route.RouteId, c.ActiveRoute);

        var before = SecretStore.StoreOverride;
        SecretStore.StoreOverride = new CaseBlindStore();
        try
        {
            var fresh = new AppConfig(Path.Combine(_dir, "fresh.json"));
            var preset = fresh.Providers.Single(p => p.Name == "OpenAI");
            fresh.SetApiKey("sk-mine", preset);
            Assert.Equal("OpenAI 2", fresh.SetUpRoute(Steps(ProviderKind.OpenAI, "OpenAI", "https://proxy.example.com/v1", preset.Model), "sk-proxy", null).Route.Name);
            Assert.Equal("sk-mine", fresh.ApiKey(preset));
        }
        finally
        {
            SecretStore.StoreOverride = before;
        }
    }

    /// <summary>The wizard's key box is empty after another kind of server was picked, and the server typed then has the name and
    /// model of the route the wizard began with: that route's key is not sent to it. Nor when another server was saved in between,
    /// which took the route out of the list and left its key in Credential Manager.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEmptyKeyBoxNeverSendsAnotherServersKey(bool savedInBetween)
    {
        var there = Route("Spark");
        var c = Config(there);
        c.SetApiKey("sk-there", there);
        var editing = there;
        if (savedInBetween) (editing, _) = c.SetUpRoute(Steps(ProviderKind.Ollama, $"Ollama {_tag}", "http://127.0.0.1:11434/v1", "qwen3:8b"), "", there);
        var steps = Steps(there.Kind, there.Name, "http://10.0.0.9:8000/v1", there.Model);
        var (route, key) = c.SetUpRoute(steps, "", editing);
        Assert.Equal((there.RouteId, ""), (route.RouteId, key));
        Assert.Equal("http://10.0.0.9:8000/v1", c.ActiveProvider!.BaseUrl);
        Assert.Null(c.ActiveProvider.ApiKey);
        Assert.Null(SecretStore.Read(SecretStore.ProviderTarget(route.RouteId))); // nor after a restart
    }

    /// <summary>The same steps for the server the route has: an empty box leaves its key.</summary>
    [Fact]
    public void AnEmptyKeyBoxKeepsTheKeyOfTheSameServer()
    {
        var there = Route("Spark");
        var c = Config(there);
        c.SetApiKey("sk-there", there);
        c.SetUpRoute(Steps(there.Kind, there.Name, there.BaseUrl + "/", there.Model, 200_000), "", there);
        Assert.Equal(200_000, c.ActiveProvider!.ContextWindow);
        Assert.Equal("sk-there", c.ActiveProvider.ApiKey);
        Assert.Equal("sk-there", SecretStore.Read(SecretStore.ProviderTarget(there.RouteId)));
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
