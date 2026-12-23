namespace Vision.Core.Tests;

/// <summary>One-time code credentials in the vault: the secret is stored like a password, the vault makes the
/// current code, and an agent's placeholder becomes that code — never the secret. Plus the one-save batch the
/// Keeper import uses.</summary>
public sealed class VaultOneTimeCodeTests : IDisposable
{
    private const string Link = "otpauth://totp/GitHub:pat%40example.com?secret=JBSWY3DPEHPK3PXP&issuer=GitHub";
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    private readonly TempDirectory _dir = new("vision-vault-totp");

    public void Dispose() => _dir.Dispose();

    private CredentialVault Vault(Func<DateTimeOffset>? clock = null) => new(_dir.Path, new MemoryBlobStore()) { Clock = clock ?? (() => At) };

    private static string Expected(DateTimeOffset at)
    {
        Assert.True(TotpSecret.TryParse(Link, out var secret, out _));
        return secret!.CodeAt(at).Code;
    }

    [Fact]
    public void TheVaultMakesTheCurrentCode()
    {
        var v = Vault();
        var entry = v.Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode, "GitHub two-factor");
        Assert.Equal("One-time code", entry.Kind.Label());
        Assert.Equal(CredentialVault.Fingerprint(Link), entry.Fingerprint);
        Assert.Equal(Link, v.Value(entry.Id)); // the secret is kept as given, encrypted with the rest

        var code = v.OneTimeCode(entry.Id)!.Value;
        Assert.Equal(Expected(At), code.Code);
        Assert.Equal(6, code.Code.Length);
        Assert.Equal(Expected(At.AddSeconds(30)), v.OneTimeCode(entry.Id, At.AddSeconds(30))!.Value.Code);

        var password = v.Add("GITHUB", "fake-Gh-pass-0001", VaultKind.Password);
        Assert.Null(v.OneTimeCode(password.Id));
        Assert.Null(v.OneTimeCode("no-such-id"));
    }

    [Fact]
    public void LookupGivesTheCodeAndTheSecretIsStillScrubbed()
    {
        var now = At;
        var v = Vault(() => now);
        v.Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode, access: VaultAccess.Ask);
        var found = Assert.IsType<VaultLookup.Value>(v.Lookup("github_totp"));
        Assert.Equal((Expected(At), VaultAccess.Ask), (found.Secret, found.Access));
        now = At.AddSeconds(60);
        Assert.Equal(Expected(now), ((VaultLookup.Value)v.Lookup("GITHUB_TOTP")).Secret);
        // The link itself is a vault value like any other: it never comes back from a tool unscrubbed.
        Assert.Contains(("GITHUB_TOTP", Link), v.ValuesForRedaction());
    }

    [Fact]
    public void ABareBase32KeyWorksToo()
    {
        var v = Vault();
        var entry = v.Add("MAIL_TOTP", "jbsw y3dp ehpk 3pxp", VaultKind.OneTimeCode);
        Assert.Equal(Expected(At), v.OneTimeCode(entry.Id)!.Value.Code);
    }

    [Fact]
    public void AOneTimeCodeNeedsAUsableSecret()
    {
        var v = Vault();
        var error = Assert.Throws<VaultException>(() => v.Add("BAD_TOTP", "fake-not-a-key!", VaultKind.OneTimeCode));
        Assert.Equal((VaultErrorKind.InvalidOneTimeCode, "BAD_TOTP"), (error.Kind, error.Name));
        Assert.DoesNotContain("fake-not-a-key!", error.Message);
        Assert.True(v.IsEmpty);

        // Turning a password into a one-time code needs a value that is one…
        var password = v.Add("SITE", "fake-site-pass-1", VaultKind.Password);
        Assert.Equal(VaultErrorKind.InvalidOneTimeCode,
            Assert.Throws<VaultException>(() => v.Update(password with { Kind = VaultKind.OneTimeCode })).Kind);
        Assert.Equal(VaultKind.Password, v.Entry("SITE")!.Kind);
        // …which a new value can supply.
        v.Update(password with { Kind = VaultKind.OneTimeCode }, Link);
        Assert.Equal(Expected(At), v.OneTimeCode(password.Id)!.Value.Code);
        // Editing other details keeps the stored secret.
        v.Update(v.Entry("SITE")! with { Description = "now a code" });
        Assert.Equal(Link, v.Value(password.Id));

        Assert.Equal(VaultErrorKind.InvalidOneTimeCode,
            Assert.Throws<VaultException>(() => v.HoldForSession("HELD_TOTP", "nope!", VaultKind.OneTimeCode)).Kind);
    }

    [Fact]
    public void OneTimeCodesSurviveAReload()
    {
        var store = new MemoryBlobStore();
        var first = new CredentialVault(_dir.Path, store);
        first.Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode);
        Assert.Contains("\"kind\": \"oneTimeCode\"", File.ReadAllText(first.MetadataPath));
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", File.ReadAllText(first.MetadataPath));
        var second = new CredentialVault(_dir.Path, store) { Clock = () => At };
        Assert.Equal(Expected(At), ((VaultLookup.Value)second.Lookup("GITHUB_TOTP")).Secret);
    }

    [Fact]
    public void ThePromptAndSearchSayWhatAOneTimeCodePlaceholderGives()
    {
        var v = Vault();
        v.Add("API_KEY", "fake-api-key-123456");
        Assert.DoesNotContain(VaultPrompt.OneTimeCodeNote, VaultPrompt.Section(v.All));
        v.Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode);
        var section = VaultPrompt.Section(v.All);
        Assert.Contains(VaultPrompt.OneTimeCodeNote, section);
        Assert.Contains("- {{vault:GITHUB_TOTP}} (One-time code)", section);
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", section);
    }

    // MARK: - Batch

    [Fact]
    public void ABatchSavesOnceAndTellsOnce()
    {
        var store = new CountingStore();
        var v = new CredentialVault(_dir.Path, store);
        var changes = 0;
        v.Changed += (_, _) => changes++;
        v.Batch(() =>
        {
            for (var i = 0; i < 20; i++) v.Add($"KEY_{i}", $"value-{i}-fake");
            v.Batch(() => v.Delete(v.Entry("KEY_0")!.Id)); // a batch inside a batch is part of it
            v.Update(v.Entry("KEY_1")!, "value-1-rotated");
        });
        Assert.Equal(1, store.Saves);
        Assert.Equal(1, changes);
        Assert.Equal(19, v.All.Count);
        Assert.Equal("value-1-rotated", v.Value(v.Entry("KEY_1")!.Id));

        // What was saved is what a fresh vault reads back.
        var reread = new CredentialVault(_dir.Path, store);
        Assert.Equal(19, reread.All.Count);
        Assert.Equal("value-19-fake", reread.Value(reread.Entry("KEY_19")!.Id));
    }

    [Fact]
    public void AFailedBatchLeavesNothingBehind()
    {
        var v = new CredentialVault(_dir.Path, new MemoryBlobStore());
        var kept = v.Add("KEEP", "kept-value-fake");
        Assert.Throws<InvalidOperationException>(() => v.Batch(() =>
        {
            v.Add("NEW_ONE", "new-value-fake");
            v.Update(kept, "changed-value-fake");
            throw new InvalidOperationException("stop");
        }));
        Assert.Equal(["KEEP"], v.All.Select(e => e.Name));
        Assert.Equal("kept-value-fake", v.Value(kept.Id));
        Assert.Equal(["KEEP"], new CredentialVault(_dir.Path, new MemoryBlobStore()).All.Select(e => e.Name));

        // The vault still works afterwards, one save per change again.
        v.Add("AFTER", "after-value-fake");
        Assert.Equal(2, new CredentialVault(_dir.Path, new MemoryBlobStore()).All.Count);
    }

    [Fact]
    public void VaultJsonCallsTheKindOneTimeCode()
    {
        Vault().Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(_dir.Path, CredentialVault.MetadataFileName)))!;
        Assert.Equal("oneTimeCode", (string?)saved[0]!["kind"]);
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", File.ReadAllText(Path.Combine(_dir.Path, CredentialVault.MetadataFileName)));
    }

    [Fact]
    public void AnEntryFromANewerVisionDoesNotEmptyTheVault()
    {
        // A build that doesn't know a kind (as an older one didn't know One-time code) keeps the rest, and writes
        // the unknown entry back untouched when it saves.
        var path = Path.Combine(_dir.Path, CredentialVault.MetadataFileName);
        var first = Vault();
        first.Add("API_KEY", "fake-api-key-0001");
        first.Add("LATER", "fake-later-0002");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        saved[1]!["kind"] = "somethingNewer";
        File.WriteAllText(path, saved.ToJsonString());

        var v = Vault();
        Assert.Equal(["API_KEY"], v.All.Select(e => e.Name));
        Assert.False(File.Exists(path + ".damaged"));
        v.Add("ANOTHER", "fake-another-0003");
        var after = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        Assert.Equal(["API_KEY", "ANOTHER", "LATER"], after.Select(e => (string)e!["name"]!));
        Assert.Equal("somethingNewer", (string?)after[2]!["kind"]);
    }

    // MARK: - Engine

    [Fact]
    public async Task TheToolGetsTheCodeAndNeverTheSecret()
    {
        var v = Vault();
        v.Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode);
        var tool = new RecordingTool();
        var client = new ScriptedClient([Turn.Calling(new ToolCall("1", "record", """{"text":"code {{vault:GITHUB_TOTP}}"}""")), new Turn("done")]);
        var engine = new Engine(client, new ToolRegistry([tool]), "s", new EngineConfig("m") { MaxIterations = 4 },
            _dir.Path, new PermissionPolicy(PermissionPreset.FullAccess, _dir.Path), Gates.Allow)
        {
            Vault = v,
            VaultGrants = new VaultGrants(),
        };
        var result = await engine.RunAsync([], "sign in");
        Assert.Contains($"code {Expected(At)}", Assert.Single(tool.Seen));
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", Assert.Single(tool.Seen));
        var everything = string.Concat(result.Messages.Select(m => m.Content)) + string.Concat(client.Requests.SelectMany(r => r.Messages).Select(m => m.Content));
        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", everything);
        Assert.Equal(1, v.Entry("GITHUB_TOTP")!.UseCount);
    }

    [Fact]
    public async Task AnAskFirstCodeIsMadeAfterTheUserAnswers()
    {
        // The prompt appears 5 seconds before the code changes and the user answers 9 seconds later:
        // the tool must get the new code, not the one current when the prompt appeared. (Outside full access: under it an
        // "ask first" credential is used without a question.)
        var periodStart = DateTimeOffset.FromUnixTimeSeconds(At.ToUnixTimeSeconds() / 30 * 30);
        var now = periodStart.AddSeconds(25);
        var asked = now;
        var v = Vault(() => now);
        v.Add("GITHUB_TOTP", Link, VaultKind.OneTimeCode, access: VaultAccess.Ask);
        Assert.NotEqual(Expected(now), Expected(now.AddSeconds(9)));
        var tool = new RecordingTool();
        var client = new ScriptedClient([Turn.Calling(new ToolCall("1", "record", """{"text":"code {{vault:GITHUB_TOTP}}"}""")), new Turn("done")]);
        var engine = new Engine(client, new ToolRegistry([tool]), "s", new EngineConfig("m") { MaxIterations = 4 },
            _dir.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _dir.Path), (_, _, _) =>
            {
                now = now.AddSeconds(9);
                return Task.FromResult(true);
            })
        {
            Vault = v,
            VaultGrants = new VaultGrants(),
        };
        await engine.RunAsync([], "sign in");
        Assert.Equal($"code {Expected(asked.AddSeconds(9))}", JsonArgs.String(Assert.Single(tool.Seen), "text"));
    }

    private sealed class CountingStore : ISecretBlobStore
    {
        private byte[]? _data;
        public int Saves { get; private set; }

        public byte[]? Load() => _data;

        public void Save(byte[] data)
        {
            Saves++;
            _data = data;
        }
    }
}
