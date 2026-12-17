using static Vision.Core.Tests.IntegrationTests.IntegrationTesting;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>The integrations' keys: where they live, how they are shown, what is caught before the service is asked, and
/// which tools (and prompt lines) a saved key brings. Vision for macOS's IntegrationsTests, keys and registering.</summary>
[Collection(SerialStaticState.Name)]
public sealed class IntegrationKeysTests : IDisposable
{
    private readonly bool _memoryOnly = SecretStore.UseMemoryOnly;

    public IntegrationKeysTests() => SecretStore.UseMemoryOnly = true;

    public void Dispose()
    {
        foreach (var integration in Integrations.All) SecretStore.Delete(IntegrationKeys.Target(integration));
        SecretStore.UseMemoryOnly = _memoryOnly;
    }

    [Fact]
    public void KeysLiveInTheIntegrationsTargetAndCanBeRemoved()
    {
        var keys = new IntegrationKeys();
        Assert.Empty(keys.Configured);
        keys.SetKey($"  {MeshyKey}\n", Integration.Meshy);
        Assert.Equal("Vision/integrations/meshy", IntegrationKeys.Target(Integration.Meshy));
        Assert.Equal(MeshyKey, SecretStore.Read("Vision/integrations/meshy")); // trimmed, under its own name
        Assert.Equal([Integration.Meshy], keys.Configured);
        Assert.Equal(MeshyKey, keys.Key(Integration.Meshy));
        keys.SetKey("   ", Integration.Meshy);
        Assert.Null(keys.Key(Integration.Meshy)); // a blank key removes it
        Assert.Null(SecretStore.Read("Vision/integrations/meshy"));
        Assert.Empty(keys.Configured);
    }

    [Fact]
    public void AStoreOfItsOwnKeepsKeysApart()
    {
        var store = new MemoryCredentialStore();
        var keys = new IntegrationKeys(store);
        keys.SetKey(ElevenKey, Integration.ElevenLabs);
        Assert.Equal(ElevenKey, store.Read("Vision/integrations/elevenlabs")?.Secret);
        Assert.Null(SecretStore.Read("Vision/integrations/elevenlabs")); // nothing went to the shared store
        Assert.Equal([Integration.ElevenLabs], keys.Configured);
        keys.SetKey(null, Integration.ElevenLabs);
        Assert.Null(store.Read("Vision/integrations/elevenlabs"));
    }

    [Fact]
    public void AnUnreadableStoreMeansNoKey()
    {
        var keys = new IntegrationKeys(new FailingStore());
        Assert.Null(keys.Key(Integration.Meshy));
        Assert.Empty(keys.Configured);
    }

    private sealed class FailingStore : ICredentialStore
    {
        public CredentialEntry? Read(string target) => throw new InvalidOperationException("Credential Manager is locked.");
        public void Write(string target, string secret, string userName) => throw new InvalidOperationException("no");
        public void Delete(string target) => throw new InvalidOperationException("no");
    }

    [Fact]
    public void MaskShowsOnlyTheLastFourCharacters()
    {
        Assert.Equal("••••6789", Integrations.Mask(MeshyKey));
        Assert.Equal("••••", Integrations.Mask("short"));
        Assert.Equal("", Integrations.Mask(""));
        Assert.Equal("", Integrations.Mask("   "));
    }

    [Fact]
    public void KeyProblemsAreCaughtBeforeAskingTheService()
    {
        Assert.Null(Integrations.KeyProblem(MeshyKey, Integration.Meshy));
        Assert.Equal("Meshy keys start with msy_. Check you copied the whole key.", Integrations.KeyProblem("sk-abc123456789", Integration.Meshy));
        Assert.Equal("That's Meshy's old shared test key, retired in September 2026. Make a key of your own.",
            Integrations.KeyProblem(MeshyClient.RetiredTestKey, Integration.Meshy));
        Assert.Equal("That looks like a Meshy key (msy_…). Paste it under Meshy instead.", Integrations.KeyProblem(MeshyKey, Integration.ElevenLabs));
        Assert.Null(Integrations.KeyProblem(ElevenKey, Integration.ElevenLabs)); // no prefix is enforced for ElevenLabs
        Assert.Null(Integrations.KeyProblem($"  {ElevenKey}\n", Integration.ElevenLabs)); // trimmed first
        Assert.Equal("A key has no spaces in it; check what was pasted.", Integrations.KeyProblem("two words", Integration.ElevenLabs));
        Assert.Equal("Paste a key first.", Integrations.KeyProblem("", Integration.ElevenLabs));
    }

    [Fact]
    public void TheCatalogSaysWhatEachIntegrationIs()
    {
        Assert.Equal(["elevenlabs", "meshy"], Integrations.All.Select(i => i.Id()));
        Assert.Equal(Integration.Meshy, Integrations.FromId("meshy"));
        Assert.Null(Integrations.FromId("openai"));
        Assert.Equal(["ElevenLabs", "Meshy"], Integrations.All.Select(i => i.DisplayName()));
        Assert.Equal(["elevenlabs_speech", "meshy_generate_3d"], Integrations.All.Select(i => i.ToolName()));
        Assert.Equal("https://elevenlabs.io/app/developers/api-keys", Integration.ElevenLabs.KeyPage());
        Assert.Equal("https://www.meshy.ai/developers/keys", Integration.Meshy.KeyPage());
        Assert.Contains("MCP and API › API Keys", Integration.ElevenLabs.KeyHint());
        Assert.Contains("Spends Meshy credits.", Integration.Meshy.Summary());
    }

    [Fact]
    public void ToolsAreOfferedOnlyForIntegrationsWithAKey()
    {
        Assert.Empty(ToolRegistry.IntegrationTools(Keys(eleven: false, meshy: false)));
        Assert.Equal(["elevenlabs_speech"], ToolRegistry.IntegrationTools(Keys(eleven: true, meshy: false)).Select(t => t.Name));
        Assert.Equal(["elevenlabs_speech", "meshy_generate_3d"], ToolRegistry.IntegrationTools(Keys()).Select(t => t.Name));
        Assert.Equal(["meshy_generate_3d"], ToolRegistry.IntegrationTools(Keys(), only: new HashSet<Integration> { Integration.Meshy }).Select(t => t.Name));
        Assert.Null(IntegrationRules.Block(new HashSet<Integration>()));
        var block = IntegrationRules.Block(new HashSet<Integration> { Integration.Meshy }) ?? "";
        Assert.StartsWith("--- Integrations ---\n", block, StringComparison.Ordinal);
        Assert.Contains("meshy_generate_3d", block, StringComparison.Ordinal);
        Assert.DoesNotContain("elevenlabs_speech", block, StringComparison.Ordinal);
        var both = IntegrationRules.Block(new HashSet<Integration> { Integration.Meshy, Integration.ElevenLabs }) ?? "";
        Assert.True(both.IndexOf("elevenlabs_speech", StringComparison.Ordinal) < both.IndexOf("meshy_generate_3d", StringComparison.Ordinal));
        foreach (var tool in ToolRegistry.IntegrationTools(Keys())) NoKeyAnywhere(tool.Spec.Description + tool.Spec.Parameters);
        Assert.Contains("CREDITS", new MeshyGenerate3DTool(Keys()).Spec.Description, StringComparison.Ordinal); // it says it costs credits
    }
}
