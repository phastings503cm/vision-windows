using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SecretStoreSerial
{
    public const string Name = "Secret store (process-wide override)";
}

/// <summary>Vision for macOS 0.23's CachedSecretStore rules, on Windows' key cache: a Credential Manager read that failed is
/// remembered for 30 s instead of being asked again on every redraw — and never kept for the session — then asked again; a
/// save or a wake asks again at once (ResponsivenessTests: testAFailedReadIsRememberedBrieflyThenAskedAgain,
/// testAWriteOrAWakeAsksAFailedReadAgainAtOnce; SessionHealthTests.testTheComposersReadsDontTouchTheKeychain).</summary>
[Collection(SecretStoreSerial.Name)]
public sealed class SecretFailureCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-secret-failures-{Guid.NewGuid():N}");
    private readonly ICredentialStore? _previous = SecretStore.StoreOverride;
    private readonly FlakyStore _store = new();
    private DateTimeOffset _now = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    public SecretFailureCacheTests()
    {
        Directory.CreateDirectory(_dir);
        SecretStore.StoreOverride = _store;
    }

    public void Dispose()
    {
        SecretStore.StoreOverride = _previous;
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    /// <summary>A credential store that fails like a locked or refusing Credential Manager while <see cref="Failing"/>, and
    /// counts its reads.</summary>
    private sealed class FlakyStore : ICredentialStore
    {
        private readonly Dictionary<string, CredentialEntry> _entries = new(StringComparer.Ordinal);
        public bool Failing { get; set; }
        public int Reads { get; private set; }

        /// <summary>Count from zero again.</summary>
        public void ForgetReads()
        {
            lock (_entries) Reads = 0;
        }

        public CredentialEntry? Read(string target)
        {
            lock (_entries)
            {
                Reads++;
                if (Failing) throw new Win32Exception(1312, "A specified logon session does not exist.");
                return _entries.GetValueOrDefault(target);
            }
        }

        public void Write(string target, string secret, string userName)
        {
            lock (_entries) _entries[target] = new CredentialEntry(secret, userName);
        }

        public void Delete(string target)
        {
            lock (_entries) _entries.Remove(target);
        }
    }

    private static readonly ProviderProfile Route = new(ProviderKind.OpenAICompat, "Spark", "http://spark.test/v1", "qwen");

    private AppConfig MakeConfig()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json")) { SecretClock = () => _now };
        config.Store(Route);
        // New settings look for the one Swapper login of versions before several boxes (Vision's entry, again under the
        // bring-over lock, then DSH's): three reads at load that aren't the cache's. Only what the test does counts.
        _store.ForgetReads();
        return config;
    }

    [Fact]
    public void AFailedReadIsRememberedBrieflyThenAskedAgain()
    {
        var config = MakeConfig();
        _store.Failing = true;
        for (var i = 0; i < 10; i++) Assert.Equal("", config.ApiKey(Route));
        Assert.Equal(1, _store.Reads); // a store that said no isn't asked again on every redraw
        _store.Failing = false;
        _store.Write(SecretStore.ProviderTarget(Route.RouteId), "sk-behind-its-back", "");
        _now += TimeSpan.FromSeconds(29);
        Assert.Equal("", config.ApiKey(Route)); // still within the short wait
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal("sk-behind-its-back", config.ApiKey(Route)); // asked again once the wait runs out
        Assert.Equal(2, _store.Reads);
        // And kept from then on.
        Assert.Equal("sk-behind-its-back", config.ApiKey(Route));
        Assert.Equal(2, _store.Reads);
    }

    [Fact]
    public void AWriteOrAWakeAsksAFailedReadAgainAtOnce()
    {
        var config = MakeConfig();
        _store.Failing = true;
        Assert.Equal("", config.ApiKey(Route));
        _store.Failing = false;
        _store.Write(SecretStore.ProviderTarget(Route.RouteId), "sk-1", "");
        config.ForgetSecretFailures(); // the PC woke from a long sleep
        Assert.Equal("sk-1", config.ApiKey(Route));
        Assert.Equal(2, _store.Reads);

        var other = new ProviderProfile(ProviderKind.OpenAICompat, "Other", "http://other.test/v1", "m");
        config.Store(other);
        _store.Failing = true;
        Assert.Equal("", config.ApiKey(other));
        _store.Failing = false;
        config.SetApiKey("sk-b", other);
        var reads = _store.Reads;
        Assert.Equal("sk-b", config.ApiKey(other)); // a save is read back at once, from memory
        Assert.Equal(reads, _store.Reads);
        Assert.Equal(0, config.RememberedSecretFailures);
    }

    [Fact]
    public void AFailedReadIsNotKeptForTheSession()
    {
        // The bug this replaces: one bad moment cached "" for good, leaving the route keyless until a restart.
        var config = MakeConfig();
        _store.Write(SecretStore.ProviderTarget(Route.RouteId), "sk-real", "");
        _store.Failing = true;
        Assert.Equal("", config.ApiKey(Route));
        _store.Failing = false;
        _now += AppConfig.SecretFailureRetry;
        Assert.Equal("sk-real", config.ApiKey(Route));
        config.MakePrimary(Route.RouteId);
        Assert.Equal("sk-real", config.ActiveProvider!.ApiKey);
    }

    [Fact]
    public void ASwapperSecretFollowsTheSameRules()
    {
        var config = MakeConfig();
        var box = new SwapperConnection { Id = "box-1", Name = "DGX Spark", Url = "http://spark.test:8080" };
        _store.Failing = true;
        Assert.Equal("", config.SwapperSecret(box));
        Assert.Equal("", config.SwapperSecret(box));
        Assert.Equal(1, _store.Reads);
        _store.Failing = false;
        config.SaveSwapper(box, "token-1"); // the write looks for parts of a longer secret left behind: a read of its own
        var reads = _store.Reads;
        Assert.Equal("token-1", config.SwapperSecret(box)); // a save is read back at once, from memory
        Assert.Equal(reads, _store.Reads);
    }

    [Fact]
    public void TheComposersReadsDontTouchCredentialManager()
    {
        var config = MakeConfig();
        config.MakePrimary(Route.RouteId);
        config.SetApiKey("sk-1", Route);
        var host = new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")));
        _ = host.ContextLimit();
        var reads = _store.Reads;
        for (var i = 0; i < 20; i++)
        {
            _ = host.ContextLimit();
            _ = host.ContextSource();
            _ = host.ActiveModelId;
        }
        Assert.Equal(reads, _store.Reads);
    }
}
