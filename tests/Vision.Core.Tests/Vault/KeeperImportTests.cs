using System.Text;

namespace Vision.Core.Tests;

/// <summary>Bringing a Keeper Security export (JSON or CSV) into the vault: reading the file, the preview plan,
/// duplicates by name, the import itself, and that no value ever shows up in anything but the vault.</summary>
public sealed class KeeperImportTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-keeper");

    public void Dispose() => _dir.Dispose();

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Keeper", name);

    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    private CredentialVault Vault(ISecretBlobStore? store = null) => new(_dir.Path, store ?? new MemoryBlobStore()) { Clock = () => At };

    /// <summary>Every secret in the two sample exports.</summary>
    private static readonly string[] Secrets =
    [
        "fake-Gh-pass-0001", "fake-bank-pass-0002", "fake-wifi-key-0003", "fake-broken-0004", "fake-Gh-pass-0007", "fake-ssh-pass-0008",
        "fake-answer-rex", "JBSWY3DPEHPK3PXP", "GEZDGNBVGY3TQOJQ", "fake-\"quoted\"-0002", "fake-mail-pass-0004", "pat.backup@example.com",
    ];

    // MARK: - Reading

    [Fact]
    public void ReadsAKeeperJsonExport()
    {
        var export = KeeperReader.ReadFile(Fixture("keeper-export.json"));
        Assert.Equal(KeeperFormat.Json, export.Format);
        Assert.Empty(export.Problems);
        Assert.Equal(8, export.Records.Count);

        var github = export.Records[0];
        Assert.Equal(("GitHub (work)", "login", "pat@example.com", "https://github.com/login"), (github.Title, github.Type, github.Login, github.Url));
        Assert.Equal("fake-Gh-pass-0001", github.Password!.Reveal());
        Assert.Equal(["Work"], github.Folders);
        Assert.StartsWith("otpauth://totp/GitHub", Assert.Single(github.OneTimeCodes).Reveal());
        var field = Assert.Single(github.Fields);
        Assert.Equal(("Recovery Email", "pat.backup@example.com"), (field.Label, field.Value.Reveal()));

        var bank = export.Records[1];
        Assert.Contains("algorithm=SHA256", Assert.Single(bank.OneTimeCodes).Reveal()); // the older "TFC:Keeper" field
        Assert.Equal(["Team Shared\\Finance"], bank.Folders);
        Assert.Equal(("securityQuestion", "question: First pet?, answer: fake-answer-rex"),
            (bank.Fields[0].Label, bank.Fields[0].Value.Reveal()));

        var server = export.Records[7];
        Assert.Equal(["host: hostName: 10.0.0.8, port: 22", "pinCode: 4321"], server.Fields.Select(f => $"{f.Label}: {f.Value.Reveal()}"));
        Assert.Null(export.Records[4].Password);
    }

    [Fact]
    public void PrintingARecordShowsNoSecret()
    {
        var export = KeeperReader.ReadFile(Fixture("keeper-export.json"));
        var printed = string.Join("\n", export.Records.Select(r => r.ToString() + string.Join(",", r.Fields) + string.Join(",", r.OneTimeCodes)));
        Assert.Contains("[secret sha256:", printed);
        foreach (var secret in Secrets) Assert.DoesNotContain(secret, printed);
    }

    [Fact]
    public void ReadsAKeeperCsvExport()
    {
        var export = KeeperReader.ReadFile(Fixture("keeper-export.csv"));
        Assert.Equal(KeeperFormat.Csv, export.Format);
        Assert.Empty(export.Problems);
        Assert.Equal(["GitHub (work)", "Bank, Old", "Wi-Fi at home", "Mail"], export.Records.Select(r => r.Title));

        var github = export.Records[0];
        Assert.Equal("Recovery codes are in the safe.\nAsk IT before rotating.", github.Notes!.Reveal()); // \n written out by Keeper
        Assert.StartsWith("otpauth://", Assert.Single(github.OneTimeCodes).Reveal());
        Assert.Equal("Recovery Email", Assert.Single(github.Fields).Label);

        var bank = export.Records[1];
        Assert.Equal("fake-\"quoted\"-0002", bank.Password!.Reveal());
        Assert.Equal("Line one\nLine two", bank.Notes!.Reveal());
        Assert.Equal(["Team Shared", "Finance"], bank.Folders);

        var wifi = export.Records[2];
        Assert.Null(wifi.Password);
        Assert.Empty(wifi.Folders);
        Assert.Equal("Key: fake-wifi-key-0003", wifi.Notes!.Reveal());

        // A "$oneTimeCode" field holding a bare base32 key.
        Assert.Equal("JBSW Y3DP EHPK 3PXP", Assert.Single(export.Records[3].OneTimeCodes).Reveal());
    }

    [Fact]
    public void CsvHeaderRowIsSkipped()
    {
        var export = KeeperReader.Parse(
            "Folder,Title,Login,Password,Website Address,Notes,Shared Folder,Custom Fields\r\n" +
            "Work,Jira,pat,fake-jira-0009,https://jira.example.com,,\r\n");
        Assert.Equal(KeeperFormat.Csv, export.Format);
        var record = Assert.Single(export.Records);
        Assert.Equal(("Jira", "fake-jira-0009"), (record.Title, record.Password!.Reveal()));
    }

    [Fact]
    public void CsvHeaderAfterABlankLineIsSkippedToo()
    {
        var export = KeeperReader.Parse(
            "\r\nFolder,Title,Login,Password,Website Address,Notes,Shared Folder,Custom Fields\r\n" +
            "Work,Jira,pat,fake-jira-0009,https://jira.example.com,,\r\n");
        Assert.Equal("Jira", Assert.Single(export.Records).Title);
    }

    [Fact]
    public void CsvRowsFollowRfc4180()
    {
        var rows = KeeperReader.CsvRows("a,\"b,c\",\"d\"\"e\"\r\n\"multi\nline\",,\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["a", "b,c", "d\"e"], rows[0]);
        Assert.Equal(["multi\nline", "", ""], rows[1]);
    }

    [Fact]
    public void AJsonArrayOfRecordsIsReadToo()
    {
        var export = KeeperReader.Parse("""[{"title":"Solo","password":"fake-solo-0010","custom_fields":{"Notes 2":"x"}}, 7]""");
        Assert.Equal("Solo", Assert.Single(export.Records).Title);
        Assert.Equal(["Record 2 isn't a record — left out."], export.Problems);
    }

    [Theory]
    [InlineData("""{"accounts":[]}""", "no \"records\" list")]
    [InlineData("""{"records": [ {"title": "x", "password": "fake-leak-0011" """, "isn't valid JSON")]
    [InlineData("just,two\nfake-leak-0011", "No row of the file looks like a Keeper record")]
    public void FilesThatAreNotKeeperExportsAreRefused(string text, string expected)
    {
        var error = Assert.Throws<KeeperFormatException>(() => KeeperReader.Parse(text));
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("fake-leak-0011", error.Message);
    }

    [Fact]
    public void AMissingFileIsRefused()
    {
        Assert.Throws<KeeperFormatException>(() => KeeperReader.ReadFile(_dir["missing.json"]));
    }

    // MARK: - The plan

    [Theory]
    [InlineData("GitHub (work)", "GITHUB_WORK")]
    [InlineData("Café Wi-Fi", "CAFE_WI-FI")]
    [InlineData("  AWS / prod.console  ", "AWS_PROD.CONSOLE")]
    [InlineData("日本の銀行", "KEEPER_RECORD")]
    [InlineData("---", "KEEPER_RECORD")]
    public void NamesComeFromTitles(string title, string expected)
    {
        Assert.Equal(expected, KeeperImportPlan.NameFor(title));
        Assert.True(CredentialVault.IsValidName(expected));
    }

    [Fact]
    public void LongTitlesLeaveRoomForSuffixes()
    {
        var name = KeeperImportPlan.NameFor(new string('a', 200));
        Assert.True(name.Length + "_TOTP_2".Length + KeeperImportPlan.KeepBothSuffix.Length <= CredentialVault.MaxNameLength);
        Assert.Equal(CredentialVault.MaxNameLength, KeeperImportPlan.Suffixed(new string('B', 90), "_NOTES").Length);
    }

    [Fact]
    public void PlanSplitsEachRecordIntoPasswordCodeAndNotes()
    {
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), Vault());
        Assert.Equal(8, plan.RecordCount);
        Assert.Equal(
            [
                ("GITHUB_WORK", VaultKind.Password), ("GITHUB_WORK_TOTP", VaultKind.OneTimeCode), ("GITHUB_WORK_NOTES", VaultKind.Other),
                ("OLD_BANK", VaultKind.Password), ("OLD_BANK_TOTP", VaultKind.OneTimeCode), ("OLD_BANK_NOTES", VaultKind.Other),
                ("WI-FI_AT_HOME_NOTES", VaultKind.Other),
                ("BROKEN_2FA", VaultKind.Password),
                ("GITHUB_WORK_2", VaultKind.Password), // a second, different "GitHub (work)"
                ("CAFE_SERVER", VaultKind.Password), ("CAFE_SERVER_NOTES", VaultKind.Other),
            ],
            plan.Items.Select(i => (i.Name, i.Kind)));
        Assert.All(plan.Items, i => Assert.Equal(KeeperItemStatus.New, i.Status));
        Assert.Equal(plan.Items.Count, plan.Items.Select(i => i.Id).Distinct().Count());

        var github = plan.Items[0];
        Assert.Equal(("pat@example.com", "https://github.com/login"), (github.Username, github.Url));
        Assert.Equal("Password for GitHub (work), from Keeper (folder Work)", github.Description);
        Assert.Equal(["keeper", "Work"], github.Tags);
        Assert.Equal("6 digits every 30 s · GitHub", plan.Items[1].Detail);
        Assert.Equal("8 digits every 60 s · Old Bank", plan.Items[4].Detail); // the issuer from the label
        Assert.Equal("notes and 1 field", plan.Items[2].Detail);
        Assert.Equal("Recovery codes are in the safe.\nAsk IT before rotating.\n\nRecovery Email: pat.backup@example.com", plan.Items[2].Value.Reveal());

        Assert.Equal(
            [
                "“Broken 2FA”: its one-time code couldn't be read (counter-based codes (HOTP) aren't supported — only time-based ones) — left out.",
                "“Empty card” has no password, one-time code or notes to bring — left out.",
                "“GitHub (work)” is in the export twice with the same password — brought in once.",
            ],
            plan.Problems);
    }

    [Fact]
    public void NotesCanStayBehind()
    {
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), Vault(), includeNotes: false);
        Assert.DoesNotContain(plan.Items, i => i.Kind == VaultKind.Other);
        Assert.Contains("“Wi-Fi at home” has no password or one-time code to bring — left out.", plan.Problems);
    }

    [Fact]
    public void PlanChecksNamesAgainstTheVault()
    {
        var vault = Vault();
        vault.Add("GITHUB_WORK", "fake-Gh-pass-0001", VaultKind.Password);   // the same value
        vault.Add("OLD_BANK", "an-older-bank-password", VaultKind.Password); // a different one
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        var github = plan.Items.Single(i => i.Name == "GITHUB_WORK");
        var bank = plan.Items.Single(i => i.Name == "OLD_BANK");
        Assert.Equal(KeeperItemStatus.AlreadyInVault, github.Status);
        Assert.Equal(KeeperItemStatus.NameTaken, bank.Status);

        Assert.Equal("Already in the vault", KeeperImportPlan.Outcome(github, OpenClawConflict.Replace));
        Assert.False(KeeperImportPlan.WouldImport(github, OpenClawConflict.Replace));
        Assert.Equal("OLD_BANK is taken — added as OLD_BANK_KEEPER", KeeperImportPlan.Outcome(bank, OpenClawConflict.KeepBoth));
        Assert.Equal("Replaces the vault's OLD_BANK", KeeperImportPlan.Outcome(bank, OpenClawConflict.Replace));
        Assert.Equal("OLD_BANK is taken — left out", KeeperImportPlan.Outcome(bank, OpenClawConflict.Skip));
        Assert.True(KeeperImportPlan.WouldImport(bank, OpenClawConflict.KeepBoth));
        Assert.False(KeeperImportPlan.WouldImport(bank, OpenClawConflict.Skip));
        Assert.Equal("New", KeeperImportPlan.Outcome(plan.Items.Single(i => i.Name == "OLD_BANK_TOTP"), OpenClawConflict.Skip));
    }

    // MARK: - Importing

    [Fact]
    public void ImportStoresPasswordsCodesAndNotes()
    {
        var vault = Vault();
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        var result = KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault);

        Assert.Equal(plan.Items.Select(i => i.Name), result.Added);
        Assert.Equal((5, 2, 4), (result.Passwords, result.OneTimeCodes, result.Notes));
        Assert.Equal("Brought in 5 passwords, 2 one-time codes and 4 sets of notes.", result.Summary);
        Assert.Equal(11, vault.All.Count);

        var github = vault.Entry("GITHUB_WORK")!;
        Assert.Equal((VaultKind.Password, VaultAccess.Ask, "pat@example.com"), (github.Kind, github.Access, github.Username));
        Assert.Equal(["keeper", "work"], github.Tags);
        Assert.Equal("fake-Gh-pass-0001", vault.Value(github.Id));
        Assert.Equal("Network: example-net\nKey: fake-wifi-key-0003", vault.Value(vault.Entry("WI-FI_AT_HOME_NOTES")!.Id));

        // The vault makes the codes: Google's example key for GitHub, and RFC 6238's SHA-256 key (8 digits, a minute each) for the bank.
        var totp = vault.Entry("GITHUB_WORK_TOTP")!;
        Assert.Equal(VaultKind.OneTimeCode, totp.Kind);
        Assert.True(TotpSecret.TryParse("JBSWY3DPEHPK3PXP", out var google, out _));
        Assert.Equal(google!.CodeAt(At).Code, vault.OneTimeCode(totp.Id)!.Value.Code);
        var bank = vault.Entry("OLD_BANK_TOTP")!;
        Assert.Equal("46119246", vault.OneTimeCode(bank.Id, DateTimeOffset.FromUnixTimeSeconds(119))!.Value.Code);
        // …and an agent's {{vault:OLD_BANK_TOTP}} becomes the code, never the secret.
        Assert.Equal(vault.OneTimeCode(bank.Id)!.Value.Code, ((VaultLookup.Value)vault.Lookup("OLD_BANK_TOTP")).Secret);
    }

    [Fact]
    public void ImportingTheSameExportTwiceChangesNothing()
    {
        var vault = Vault();
        var export = KeeperReader.ReadFile(Fixture("keeper-export.json"));
        var first = KeeperImportPlan.Build(export, vault);
        KeeperImporter.Import(first, first.Items.Select(i => i.Id), vault);
        var revision = vault.Revision;

        var again = KeeperImportPlan.Build(export, vault);
        Assert.All(again.Items, i => Assert.Equal(KeeperItemStatus.AlreadyInVault, i.Status));
        var result = KeeperImporter.Import(again, again.Items.Select(i => i.Id), vault);
        Assert.Empty(result.Added);
        Assert.Equal(11, result.AlreadyThere.Count);
        Assert.Equal("Nothing new was brought in. 11 were already in the vault.", result.Summary);
        Assert.Equal(11, vault.All.Count);
        Assert.Equal(revision, vault.Revision);
    }

    [Theory]
    [InlineData(OpenClawConflict.KeepBoth)]
    [InlineData(OpenClawConflict.Replace)]
    [InlineData(OpenClawConflict.Skip)]
    public void ATakenNameIsKeptReplacedOrSkipped(OpenClawConflict conflict)
    {
        var vault = Vault();
        var mine = vault.Add("OLD_BANK", "an-older-bank-password", VaultKind.Password, "Mine", access: VaultAccess.Allowed);
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        var bank = plan.Items.Single(i => i.Name == "OLD_BANK");
        var result = KeeperImporter.Import(plan, [bank.Id], vault, VaultAccess.Never, conflict);

        switch (conflict)
        {
            case OpenClawConflict.KeepBoth:
                Assert.Equal(["OLD_BANK_KEEPER"], result.Added);
                Assert.Equal("an-older-bank-password", vault.Value(mine.Id));
                Assert.Equal("fake-bank-pass-0002", vault.Value(vault.Entry("OLD_BANK_KEEPER")!.Id));
                Assert.Equal(VaultAccess.Never, vault.Entry("OLD_BANK_KEEPER")!.Access);
                break;
            case OpenClawConflict.Replace:
                Assert.Equal(["OLD_BANK"], result.Replaced);
                Assert.Equal("fake-bank-pass-0002", vault.Value(mine.Id));
                Assert.Equal(("pat1234", VaultAccess.Never), (vault.Entry("OLD_BANK")!.Username, vault.Entry("OLD_BANK")!.Access));
                Assert.Single(vault.All);
                Assert.Equal("Brought in 1 password. 1 credential was replaced.", result.Summary);
                break;
            default:
                Assert.Empty(result.Added);
                Assert.Equal("The vault already has OLD_BANK with a different value; kept that one.", result.Skipped["OLD_BANK"]);
                Assert.Equal("an-older-bank-password", vault.Value(mine.Id));
                Assert.Equal("Nothing new was brought in. 1 was left out.", result.Summary);
                break;
        }
    }

    [Fact]
    public void SameTitledRecordsKeepTheirCodesBesideTheirPasswords()
    {
        const string Second = "otpauth://totp/Gmail:two?secret=GEZDGNBVGY3TQOJQ";
        const string Third = "otpauth://totp/Gmail:three?secret=MFRGGZDFMZTWQ2LK";
        var export = KeeperReader.Parse($$$"""
            [
              {"title":"Gmail","password":"fake-gmail-A","custom_fields":{"$oneTimeCode":"otpauth://totp/Gmail:one?secret=JBSWY3DPEHPK3PXP","TFC:Keeper":"{{{Second}}}"}},
              {"title":"Gmail","password":"fake-gmail-B","custom_fields":{"$oneTimeCode":"{{{Third}}}"}}
            ]
            """);
        var plan = KeeperImportPlan.Build(export, Vault());
        Assert.Equal(["GMAIL", "GMAIL_TOTP", "GMAIL_TOTP_2", "GMAIL_2", "GMAIL_2_TOTP"], plan.Items.Select(i => i.Name));
        Assert.Equal(Second, plan.Items.Single(i => i.Name == "GMAIL_TOTP_2").Value.Reveal());
        Assert.Equal(Third, plan.Items.Single(i => i.Name == "GMAIL_2_TOTP").Value.Reveal());
        Assert.Empty(plan.Problems);
    }

    [Fact]
    public void TheKeepBothNameIsTheOneThePreviewPromised()
    {
        var vault = Vault();
        vault.Add("OLD_BANK", "an-older-bank-password", VaultKind.Password);
        vault.Add("OLD_BANK_KEEPER", "an-even-older-bank-password", VaultKind.Password);
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        var bank = plan.Items.Single(i => i.Name == "OLD_BANK");
        Assert.Equal("OLD_BANK is taken — added as OLD_BANK_KEEPER_2", KeeperImportPlan.Outcome(bank, OpenClawConflict.KeepBoth));
        var result = KeeperImporter.Import(plan, [bank.Id], vault);
        Assert.Equal(["OLD_BANK_KEEPER_2"], result.Added);

        // Planned again, the value is found where it was kept.
        var again = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault).Items.Single(i => i.Name == "OLD_BANK");
        Assert.Equal("Already in the vault as OLD_BANK_KEEPER_2", KeeperImportPlan.Outcome(again, OpenClawConflict.KeepBoth));
        Assert.False(KeeperImportPlan.WouldImport(again, OpenClawConflict.KeepBoth));
    }

    [Fact]
    public void ReplacingNeverLoosensAccess()
    {
        var vault = Vault();
        vault.Add("OLD_BANK", "an-older-bank-password", VaultKind.Password, access: VaultAccess.Never);
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        KeeperImporter.Import(plan, [plan.Items.Single(i => i.Name == "OLD_BANK").Id], vault, VaultAccess.Ask, OpenClawConflict.Replace);
        Assert.Equal(("fake-bank-pass-0002", VaultAccess.Never), (vault.Value(vault.Entry("OLD_BANK")!.Id), vault.Entry("OLD_BANK")!.Access));
    }

    [Fact]
    public void OnlyTheTickedItemsComeIn()
    {
        var vault = Vault();
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.csv")), vault);
        Assert.Equal(["GITHUB_WORK", "GITHUB_WORK_TOTP", "GITHUB_WORK_NOTES", "BANK_OLD", "BANK_OLD_NOTES", "WI-FI_AT_HOME_NOTES", "MAIL", "MAIL_TOTP"],
            plan.Items.Select(i => i.Name));
        var result = KeeperImporter.Import(plan, plan.Items.Where(i => i.Kind == VaultKind.OneTimeCode).Select(i => i.Id), vault);
        Assert.Equal(["GITHUB_WORK_TOTP", "MAIL_TOTP"], result.Added);
        Assert.Equal(["GITHUB_WORK_TOTP", "MAIL_TOTP"], vault.All.Select(e => e.Name));
        Assert.Equal(vault.OneTimeCode(vault.Entry("GITHUB_WORK_TOTP")!.Id), vault.OneTimeCode(vault.Entry("MAIL_TOTP")!.Id)); // same key, two spellings
    }

    [Fact]
    public void ImportSavesOnceAndAFailedSaveLeavesNothing()
    {
        var store = new CountingStore();
        var vault = Vault(store);
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        var changes = 0;
        vault.Changed += (_, _) => changes++;
        KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault);
        Assert.Equal(1, store.Saves); // one encryption for eleven credentials
        Assert.Equal(1, changes);

        var failing = new CountingStore { Fail = true };
        var broken = new CredentialVault(_dir["other"], failing);
        var error = Assert.Throws<VaultException>(() => KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), broken));
        Assert.Equal(VaultErrorKind.Storage, error.Kind);
        Assert.True(broken.IsEmpty);
        Assert.False(File.Exists(broken.MetadataPath));
    }

    [Fact]
    public void ACancelledImportLeavesNothing()
    {
        var vault = Vault();
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault, cancellationToken: cancel.Token));
        Assert.True(vault.IsEmpty);
    }

    [Fact]
    public void NoSecretReachesAnyText()
    {
        var vault = Vault();
        vault.Add("OLD_BANK", "an-older-bank-password", VaultKind.Password);
        var words = new StringBuilder();
        foreach (var file in new[] { "keeper-export.json", "keeper-export.csv" })
        {
            var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture(file)), vault);
            foreach (var item in plan.Items)
            {
                words.AppendLine(item.ToString()).AppendLine(item.Detail).AppendLine(item.Description).AppendJoin(",", item.Tags).AppendLine();
                foreach (var conflict in Enum.GetValues<OpenClawConflict>()) words.AppendLine(KeeperImportPlan.Outcome(item, conflict));
            }
            words.AppendJoin("\n", plan.Problems).AppendLine();
            var result = KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault, conflict: OpenClawConflict.Skip);
            words.AppendLine(result.ToString()).AppendLine(result.Summary).AppendJoin("\n", result.Skipped.Values).AppendLine();
        }
        words.Append(File.ReadAllText(vault.MetadataPath));
        var text = words.ToString();
        foreach (var secret in Secrets) Assert.DoesNotContain(secret, text);
    }

    // MARK: - Typed records (Keeper's "fields" / "custom" arrays)

    /// <summary>The Mac's "Typed record" (KeeperImportTests.swift): login, password, URL and code in "fields", a labelled field
    /// in "custom", and a file reference that is left out.</summary>
    private const string TypedExport = """
        {
          "records": [
            {
              "title": "Typed record",
              "$type": "login",
              "fields": [
                {"type": "login", "value": ["typed-user"]},
                {"type": "password", "value": ["fake-pass-3"]},
                {"type": "url", "value": ["https://typed.example.com"]},
                {"type": "oneTimeCode", "value": ["otpauth://totp/Typed:typed-user?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&algorithm=SHA512&period=60"]},
                {"type": "fileRef", "value": ["ignored-uid"]}
              ],
              "custom": [{"type": "text", "label": "Account number", "value": ["42"]}]
            }
          ]
        }
        """;

    [Fact]
    public void ReadsATypedRecord()
    {
        var export = KeeperReader.Parse(TypedExport);
        Assert.Empty(export.Problems);
        var typed = Assert.Single(export.Records);
        Assert.Equal(("Typed record", "login", "typed-user", "https://typed.example.com"), (typed.Title, typed.Type, typed.Login, typed.Url));
        Assert.Equal(CredentialVault.Fingerprint("fake-pass-3"), typed.Password!.Fingerprint);
        Assert.True(TotpSecret.TryParse(Assert.Single(typed.OneTimeCodes).Reveal(), out var code, out _));
        Assert.Equal((TotpAlgorithm.Sha512, 60), (code!.Algorithm, code.Period));
        var field = Assert.Single(typed.Fields); // the file reference is not a field
        Assert.Equal(("Account number", "42"), (field.Label, field.Value.Reveal()));
    }

    [Fact]
    public void ATypedRecordComesInAsPasswordCodeAndNotes()
    {
        var vault = Vault();
        var plan = KeeperImportPlan.Build(KeeperReader.Parse(TypedExport), vault);
        Assert.Equal([("TYPED_RECORD", VaultKind.Password), ("TYPED_RECORD_TOTP", VaultKind.OneTimeCode), ("TYPED_RECORD_NOTES", VaultKind.Other)],
            plan.Items.Select(i => (i.Name, i.Kind)));
        Assert.Equal("Account number: 42", plan.Items[2].Value.Reveal());
        Assert.Equal("6 digits every 60 s · Typed", plan.Items[1].Detail);
        var result = KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault);
        Assert.Equal(["TYPED_RECORD", "TYPED_RECORD_TOTP", "TYPED_RECORD_NOTES"], result.Added);
        Assert.Equal(("typed-user", "https://typed.example.com"), (vault.Entry("TYPED_RECORD")!.Username, vault.Entry("TYPED_RECORD")!.Url));
        Assert.Equal("fake-pass-3", vault.Value(vault.Entry("TYPED_RECORD")!.Id));

        var words = string.Join("\n", plan.Items.Select(i => i.ToString() + i.Detail + i.Description)) + result.Summary + File.ReadAllText(vault.MetadataPath);
        Assert.DoesNotContain("fake-pass-3", words);
        Assert.DoesNotContain("GEZDGNBVGY3TQOJQ", words);
    }

    // MARK: - The same credential under another name

    [Fact]
    public void AReusedPasswordOnAnotherSiteIsNotADuplicate()
    {
        // KeeperImportTests.testAReusedPasswordOnAnotherSiteIsNotADuplicate
        var vault = Vault();
        vault.Add("NETFLIX", "reused-pass", VaultKind.Password, username: "me@example.com");
        var export = KeeperReader.Parse("""
            [
              {"title":"Hulu","login":"me@example.com","password":"reused-pass"},
              {"title":"Netflix","login":"me@example.com","password":"reused-pass"}
            ]
            """);
        var plan = KeeperImportPlan.Build(export, vault);
        Assert.Equal([("HULU", KeeperItemStatus.New), ("NETFLIX", KeeperItemStatus.AlreadyInVault)], plan.Items.Select(i => (i.Name, i.Status)));
        Assert.Equal("Already in the vault", KeeperImportPlan.Outcome(plan.Items[1], OpenClawConflict.KeepBoth));
    }

    [Fact]
    public void TheSameLoginForTheSameSiteUnderAnotherNameIsAlreadyThere()
    {
        var vault = Vault();
        vault.Add("MAIL", "fake-mail-pass", VaultKind.Password, username: "Pat@Example.com", url: "https://mail.example.com");
        var export = KeeperReader.Parse("""
            [
              {"title":"Webmail","login":"pat@example.com","password":"fake-mail-pass","login_url":"https://mail.example.com",
               "custom_fields":{"$oneTimeCode":"otpauth://totp/Mail:pat?secret=JBSWY3DPEHPK3PXP"}},
              {"title":"Other webmail","login":"someone-else@example.com","password":"fake-mail-pass","login_url":"https://mail.example.com"}
            ]
            """);
        var plan = KeeperImportPlan.Build(export, vault);
        Assert.Equal(
            [("MAIL", KeeperItemStatus.AlreadyInVault), ("MAIL_TOTP", KeeperItemStatus.New), ("OTHER_WEBMAIL", KeeperItemStatus.New)],
            plan.Items.Select(i => (i.Name, i.Status)));
        Assert.Equal("Already in the vault as MAIL", KeeperImportPlan.Outcome(plan.Items[0], OpenClawConflict.KeepBoth));
        Assert.False(KeeperImportPlan.WouldImport(plan.Items[0], OpenClawConflict.Replace));

        // The code comes in beside the password it belongs to; the password isn't stored twice.
        var result = KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault);
        Assert.Equal(["MAIL_TOTP", "OTHER_WEBMAIL"], result.Added);
        Assert.Equal(["MAIL"], result.AlreadyThere);
        Assert.Null(vault.Entry("WEBMAIL"));
        // Planned again, everything is where it was put.
        Assert.All(KeeperImportPlan.Build(export, vault).Items, i => Assert.Equal(KeeperItemStatus.AlreadyInVault, i.Status));

        // A name with a number counts as the same site too ("Gmail" → GMAIL_2).
        vault.Add("GMAIL_2", "fake-gmail", VaultKind.Password);
        var gmail = KeeperImportPlan.Build(KeeperReader.Parse("""[{"title":"Gmail","password":"fake-gmail"}]"""), vault);
        Assert.Equal(("GMAIL_2", KeeperItemStatus.AlreadyInVault), (gmail.Items[0].Name, gmail.Items[0].Status));
    }

    // MARK: - Agent access

    [Fact]
    public void NotesAreKeptFromTheAgent()
    {
        var vault = Vault();
        var plan = KeeperImportPlan.Build(KeeperReader.ReadFile(Fixture("keeper-export.json")), vault);
        KeeperImporter.Import(plan, plan.Items.Select(i => i.Id), vault, VaultAccess.Allowed);

        var notes = vault.All.Where(e => e.Name.EndsWith("_NOTES", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, notes.Count);
        Assert.All(notes, e => Assert.Equal(VaultAccess.Never, e.Access));
        Assert.All(notes, e => Assert.EndsWith("— kept from the agent", e.Description));
        Assert.All(vault.All.Except(notes), e => Assert.Equal(VaultAccess.Allowed, e.Access));
        // They are not offered to the model at all.
        Assert.DoesNotContain("_NOTES", VaultPrompt.Section(vault.All));
    }

    private sealed class CountingStore : ISecretBlobStore
    {
        private byte[]? _data;
        public int Saves { get; private set; }
        public bool Fail { get; init; }

        public byte[]? Load() => _data;

        public void Save(byte[] data)
        {
            if (Fail) throw new IOException("disk full");
            Saves++;
            _data = data;
        }
    }
}
