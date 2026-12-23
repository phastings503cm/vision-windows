using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Backup & export: everything the harness holds, in one folder
//
// Settings › General › Backup & Export → "Export Everything…" writes a timestamped folder (and a zip beside it)
// containing the data folder — chats, skills, harness memory, the credential vault, automations, the task queue,
// attachments, checkpoints — the Windows Credential Manager names the app uses (as labels only, never values), the
// settings file, and the durable parts of an OpenClaw install (skills, memory, config and its secret file names).
//
// OpenClaw's caches (sessions, browser profile, node_modules, tmp, media, logs) are deliberately excluded: they are not
// state, they are exhaust. A manifest.json records every section's file count and size, and anything that couldn't be
// read. The backup holds the vault's encrypted file as it is — under this account's DPAPI it reads back only on this
// PC and account, which is what makes it safe to keep a copy — so keep it somewhere safe regardless.
//
// The same shape and the same words as Vision for macOS (BackupExport.swift / BackupImport.swift), adapted to where
// Windows keeps things.

public static class BackupExport
{
    public sealed record Section(string Name, int Files, long Bytes, string? Note = null);

    public sealed record Manifest(DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, IReadOnlyList<Section> Sections,
                                  IReadOnlyList<string> Errors, long TotalBytes, string? ZippedPath);

    /// <summary>What a restore can bring in; the same modules as the Mac.</summary>
    public enum Module { Chats, Skills, Memory, Automations, OtherData, Settings, Secrets, OpenClaw }

    public static string Label(this Module module) => module switch
    {
        Module.Chats => "Chats and archive",
        Module.Skills => "Skills",
        Module.Memory => "Memory",
        Module.Automations => "Automations and task queue",
        Module.OtherData => "Everything else in the data folder",
        Module.Settings => "Settings and model routes",
        Module.Secrets => "Secrets (API keys, vault)",
        Module.OpenClaw => "OpenClaw (~/.openclaw)",
        _ => module.ToString(),
    };

    /// <summary>OpenClaw's folders that are state rather than cache.</summary>
    internal static readonly IReadOnlyList<string> OpenClawState =
        ["skills", "memory", "secrets", "credentials", "cron", "tasks", "flows", "agents", "workspace"];

    /// <summary>OpenClaw's folders that are exhaust, never copied.</summary>
    internal static readonly HashSet<string> OpenClawCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sessions", "browser", "node_modules", "tmp", "media", "logs", "cache", ".cache", "npm",
    };

    /// <summary>Where OpenClaw keeps its install on this PC (the same places the importer looks).</summary>
    public static string? OpenClawHome()
    {
        foreach (var name in new[] { ".openclaw", ".clawdbot", ".moltbot" })
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), name);
            if (Directory.Exists(path)) return path;
        }
        var state = Environment.GetEnvironmentVariable("OPENCLAW_STATE_DIR");
        return !string.IsNullOrWhiteSpace(state) && Directory.Exists(state) ? state : null;
    }

    /// <summary>
    /// Run the export. Returns the manifest; the folder sits under <paramref name="destination"/> named
    /// <c>Vision-Backup-&lt;timestamp&gt;</c>, with a <c>.zip</c> beside it when <paramref name="zip"/> is on.
    /// </summary>
    public static Manifest ExportEverything(string destination, string? dataFolder = null, bool includeOpenClaw = true,
                                            bool zip = true)
    {
        var started = DateTimeOffset.Now;
        var sections = new List<Section>();
        var errors = new List<string>();
        var root = dataFolder ?? AppPaths.Root;
        var stamp = started.ToString("yyyy-MM-dd-HHmm");
        Directory.CreateDirectory(destination);
        var folder = Path.Combine(destination, "Vision-Backup-" + stamp);
        // A second export in the same minute gets its own folder rather than mixing into the first.
        for (var n = 2; Directory.Exists(folder); n++) folder = Path.Combine(destination, $"Vision-Backup-{stamp}-{n}");
        Directory.CreateDirectory(folder);

        long total = 0;

        Section Copy(string name, string from, string to, Func<string, bool>? filter = null)
        {
            if (!Directory.Exists(from) && !File.Exists(from))
            {
                var missing = new Section(name, 0, 0, "not on this PC");
                sections.Add(missing);
                return missing;
            }
            var files = 0;
            long bytes = 0;
            try
            {
                if (File.Exists(from))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, overwrite: true);
                    files = 1;
                    bytes = new FileInfo(to).Length;
                }
                else
                {
                    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                    {
                        var relative = Path.GetRelativePath(from, file);
                        if (filter is not null && !filter(relative)) continue;
                        // Without the clips the agents recorded on the way, which can be gigabytes. (The ones on a card are kept beside them.)
                        if (Path.GetDirectoryName(file) is { } parent && WorkFiles.IsTakes(parent)) continue;
                        var target = Path.Combine(to, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(file, target, overwrite: true);
                        files++;
                        bytes += new FileInfo(target).Length;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: {error.Message}");
            }
            var section = new Section(name, files, bytes, null);
            sections.Add(section);
            total += bytes;
            return section;
        }

        // The data folder, module by module so the manifest says what is where.
        Copy("Chats and prompts", Path.Combine(root, "conversations"), Path.Combine(folder, "data", "conversations"));
        Copy("Chat archive", Path.Combine(root, "archive"), Path.Combine(folder, "data", "archive"));
        Copy("Prompt timelines", Path.Combine(root, "prompt-timeline"), Path.Combine(folder, "data", "prompt-timeline"));
        Copy("Skills", Path.Combine(root, "skills"), Path.Combine(folder, "data", "skills"));
        Copy("Skill drafts", Path.Combine(root, "skill-drafts"), Path.Combine(folder, "data", "skill-drafts"));
        Copy("Harness memory (MEMORY.md)", Path.Combine(root, "MEMORY.md"), Path.Combine(folder, "data", "MEMORY.md"));
        Copy("Harness memory (daily logs)", Path.Combine(root, "memory"), Path.Combine(folder, "data", "memory"));
        Copy("Remembered notes", Path.Combine(root, "memories.jsonl"), Path.Combine(folder, "data", "memories.jsonl"));
        Copy("Automations", Path.Combine(root, "automations.json"), Path.Combine(folder, "data", "automations.json"));
        Copy("Task queue", Path.Combine(root, "task-queue.json"), Path.Combine(folder, "data", "task-queue.json"));
        Copy("Attachments", Path.Combine(root, "attachments"), Path.Combine(folder, "data", "attachments"));
        Copy("Checkpoints", Path.Combine(root, "checkpoints"), Path.Combine(folder, "data", "checkpoints"));
        Copy("Agents", Path.Combine(root, "agents"), Path.Combine(folder, "data", "agents"));
        Copy("Instructions", Path.Combine(root, "instructions"), Path.Combine(folder, "data", "instructions"));
        Copy("Project notes", Path.Combine(root, "project-notes"), Path.Combine(folder, "data", "project-notes"));
        Copy("Vault (encrypted)", Path.Combine(root, "vault.json"), Path.Combine(folder, "data", "vault.json"));
        Copy("Vault values (DPAPI, this account)", Path.Combine(root, "vault.bin"), Path.Combine(folder, "data", "vault.bin"));
        Copy("Request adaptations", Path.Combine(root, "request-adaptations.json"), Path.Combine(folder, "data", "request-adaptations.json"));

        // Everything else in the data folder the list above didn't name.
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "conversations", "archive", "prompt-timeline", "skills", "skill-drafts", "MEMORY.md", "memory",
            "memories.jsonl", "automations.json", "task-queue.json", "attachments", "checkpoints", "agents", "instructions",
            "project-notes", "vault.json", "vault.bin", "request-adaptations.json", "Chats",
        };
        if (Directory.Exists(root))
        {
            var other = new List<string>();
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (named.Contains(name)) continue;
                other.Add(file);
            }
            if (other.Count > 0)
            {
                var folderOther = Path.Combine(folder, "data");
                Directory.CreateDirectory(folderOther);
                var files = 0;
                long bytes = 0;
                foreach (var file in other)
                {
                    try
                    {
                        File.Copy(file, Path.Combine(folderOther, Path.GetFileName(file)), overwrite: true);
                        files++;
                        bytes += new FileInfo(file).Length;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"{Path.GetFileName(file)}: {error.Message}");
                    }
                }
                sections.Add(new Section("Other data folder files", files, bytes));
                total += bytes;
            }
        }

        // Settings: the file itself, and the names of the Credential Manager entries (never values).
        Copy("Settings", Path.Combine(root, "settings.json"), Path.Combine(folder, "settings", "settings.json"));
        try
        {
            // The names the app uses: each route's, each Swapper box's, and the vault's own entry names (the vault's file is
            // already in the backup, encrypted for this account).
            var names = new List<string>();
            try
            {
                foreach (var route in AppConfigRoutes()) names.Add(SecretStore.ProviderTarget(route));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
            names.Add(SecretStore.ProviderTarget("")[..^1].TrimEnd('/') + "/… (one per model route)");
            // The integrations' API keys (ElevenLabs, Meshy), whether or not one is saved.
            names.AddRange(Integrations.All.Select(IntegrationKeys.Target));
            var json = new JsonObject
            {
                ["note"] = "Windows Credential Manager names the app uses. Values are not in a backup: they are encrypted for " +
                           "one Windows account, and a copy that travels would be a secret in the clear.",
                ["entries"] = new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
            };
            Directory.CreateDirectory(Path.Combine(folder, "secrets"));
            File.WriteAllText(Path.Combine(folder, "secrets", "credential-manager-names.json"),
                json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            sections.Add(new Section("Credential Manager names", names.Count, 0, "names only, no values"));
        }
        catch (Exception error)
        {
            errors.Add("Credential Manager names: " + error.Message);
        }

        // OpenClaw's durable state.
        if (includeOpenClaw)
        {
            if (OpenClawHome() is { } home)
            {
                var kept = new List<string>();
                var files = 0;
                long bytes = 0;
                foreach (var (file, relative) in EnumerateOpenClaw(home))
                {
                    try
                    {
                        var target = Path.Combine(folder, "openclaw", relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(file, target, overwrite: true);
                        files++;
                        bytes += new FileInfo(target).Length;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        errors.Add("openclaw/" + relative + ": " + error.Message);
                    }
                }
                sections.Add(new Section("OpenClaw (~/.openclaw)", files, bytes, home));
                total += bytes;
            }
            else
            {
                sections.Add(new Section("OpenClaw (~/.openclaw)", 0, 0, "not on this PC"));
            }
        }

        // The manifest goes in first, so the zip carries one too; and again after, with the zip's own name in it.
        var manifest = new Manifest(started, DateTimeOffset.Now, sections, errors, total, null);
        WriteManifest(manifest, folder);

        string? zipped = null;
        if (zip)
        {
            try
            {
                zipped = folder + ".zip";
                if (File.Exists(zipped)) File.Delete(zipped);
                ZipFile.CreateFromDirectory(folder, zipped, CompressionLevel.Fastest, includeBaseDirectory: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add("zip: " + error.Message);
                zipped = null;
            }
        }

        manifest = manifest with { ZippedPath = zipped };
        WriteManifest(manifest, folder);
        return manifest;
    }

    private const CompressionLevel CompressionLevel = System.IO.Compression.CompressionLevel.Fastest;

    /// <summary>The model routes' ids from the settings file, read without the app's own config (so the backup can run
    /// before a window exists). Empty when the file isn't there or can't be read.</summary>
    private static IReadOnlyList<string> AppConfigRoutes()
    {
        try
        {
            var path = AppPaths.Settings;
            if (!File.Exists(path)) return [];
            var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (json?["providers"] is not JsonArray providers) return [];
            var ids = new List<string>();
            foreach (var route in providers.OfType<JsonObject>())
            {
                var name = route["name"]?.GetValue<string>() ?? "";
                var model = route["model"]?.GetValue<string>() ?? "";
                if (name.Length > 0 && model.Length > 0) ids.Add(name + "|" + model);
            }
            return ids;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Everything worth copying from an OpenClaw install: the state folders and the root files, never the caches.</summary>
    internal static IEnumerable<(string File, string Relative)> EnumerateOpenClaw(string home)
    {
        var roots = new List<string> { home };
        foreach (var name in OpenClawState)
        {
            var path = Path.Combine(home, name);
            if (Directory.Exists(path)) roots.Add(path);
        }
        foreach (var root in roots)
        {
            IEnumerable<string> files;
            try
            {
                files = root == home
                    ? Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                    : Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(home, file);
                // A cache folder anywhere in the path is exhaust, not state.
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => OpenClawCache.Contains(part))) continue;
                yield return (file, relative);
            }
        }
    }

    internal static void WriteManifest(Manifest manifest, string folder)
    {
        var json = new JsonObject
        {
            ["startedAt"] = manifest.StartedAt.ToString("O"),
            ["finishedAt"] = manifest.FinishedAt?.ToString("O"),
            ["totalBytes"] = manifest.TotalBytes,
            ["zippedPath"] = manifest.ZippedPath is { } path ? Path.GetFileName(path) : null,
            ["app"] = "Vision for Windows",
            ["sections"] = new JsonArray(manifest.Sections.Select(s => (JsonNode)new JsonObject
            {
                ["name"] = s.Name,
                ["files"] = s.Files,
                ["bytes"] = s.Bytes,
                ["note"] = s.Note,
            }).ToArray()),
            ["errors"] = new JsonArray(manifest.Errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
        };
        File.WriteAllText(Path.Combine(folder, "manifest.json"),
            json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static Manifest ReadManifest(string folder)
    {
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json"))) as JsonObject;
            if (json is null) return new Manifest(DateTimeOffset.MinValue, null, [], [], 0, null);
            var sections = new List<Section>();
            foreach (var node in (json["sections"] as JsonArray ?? []).OfType<JsonObject>())
            {
                sections.Add(new Section(node["name"]?.GetValue<string>() ?? "",
                    node["files"]?.GetValue<int>() ?? 0,
                    node["bytes"]?.GetValue<long>() ?? 0,
                    node["note"]?.GetValue<string>()));
            }
            var errors = (json["errors"] as JsonArray ?? []).Select(e => e?.GetValue<string>() ?? "").ToList();
            return new Manifest(
                DateTimeOffset.TryParse(json["startedAt"]?.GetValue<string>(), out var started) ? started : DateTimeOffset.MinValue,
                DateTimeOffset.TryParse(json["finishedAt"]?.GetValue<string>(), out var finished) ? finished : null,
                sections, errors, json["totalBytes"]?.GetValue<long>() ?? 0,
                json["zippedPath"]?.GetValue<string>());
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Manifest(DateTimeOffset.MinValue, null, [], [], 0, null);
        }
    }
}

// MARK: - Bringing a backup into this install

/// <summary>Take the folder (or zip) one install wrote and restore it here. Files merge — a newer local file is kept — and
/// the current data folder is copied aside first, so a bad import can be undone by hand. Settings and the vault replace
/// what is here. The same modules and the same words as Vision for macOS.</summary>
public static class BackupImport
{
    public sealed record Contents(string Root, BackupExport.Manifest? Manifest, string? DataFolder, int SecretNames,
                                 IReadOnlyList<string> SettingsFiles, bool HasOpenClaw, string? Temporary);

    public sealed record Report(int FilesCopied, int FilesKeptNewer, int SecretsRestored, int SettingsRestored,
                                string? SafetyCopy, IReadOnlyList<string> Errors);

    public sealed class NotABackupException(string message) : Exception(message);

    /// <summary>What a folder or zip holds, without changing anything here.</summary>
    public static Contents Inspect(string path)
    {
        var (root, temporary) = Unwrap(path);
        var manifestPath = Path.Combine(root, "manifest.json");
        var data = new[] { Path.Combine(root, "data"), Path.Combine(root, "Vision"), Path.Combine(root, "DSH") }
            .FirstOrDefault(Directory.Exists);
        var secrets = Directory.Exists(Path.Combine(root, "secrets"))
            ? Directory.GetFiles(Path.Combine(root, "secrets"), "*.json").Length
            : 0;
        var settings = Directory.Exists(Path.Combine(root, "settings"))
            ? Directory.GetFiles(Path.Combine(root, "settings"), "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
        if (data is null && !File.Exists(manifestPath))
            throw new NotABackupException("That isn't a Vision or DSH backup: there's no manifest.json or data folder in it.");
        return new Contents(root, File.Exists(manifestPath) ? BackupExport.ReadManifest(root) : null, data, secrets,
            settings, Directory.Exists(Path.Combine(root, "openclaw")), temporary);
    }

    /// <summary>
    /// Restore the chosen modules. <paramref name="modules"/> empty = everything the backup has. Returns what happened;
    /// the safety copy is named in it.
    /// </summary>
    public static Report Restore(string path, IReadOnlySet<BackupExport.Module>? modules = null, string? dataFolder = null)
    {
        var contents = Inspect(path);
        var wanted = modules is { Count: > 0 } ? modules : AllModules(contents);
        var target = dataFolder ?? AppPaths.Root;
        var errors = new List<string>();
        var copied = 0;
        var keptNewer = 0;
        var secrets = 0;
        var settings = 0;

        // Copy the current data folder aside before anything is overwritten.
        string? safety = null;
        if (Directory.Exists(target))
        {
            safety = target.TrimEndSeparators() + "-before-import-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
            try { CopyDirectory(target, safety); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add("safety copy: " + error.Message);
                safety = null;
            }
        }

        if (contents.DataFolder is { } source)
        {
            if (wanted.Contains(BackupExport.Module.Chats)) (copied, keptNewer) = Merge(Path.Combine(source, "conversations"), Path.Combine(target, "conversations"), copied, keptNewer, errors, "conversations");
            if (wanted.Contains(BackupExport.Module.Chats)) (copied, keptNewer) = Merge(Path.Combine(source, "archive"), Path.Combine(target, "archive"), copied, keptNewer, errors, "archive");
            if (wanted.Contains(BackupExport.Module.Chats)) (copied, keptNewer) = Merge(Path.Combine(source, "prompt-timeline"), Path.Combine(target, "prompt-timeline"), copied, keptNewer, errors, "prompt-timeline");
            if (wanted.Contains(BackupExport.Module.Skills))
            {
                (copied, keptNewer) = Merge(Path.Combine(source, "skills"), Path.Combine(target, "skills"), copied, keptNewer, errors, "skills");
                (copied, keptNewer) = Merge(Path.Combine(source, "skill-drafts"), Path.Combine(target, "skill-drafts"), copied, keptNewer, errors, "skill-drafts");
            }
            if (wanted.Contains(BackupExport.Module.Memory))
            {
                (copied, keptNewer) = MergeFile(Path.Combine(source, "MEMORY.md"), Path.Combine(target, "MEMORY.md"), copied, keptNewer, errors);
                (copied, keptNewer) = Merge(Path.Combine(source, "memory"), Path.Combine(target, "memory"), copied, keptNewer, errors, "memory");
                (copied, keptNewer) = MergeFile(Path.Combine(source, "memories.jsonl"), Path.Combine(target, "memories.jsonl"), copied, keptNewer, errors);
            }
            if (wanted.Contains(BackupExport.Module.Automations))
            {
                (copied, keptNewer) = MergeFile(Path.Combine(source, "automations.json"), Path.Combine(target, "automations.json"), copied, keptNewer, errors);
                (copied, keptNewer) = MergeFile(Path.Combine(source, "task-queue.json"), Path.Combine(target, "task-queue.json"), copied, keptNewer, errors);
            }
            if (wanted.Contains(BackupExport.Module.Secrets))
            {
                // The vault's files replace what is here: a half-merged vault is a broken one. The values travel under the
                // account that wrote them, so they read back only on this account and PC.
                (copied, keptNewer) = Replace(Path.Combine(source, "vault.json"), Path.Combine(target, "vault.json"), copied, keptNewer, errors);
                (copied, keptNewer) = Replace(Path.Combine(source, "vault.bin"), Path.Combine(target, "vault.bin"), copied, keptNewer, errors);
                secrets = Directory.Exists(Path.Combine(target, "secrets")) ? Directory.GetFiles(Path.Combine(target, "secrets")).Length : 0;
            }
            if (wanted.Contains(BackupExport.Module.OtherData))
            {
                foreach (var dir in new[] { "attachments", "checkpoints", "agents", "instructions", "project-notes" })
                    (copied, keptNewer) = Merge(Path.Combine(source, dir), Path.Combine(target, dir), copied, keptNewer, errors, dir);
                foreach (var file in Directory.Exists(source) ? Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly) : [])
                {
                    var name = Path.GetFileName(file);
                    if (name is "MEMORY.md" or "memories.jsonl" or "automations.json" or "task-queue.json" or "vault.json" or "vault.bin") continue;
                    (copied, keptNewer) = MergeFile(file, Path.Combine(target, name), copied, keptNewer, errors);
                }
            }
        }
        if (wanted.Contains(BackupExport.Module.Settings))
        {
            foreach (var file in contents.SettingsFiles)
            {
                try
                {
                    if (Path.GetFileName(file).Equals("settings.json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".json"))
                    {
                        var destination = Path.Combine(target, Path.GetFileName(file));
                        Directory.CreateDirectory(target);
                        File.Copy(file, destination, overwrite: true);
                        settings++;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    errors.Add("settings: " + error.Message);
                }
            }
        }
        if (wanted.Contains(BackupExport.Module.OpenClaw) && Directory.Exists(Path.Combine(contents.Root, "openclaw")) && BackupExport.OpenClawHome() is { } openClaw)
        {
            foreach (var file in Directory.GetFiles(Path.Combine(contents.Root, "openclaw"), "*", SearchOption.AllDirectories))
            {
                try
                {
                    var relative = Path.GetRelativePath(Path.Combine(contents.Root, "openclaw"), file);
                    var destination = Path.Combine(openClaw, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (!File.Exists(destination) || File.GetLastWriteTimeUtc(file) > File.GetLastWriteTimeUtc(destination))
                    {
                        File.Copy(file, destination, overwrite: true);
                        copied++;
                    }
                    else
                    {
                        keptNewer++;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    errors.Add("openclaw: " + error.Message);
                }
            }
        }

        if (contents.Temporary is { } temp) TryDelete(temp);
        return new Report(copied, keptNewer, secrets, settings, safety, errors);
    }

    private static IReadOnlySet<BackupExport.Module> AllModules(Contents contents)
    {
        var all = new HashSet<BackupExport.Module>();
        if (contents.DataFolder is not null)
            all.UnionWith([BackupExport.Module.Chats, BackupExport.Module.Skills, BackupExport.Module.Memory,
                           BackupExport.Module.Automations, BackupExport.Module.OtherData]);
        if (contents.SettingsFiles.Count > 0) all.Add(BackupExport.Module.Settings);
        if (contents.SecretNames > 0) all.Add(BackupExport.Module.Secrets);
        if (contents.HasOpenClaw) all.Add(BackupExport.Module.OpenClaw);
        return all;
    }

    private static (string Root, string? Temporary) Unwrap(string path)
    {
        if (Directory.Exists(path)) return (path, null);
        if (!File.Exists(path)) throw new NotABackupException($"There is nothing at {path}.");
        var temp = Path.Combine(Path.GetTempPath(), "vision-restore-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(temp);
            ZipFile.ExtractToDirectory(path, temp);
            return (temp, temp);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            TryDelete(temp);
            throw new NotABackupException("The zip couldn't be opened: " + error.Message);
        }
    }

    private static (int Copied, int KeptNewer) Merge(string from, string to, int copied, int keptNewer, List<string> errors, string? label = null)
    {
        if (!Directory.Exists(from)) return (copied, keptNewer);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            try
            {
                var relative = Path.GetRelativePath(from, file);
                var destination = Path.Combine(to, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    if (File.GetLastWriteTimeUtc(destination) >= File.GetLastWriteTimeUtc(file)) { keptNewer++; continue; }
                }
                File.Copy(file, destination, overwrite: true);
                copied++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add((label ?? from) + ": " + error.Message);
            }
        }
        return (copied, keptNewer);
    }

    private static (int Copied, int KeptNewer) MergeFile(string from, string to, int copied, int keptNewer, List<string> errors)
    {
        if (!File.Exists(from)) return (copied, keptNewer);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (File.Exists(to) && File.GetLastWriteTimeUtc(to) >= File.GetLastWriteTimeUtc(from)) return (copied, keptNewer + 1);
            File.Copy(from, to, overwrite: true);
            return (copied + 1, keptNewer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            errors.Add(Path.GetFileName(to) + ": " + error.Message);
            return (copied, keptNewer);
        }
    }

    private static (int Copied, int KeptNewer) Replace(string from, string to, int copied, int keptNewer, List<string> errors)
    {
        if (!File.Exists(from)) return (copied, keptNewer);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: true);
            return (copied + 1, keptNewer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            errors.Add(Path.GetFileName(to) + ": " + error.Message);
            return (copied, keptNewer);
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            var destination = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal static class PathExtensions
{
    public static string TrimEndSeparators(this string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
