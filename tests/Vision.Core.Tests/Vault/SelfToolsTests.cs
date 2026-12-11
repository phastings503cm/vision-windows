using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Vault;

/// <summary>The harness's self-tools: the vault's CRUD, chat search, introspection and memory import — the same tools and
/// words as Vision for macOS's SelfTools.swift.</summary>
public sealed class SelfToolsTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-selftools");

    public void Dispose() => _root.Dispose();

    /// <summary>The handle the agent writes for a credential, built here so this file holds no live one.</summary>
    private static string Handle(string name) => "{" + "{vault:" + name + "}}";

    /// <summary>A {"path": …} argument, encoded properly: a Windows path's backslashes are not valid JSON escapes, so
    /// building this by interpolation would hand the tool null (and it would rightly say the path is missing).</summary>
    private static string PathArgument(string path) =>
        "{\"path\":" + System.Text.Json.JsonSerializer.Serialize(path) + "}";

    private ToolContext Context(string workspace) => new()
    {
        Workspace = workspace,
        Policy = new PermissionPolicy(PermissionPreset.FullAccess, workspace),
        Client = new ScriptedClient(),
        Registry = new ToolRegistry([]),
    };

    // MARK: vault_add / vault_update / vault_delete

    [Fact]
    public async Task VaultAddStoresTheValueAndTheAgentGetsTheHandleBack()
    {
        var vault = new CredentialVault(_root.Path, new MemoryBlobStore());
        var changed = 0;
        var tool = new VaultAddTool(vault, () => changed++);

        var result = await tool.ExecuteAsync("""
            {"name":"OPENAI_API_KEY","value":"sk-secret","kind":"token","description":"OpenAI","tags":["ai","api"],"username":"me","url":"https://api.openai.com"}
            """, Context(_root.Path), default);

        Assert.Contains("Stored " + Handle("OPENAI_API_KEY"), result.Output);
        Assert.DoesNotContain("sk-secret", result.Output);
        Assert.Equal(1, changed);
        var entry = Assert.Single(vault.All);
        Assert.Equal(VaultKind.Token, entry.Kind);
        Assert.Equal(["ai", "api"], entry.Tags);
        Assert.Equal("sk-secret", vault.Value(entry.Id));
    }

    [Fact]
    public async Task VaultAddRefusesANameTwice()
    {
        var vault = new CredentialVault(_root.Path, new MemoryBlobStore());
        var tool = new VaultAddTool(vault);
        await tool.ExecuteAsync("""{"name":"K","value":"one"}""", Context(_root.Path), default);
        var again = await tool.ExecuteAsync("""{"name":"K","value":"two"}""", Context(_root.Path), default);

        Assert.StartsWith("Error:", again.Output);
        Assert.Equal("one", vault.Value(vault.Entry("K")!.Id));
    }

    [Fact]
    public async Task VaultAddNeedsANameAndAValue()
    {
        var tool = new VaultAddTool(new CredentialVault(_root.Path, new MemoryBlobStore()));
        Assert.StartsWith("Error:", (await tool.ExecuteAsync("""{"value":"x"}""", Context(_root.Path), default)).Output);
        Assert.StartsWith("Error:", (await tool.ExecuteAsync("""{"name":"K"}""", Context(_root.Path), default)).Output);
    }

    [Fact]
    public async Task VaultUpdateChangesOnlyWhatIsPassedAndRotatesTheValue()
    {
        var vault = new CredentialVault(_root.Path, new MemoryBlobStore());
        var entry = vault.Add("K", "old", VaultKind.ApiKey, "first", username: "user1");
        var tool = new VaultUpdateTool(vault);

        var result = await tool.ExecuteAsync("""{"name":"K","description":"second","access":"ask","value":"new"}""",
            Context(_root.Path), default);

        Assert.Equal("Updated K.", result.Output);
        var updated = vault.Entry("K")!;
        Assert.Equal("second", updated.Description);
        Assert.Equal("user1", updated.Username);   // untouched
        Assert.Equal(VaultAccess.Ask, updated.Access);
        Assert.Equal("new", vault.Value(entry.Id));
    }

    [Fact]
    public async Task VaultUpdateSaysSoForAnUnknownName()
    {
        var tool = new VaultUpdateTool(new CredentialVault(_root.Path, new MemoryBlobStore()));
        Assert.Contains("no credential", (await tool.ExecuteAsync("""{"name":"nope","description":"x"}""", Context(_root.Path), default)).Output);
    }

    [Fact]
    public async Task VaultDeleteRemovesIt()
    {
        var vault = new CredentialVault(_root.Path, new MemoryBlobStore());
        vault.Add("K", "v");
        var tool = new VaultDeleteTool(vault);

        var result = await tool.ExecuteAsync("""{"name":"K"}""", Context(_root.Path), default);
        Assert.Equal("Deleted K.", result.Output);
        Assert.Empty(vault.All);
    }

    // MARK: chat_search

    [Fact]
    public async Task ChatSearchFindsTheLineWithEveryWord()
    {
        var log = new ConversationLog(_root.Path);
        log.Upsert("a1b2c3d4e5f6", null, "DNS setup", "workspace");
        log.RecordItem("a1b2c3d4e5f6", "user", "we set the staging DNS to orion.example.com last week");
        log.RecordItem("a1b2c3d4e5f6", "assistant", "the certificate is on orion now");
        log.Upsert("ffff00001111", null, "Other", null);
        log.RecordItem("ffff00001111", "user", "unrelated");

        var tool = new ChatSearchTool(new ConversationLog(_root.Path));
        var result = await tool.ExecuteAsync("""{"query":"orion DNS"}""", Context(_root.Path), default);

        Assert.Contains("DNS setup", result.Output);
        Assert.Contains("orion.example.com", result.Output);
        Assert.DoesNotContain("unrelated", result.Output);
    }

    [Fact]
    public async Task ChatSearchSaysWhenNothingMatches()
    {
        new ConversationLog(_root.Path).Upsert("a1", null, "One", null);
        var tool = new ChatSearchTool(new ConversationLog(_root.Path));
        var result = await tool.ExecuteAsync("""{"query":"zzz"}""", Context(_root.Path), default);
        Assert.Contains("No chat mentions", result.Output);
    }

    [Fact]
    public async Task ChatSearchNeedsAQuery()
    {
        var tool = new ChatSearchTool(new ConversationLog(_root.Path));
        Assert.StartsWith("Error:", (await tool.ExecuteAsync("""{}""", Context(_root.Path), default)).Output);
    }

    [Fact]
    public void ASnippetPrefersTheLineThatCarriesEveryWord()
    {
        var snippet = ChatSearchTool.Snippet("first line\nsecond line has both\nlast", ["second", "both"]);
        Assert.Equal("second line has both", snippet);
    }

    // MARK: harness_info

    [Fact]
    public async Task HarnessInfoNamesTheDataFolderTheVaultAndTheMemory()
    {
        var vault = new CredentialVault(_root.Path, new MemoryBlobStore());
        vault.Add("A", "1");
        vault.Add("B", "2");
        var memory = new HarnessMemory(_root.Path);
        memory.SetUp();
        var tool = new HarnessInfoTool(vault, memory, () => 7);

        var result = await tool.ExecuteAsync("{}", Context(_root.Path), default);

        Assert.Contains("Data folder: " + AppPaths.Root, result.Output);
        Assert.Contains("2 credentials", result.Output);
        Assert.Contains("Prompt history: 7 records", result.Output);
        Assert.Contains(memory.MemoryFile, result.Output);
    }

    // MARK: import_memory

    [Fact]
    public async Task ImportMemoryFoldsAnotherInstallsFactsInAndDeduplicates()
    {
        var source = Path.Combine(_root.Path, "openclaw-memory");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "MEMORY.md"),
            "# Memory\n\n- the staging server is orion\n- The Staging Server is orion\n- tests run with dotnet test\n");
        var memory = new HarnessMemory(Path.Combine(_root.Path, "app"));
        var tool = new ImportMemoryTool(memory);

        var result = await tool.ExecuteAsync(PathArgument(source), Context(_root.Path), default);

        Assert.Contains("Imported 2 new lines", result.Output);
        var durable = memory.Durable();
        Assert.Contains("the staging server is orion", durable);
        Assert.Contains("tests run with dotnet test", durable);
        // The near-duplicate line was not added twice.
        Assert.Equal(1, durable.Split("orion").Length - 1);
    }

    [Fact]
    public async Task ImportMemoryRefusesAPathThatIsNotThere()
    {
        var tool = new ImportMemoryTool(new HarnessMemory(_root.Path));
        var result = await tool.ExecuteAsync(PathArgument(Path.Combine(_root.Path, "nope")), Context(_root.Path), default);
        Assert.StartsWith("Error:", result.Output);
        Assert.Contains("nothing exists at", result.Output);
    }

    [Fact]
    public async Task ImportMemoryLeavesSecretsOut()
    {
        var source = Path.Combine(_root.Path, "src");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "MEMORY.md"),
            "- the key is sk-proj-abcdefghijklmnopqrstuvwxyz012345\n- the server is orion\n");
        var memory = new HarnessMemory(Path.Combine(_root.Path, "app"));
        var tool = new ImportMemoryTool(memory);

        await tool.ExecuteAsync(PathArgument(source), Context(_root.Path), default);

        Assert.DoesNotContain("sk-proj", memory.Durable());
        Assert.Contains("orion", memory.Durable());
    }
}
