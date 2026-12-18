using System.Globalization;
using System.Text;

namespace Vision.Core;

// MARK: - Bringing a Keeper export into the vault
//
// Each Keeper record becomes up to three credentials, named after its title:
//   GITHUB        the password (with the login and website as username and URL)
//   GITHUB_TOTP   the two-factor secret, a One-time code credential: the vault makes the current code from it
//   GITHUB_NOTES  the notes and custom fields (security questions, PINs, recovery codes), encrypted like the rest, and kept
//                 from the agent (Never) whatever access the import gives the others: they are for the user's eyes
// The plan is shown first; the import then adds what the user ticked in one save. Duplicates are matched by name:
// the same value already under that name is left alone, a different one is kept, replaced or skipped as the user
// chose. A password the vault already holds for the same login and the same site under another name (MAIL for a record
// called "Webmail") is that credential: nothing new is added, and the record's code and notes go beside it (MAIL_TOTP).
// A password reused on another site is a different credential and still comes in. Values are never logged, shown or
// written anywhere but the vault.

/// <summary>Where a planned credential stands against the vault as it is now.</summary>
public enum KeeperItemStatus
{
    /// <summary>No credential has its name.</summary>
    New,
    /// <summary>The vault already holds this exact value under this name.</summary>
    AlreadyInVault,
    /// <summary>The name is taken by a different value.</summary>
    NameTaken,
}

/// <summary>One credential the import would add.</summary>
public sealed record KeeperImportItem
{
    /// <summary>Stable within a plan: "record index:part".</summary>
    public required string Id { get; init; }
    public required string RecordTitle { get; init; }
    /// <summary>The vault name it would get.</summary>
    public required string Name { get; init; }
    public required VaultKind Kind { get; init; }
    public required SecretText Value { get; init; }
    public string? Username { get; init; }
    public string? Url { get; init; }
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    /// <summary>What it holds, without the secret: "pat@example.com", "6 digits every 30 s", "notes and 2 fields".</summary>
    public string Detail { get; init; } = "";
    public KeeperItemStatus Status { get; init; }
    /// <summary>When the name is taken: the name it would be kept under alongside the vault's (null when every one
    /// the import tries is taken too).</summary>
    public string? KeepBothName { get; init; }
    /// <summary>An earlier import already kept this value under <see cref="KeepBothName"/>.</summary>
    public bool KeptBefore { get; init; }
    /// <summary>The vault already holds this password for the same login and site under another name (<see cref="Name"/>).</summary>
    public bool SameSiteMatch { get; init; }
}

/// <summary>What an export would bring, credential by credential, checked against the vault.</summary>
public sealed record KeeperImportPlan
{
    public KeeperFormat Format { get; init; }
    public int RecordCount { get; init; }
    public IReadOnlyList<KeeperImportItem> Items { get; init; } = [];
    /// <summary>Records or parts left out, and why — never a value.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>The suffix a credential gets when its name is taken and both are kept.</summary>
    public const string KeepBothSuffix = "_KEEPER";

    /// <summary>Work out what <paramref name="export"/> would add to <paramref name="vault"/>. With
    /// <paramref name="includeNotes"/> off, notes and custom fields stay behind.</summary>
    public static KeeperImportPlan Build(KeeperExport export, CredentialVault vault, bool includeNotes = true)
    {
        var items = new List<KeeperImportItem>();
        var problems = new List<string>(export.Problems);
        // Names this plan has handed out, with the fingerprint each holds; and the base names each title has led to.
        // Two records called "Gmail" become GMAIL (GMAIL_TOTP, …) and GMAIL_2 (GMAIL_2_TOTP, …), so a password and its
        // code always share a base — and the same record exported twice comes in once.
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var basesByTitle = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        // The vault's entries by value, read once (the plan is made again on every change of the preview's options).
        var byFingerprint = vault.All.ToLookup(e => e.Fingerprint, StringComparer.Ordinal);
        var index = 0;
        foreach (var record in export.Records)
        {
            index++;
            var title = Title(record, index);
            var baseName = NameFor(title);
            var tags = new List<string> { "keeper" };
            tags.AddRange(record.Folders);
            var where = record.Folders.Count == 0 ? "" : $" (folder {string.Join(", ", record.Folders)})";
            var reported = problems.Count;

            // What this record brings, each part with the suffix its name gets.
            var parts = new List<(string Part, string Suffix, VaultKind Kind, SecretText Value, string Description, string Detail)>();
            if (record.Password is { Length: > 0 } password)
                parts.Add(("password", "", VaultKind.Password, password, $"Password for {title}, from Keeper{where}", record.Login ?? "password"));
            var codeNumber = 0;
            foreach (var code in record.OneTimeCodes)
            {
                if (!TotpSecret.TryParse(code.Reveal(), out var secret, out var problem))
                {
                    problems.Add($"“{title}”: its one-time code couldn't be read ({Lower(problem!)}) — left out.");
                    continue;
                }
                codeNumber++;
                var detail = $"{secret!.Digits} digits every {secret.Period} s" + (secret.Issuer is { } issuer ? $" · {issuer}" : "");
                parts.Add(($"totp{codeNumber}", codeNumber == 1 ? "_TOTP" : $"_TOTP_{codeNumber}", VaultKind.OneTimeCode,
                    new SecretText(code.Reveal().Trim()), $"Two-factor code for {title}, from Keeper{where}", detail));
            }
            if (includeNotes && NotesText(record) is { Length: > 0 } notes)
            {
                var what = new List<string>();
                if (record.Notes is { Length: > 0 }) what.Add("notes");
                if (record.Fields.Count > 0) what.Add(record.Fields.Count == 1 ? "1 field" : $"{record.Fields.Count} fields");
                parts.Add(("notes", "_NOTES", VaultKind.Other, new SecretText(notes), $"Notes for {title}, from Keeper{where} — kept from the agent",
                    string.Join(" and ", what)));
            }

            // A part an earlier record with this title already brought, value and all, comes in once.
            if (!basesByTitle.TryGetValue(baseName, out var earlier)) basesByTitle[baseName] = earlier = [];
            var duplicates = parts.Where(p => earlier.Any(b => taken.TryGetValue(Suffixed(b, p.Suffix), out var held) && held == p.Value.Fingerprint)).ToList();
            foreach (var p in duplicates)
            {
                problems.Add($"“{title}” is in the export twice with the same {Words(p.Kind)} — brought in once.");
                parts.Remove(p);
            }
            if (parts.Count == 0)
            {
                if (problems.Count == reported)
                    problems.Add($"“{title}” has no password{(includeNotes ? ", one-time code or notes" : " or one-time code")} to bring — left out.");
                continue;
            }

            // The same password and login the vault already has for this site under another name: that credential is this
            // record's, and its code and notes go beside it. (Not when this plan already handed that name out.)
            var same = parts.Where(p => p.Part == "password").Select(p => SameCredential(byFingerprint[p.Value.Fingerprint], record, baseName))
                .FirstOrDefault(e => e is not null);
            // Already brought in under the record's own names (an earlier import): those stay its names, so its code isn't added twice.
            if (same is not null && !string.Equals(same.Name, baseName, StringComparison.OrdinalIgnoreCase)
                && parts.Any(p => vault.Entry(Suffixed(baseName, p.Suffix)) is { } held && held.Fingerprint == p.Value.Fingerprint))
                same = null;
            if (same is not null && parts.Any(p => taken.ContainsKey(Suffixed(same.Name, p.Suffix)))) same = null;
            // The record's base name: the first of GMAIL, GMAIL_2, … none of whose names this plan has handed out.
            var unique = same?.Name ?? baseName;
            for (var n = 2; same is null && parts.Any(p => taken.ContainsKey(Suffixed(unique, p.Suffix))); n++) unique = Suffixed(baseName, $"_{n}");
            var sameSite = same is not null && !string.Equals(same.Name, baseName, StringComparison.OrdinalIgnoreCase);
            earlier.Add(unique);
            foreach (var p in parts)
            {
                var name = Suffixed(unique, p.Suffix);
                var fingerprint = p.Value.Fingerprint;
                taken[name] = fingerprint;
                var existing = vault.Entry(name);
                var keepBoth = existing is null || existing.Fingerprint == fingerprint ? null : FreeKeepBothName(vault, name, fingerprint);
                items.Add(new KeeperImportItem
                {
                    Id = $"{index}:{p.Part}",
                    RecordTitle = title,
                    Name = name,
                    Kind = p.Kind,
                    Value = p.Value,
                    Username = record.Login,
                    Url = record.Url,
                    Description = p.Description,
                    Tags = tags,
                    Detail = p.Detail,
                    Status = existing is null ? KeeperItemStatus.New
                        : existing.Fingerprint == fingerprint ? KeeperItemStatus.AlreadyInVault
                        : KeeperItemStatus.NameTaken,
                    KeepBothName = keepBoth,
                    KeptBefore = keepBoth is not null && vault.Entry(keepBoth) is { } kept && kept.Fingerprint == fingerprint,
                    SameSiteMatch = sameSite && p.Part == "password",
                });
            }
        }
        return new KeeperImportPlan { Format = export.Format, RecordCount = export.Records.Count, Items = items, Problems = problems };
    }

    /// <summary>The vault's credential that is the same as a record's password: the same value and login (case aside) for the
    /// same site — the same URL, or the name the record's title gives (GITHUB_WORK, or GITHUB_WORK_2). Null when there is none:
    /// a password reused on another site is a different credential. The record's own name comes first, then its numbered names,
    /// then a match by URL; a copy an earlier import kept beside a taken name (NAME_KEEPER) is left to
    /// <see cref="KeeperImportItem.KeptBefore"/>.</summary>
    private static VaultEntry? SameCredential(IEnumerable<VaultEntry> sameValue, KeeperRecord record, string baseName) =>
        sameValue.Where(e => string.Equals(e.Username ?? "", record.Login ?? "", StringComparison.OrdinalIgnoreCase)
                             && !e.Name.StartsWith(baseName + KeepBothSuffix, StringComparison.OrdinalIgnoreCase)
                             && SameSite(e, record.Url, baseName))
            .OrderBy(e => string.Equals(e.Name, baseName, StringComparison.OrdinalIgnoreCase) ? 0
                          : e.Name.StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .FirstOrDefault();

    /// <summary>Whether <paramref name="entry"/> is for the site a record is: both have the same URL, or its name is the one the
    /// record's title gives, or that name with a number ("GITHUB_WORK_2").</summary>
    internal static bool SameSite(VaultEntry entry, string? url, string baseName)
    {
        if (entry.Url is { Length: > 0 } a && url is { Length: > 0 } b && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(entry.Name, baseName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!entry.Name.StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = entry.Name[(baseName.Length + 1)..];
        return suffix.Length > 0 && suffix.All(char.IsAsciiDigit);
    }

    /// <summary>Whether importing <paramref name="item"/> would change the vault, given what to do with a taken name.</summary>
    public static bool WouldImport(KeeperImportItem item, OpenClawConflict conflict) => item.Status switch
    {
        KeeperItemStatus.New => true,
        KeeperItemStatus.NameTaken => conflict == OpenClawConflict.Replace
                                      || conflict == OpenClawConflict.KeepBoth && item.KeepBothName is not null && !item.KeptBefore,
        _ => false,
    };

    /// <summary>What will happen to <paramref name="item"/>, in a few words for the preview.</summary>
    public static string Outcome(KeeperImportItem item, OpenClawConflict conflict) => item.Status switch
    {
        KeeperItemStatus.New => "New",
        KeeperItemStatus.AlreadyInVault => item.SameSiteMatch ? $"Already in the vault as {item.Name}" : "Already in the vault",
        _ => conflict switch
        {
            OpenClawConflict.Replace => $"Replaces the vault's {item.Name}",
            OpenClawConflict.Skip => $"{item.Name} is taken — left out",
            _ when item.KeepBothName is null => $"{item.Name} is taken, and so are its other names — left out",
            _ when item.KeptBefore => $"Already in the vault as {item.KeepBothName}",
            _ => $"{item.Name} is taken — added as {item.KeepBothName}",
        },
    };

    /// <summary>The <paramref name="attempt"/>th name a credential is kept under when its own is taken: NAME_KEEPER,
    /// then NAME_KEEPER_2, NAME_KEEPER_3, ….</summary>
    internal static string KeepBothNameFor(string name, int attempt) =>
        Suffixed(name, attempt == 1 ? KeepBothSuffix : $"{KeepBothSuffix}_{attempt}");

    /// <summary>How many keep-both names the import tries before it gives up on a credential.</summary>
    internal const int KeepBothAttempts = 5;

    /// <summary>The first keep-both name that is free in <paramref name="vault"/> or already holds this value (the import
    /// then has nothing to add); null when all are taken.</summary>
    private static string? FreeKeepBothName(CredentialVault vault, string name, string fingerprint)
    {
        for (var attempt = 1; attempt <= KeepBothAttempts; attempt++)
        {
            var candidate = KeepBothNameFor(name, attempt);
            if (vault.Entry(candidate) is not { } held || held.Fingerprint == fingerprint) return candidate;
        }
        return null;
    }

    /// <summary>A vault name from a record title: ASCII letters and digits in capitals, everything else one underscore
    /// ("GitHub (work)" → GITHUB_WORK, "Café Wi-Fi" → CAFE_WI-FI). Room is left for the _TOTP_2/_NOTES/_KEEPER suffixes.</summary>
    public static string NameFor(string title)
    {
        var plain = new StringBuilder();
        foreach (var c in title.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.') plain.Append(char.ToUpperInvariant(c));
            else if (plain.Length > 0 && plain[^1] != '_') plain.Append('_');
        }
        var name = plain.ToString().Trim('_', '-', '.');
        if (name.Length == 0) name = "KEEPER_RECORD";
        const int room = CredentialVault.MaxNameLength - 24;
        return name.Length > room ? name[..room].TrimEnd('_', '-', '.') : name;
    }

    /// <summary><paramref name="name"/> + <paramref name="suffix"/>, shortened to fit the vault's name limit.</summary>
    internal static string Suffixed(string name, string suffix)
    {
        var head = name.Length + suffix.Length > CredentialVault.MaxNameLength ? name[..(CredentialVault.MaxNameLength - suffix.Length)] : name;
        return head + suffix;
    }

    private static string Title(KeeperRecord record, int index)
    {
        if (record.Title.Trim() is { Length: > 0 } title) return title;
        if (record.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0) return uri.Host;
        return record.Login ?? $"Record {index}";
    }

    /// <summary>The notes, then each custom field as "Label: value" — what goes in NAME_NOTES.</summary>
    private static string NotesText(KeeperRecord record)
    {
        var lines = new List<string>();
        if (record.Notes is { Length: > 0 } notes) lines.Add(notes.Reveal().Trim());
        if (record.Fields.Count > 0)
        {
            if (lines.Count > 0) lines.Add("");
            lines.AddRange(record.Fields.Select(f => $"{f.Label}: {f.Value.Reveal()}"));
        }
        return string.Join("\n", lines).Trim();
    }

    private static string Words(VaultKind kind) => kind switch
    {
        VaultKind.Password => "password",
        VaultKind.OneTimeCode => "one-time code",
        _ => "notes",
    };

    private static string Lower(string sentence) =>
        sentence.Length == 0 ? sentence : char.ToLowerInvariant(sentence[0]) + sentence[1..].TrimEnd('.');
}

/// <summary>What an import did. Names only — never a value.</summary>
public sealed record KeeperImportResult
{
    /// <summary>Names added (including under a new name when the first was taken).</summary>
    public IReadOnlyList<string> Added { get; init; } = [];
    /// <summary>Names whose value the import replaced.</summary>
    public IReadOnlyList<string> Replaced { get; init; } = [];
    /// <summary>Names the vault already held with the same value.</summary>
    public IReadOnlyList<string> AlreadyThere { get; init; } = [];
    /// <summary>Name → why it was left out.</summary>
    public IReadOnlyDictionary<string, string> Skipped { get; init; } = new Dictionary<string, string>();
    public int Passwords { get; init; }
    public int OneTimeCodes { get; init; }
    public int Notes { get; init; }

    /// <summary>"Brought in 12 passwords, 4 one-time codes and 3 notes. 2 were already in the vault; 1 was left out."</summary>
    public string Summary
    {
        get
        {
            static string N(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
            var kinds = new[] { (Passwords, "password", "passwords"), (OneTimeCodes, "one-time code", "one-time codes"), (Notes, "set of notes", "sets of notes") }
                .Where(k => k.Item1 > 0).Select(k => N(k.Item1, k.Item2, k.Item3)).ToList();
            var text = kinds.Count == 0 ? "Nothing new was brought in."
                : "Brought in " + (kinds.Count == 1 ? kinds[0] : string.Join(", ", kinds[..^1]) + " and " + kinds[^1]) + ".";
            if (Replaced.Count > 0) text += $" {N(Replaced.Count, "credential was", "credentials were")} replaced.";
            var after = new List<string>();
            if (AlreadyThere.Count > 0) after.Add($"{N(AlreadyThere.Count, "was", "were")} already in the vault");
            if (Skipped.Count > 0) after.Add($"{N(Skipped.Count, "was", "were")} left out");
            if (after.Count > 0) text += " " + string.Join("; ", after) + ".";
            return text;
        }
    }
}

public static class KeeperImporter
{
    /// <summary>Add the ticked items of <paramref name="plan"/> to <paramref name="vault"/> in one save. Each is checked
    /// against the vault again (it may have changed since the plan was made). One credential the vault refuses is
    /// noted and the rest go on; if the vault can't be saved at all, nothing is added and that error is thrown.</summary>
    /// <exception cref="VaultException">The vault couldn't be saved.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; nothing was added.</exception>
    public static KeeperImportResult Import(KeeperImportPlan plan, IEnumerable<string> selectedIds, CredentialVault vault,
                                            VaultAccess access = VaultAccess.Ask, OpenClawConflict conflict = OpenClawConflict.KeepBoth,
                                            CancellationToken cancellationToken = default)
    {
        var chosen = selectedIds.ToHashSet(StringComparer.Ordinal);
        var added = new List<string>();
        var replaced = new List<string>();
        var already = new List<string>();
        var skipped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var landed = new List<KeeperImportItem>();
        vault.Batch(() =>
        {
            foreach (var item in plan.Items.Where(i => chosen.Contains(i.Id)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    switch (Add(vault, item, access, conflict, out var name, out var reason))
                    {
                        case Outcome.Added:
                            added.Add(name!);
                            landed.Add(item);
                            break;
                        case Outcome.Replaced:
                            replaced.Add(name!);
                            landed.Add(item);
                            break;
                        case Outcome.AlreadyThere:
                            already.Add(item.Name);
                            break;
                        default:
                            skipped[item.Name] = reason!;
                            break;
                    }
                }
                catch (VaultException error) when (error.Kind is not VaultErrorKind.Storage)
                {
                    // A name or value the vault refuses: that credential's problem, not the import's.
                    skipped[item.Name] = error.Message;
                }
            }
        });
        return new KeeperImportResult
        {
            Added = added,
            Replaced = replaced,
            AlreadyThere = already,
            Skipped = skipped,
            Passwords = landed.Count(i => i.Kind == VaultKind.Password),
            OneTimeCodes = landed.Count(i => i.Kind == VaultKind.OneTimeCode),
            Notes = landed.Count(i => i.Kind == VaultKind.Other),
        };
    }

    private enum Outcome { Added, Replaced, AlreadyThere, Skipped }

    /// <summary>Whether a planned credential is a record's notes and custom fields (NAME_NOTES): those are for the user's eyes,
    /// and the agent never gets them, whatever access the import gives the rest.</summary>
    public static bool IsNotes(KeeperImportItem item) => item.Kind == VaultKind.Other && item.Id.EndsWith(":notes", StringComparison.Ordinal);

    private static Outcome Add(CredentialVault vault, KeeperImportItem item, VaultAccess access, OpenClawConflict conflict,
                               out string? name, out string? reason)
    {
        if (IsNotes(item)) access = VaultAccess.Never;
        name = item.Name;
        reason = null;
        var value = item.Value.Reveal();
        var fingerprint = item.Value.Fingerprint;
        for (var attempt = 0; attempt <= KeeperImportPlan.KeepBothAttempts; attempt++)
        {
            if (attempt > 0) name = KeeperImportPlan.KeepBothNameFor(item.Name, attempt);
            var existing = vault.Entry(name);
            if (existing is not null)
            {
                // The same value under this name (or under the name an earlier import kept it as): nothing to do.
                if (existing.Fingerprint == fingerprint) return Outcome.AlreadyThere;
                if (conflict == OpenClawConflict.Skip) return Skip($"The vault already has {name} with a different value; kept that one.", out reason);
                if (conflict == OpenClawConflict.Replace && !vault.IsSessionOnly(existing.Id))
                {
                    vault.Update(existing with
                    {
                        Kind = item.Kind,
                        Description = item.Description,
                        Tags = item.Tags,
                        Username = item.Username,
                        Url = item.Url,
                        // The stricter of the two: replacing a value never makes a credential the user withheld usable.
                        Access = (VaultAccess)Math.Max((int)existing.Access, (int)access),
                    }, value);
                    return Outcome.Replaced;
                }
                continue;
            }
            vault.Add(name, value, item.Kind, item.Description, item.Tags, item.Username, item.Url, access);
            return Outcome.Added;
        }
        return Skip($"{item.Name} and the names it could be kept under are all taken.", out reason);
    }

    private static Outcome Skip(string why, out string? reason)
    {
        reason = why;
        return Outcome.Skipped;
    }
}
