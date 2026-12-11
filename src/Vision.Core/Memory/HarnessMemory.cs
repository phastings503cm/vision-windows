using System.Text;

namespace Vision.Core;

// MARK: - Harness memory (lives with the app, never in the code being edited)
//
// The harness remembers things across chats and projects: facts about the user, the people they work with, how they
// like things done, and the key details a long conversation produced. This memory belongs to the *installed harness* —
// %APPDATA%\Vision\memory\ — deliberately NOT inside any project folder, so nothing about the user leaks into a repo
// and so it follows the app across every project it opens.
//
// Two layers, the same two Vision for macOS keeps (HarnessMemory.swift):
//   MEMORY.md              durable facts, edited rarely, injected into every turn
//   memory\YYYY-MM-DD.md   a daily log the harness writes as it works
//
// This is the file-level memory (the one `import_memory` fills and `save_memory` writes as a line). The searchable
// notes the agent recalls by relevance are MemoryStore's (memories.jsonl); a harness bring-in feeds both.

/// <summary>The two markdown layers under the data folder, and the import that folds another install's memory in.</summary>
public sealed class HarnessMemory
{
    /// <summary>The app's data folder (…\Vision).</summary>
    public string AppSupport { get; }

    public HarnessMemory(string? appSupport = null) => AppSupport = appSupport ?? AppPaths.Root;

    public static HarnessMemory Standard => new();

    public string MemoryFile => Path.Combine(AppSupport, "MEMORY.md");
    public string MemoryDirectory => Path.Combine(AppSupport, "memory");

    public static string DayStamp(DateTime? date = null) => (date ?? DateTime.Now).ToString("yyyy-MM-dd");

    /// <summary>Today's log, made if missing, in the shape Set Up Memory writes.</summary>
    public string DailyFile(DateTime? date = null)
    {
        Directory.CreateDirectory(MemoryDirectory);
        var path = DailyPath(date);
        if (!File.Exists(path))
            File.WriteAllText(path, $"# {DayStamp(date)}\n\n- \n", new UTF8Encoding(false));
        return path;
    }

    /// <summary>Where today's log would live — reading this does not create it.</summary>
    public string DailyPath(DateTime? date = null) => Path.Combine(MemoryDirectory, DayStamp(date) + ".md");

    /// <summary>Make both files exist. Returns the ones it created.</summary>
    public IReadOnlyList<string> SetUp()
    {
        Directory.CreateDirectory(MemoryDirectory);
        var created = new List<string>();
        if (!File.Exists(MemoryFile))
        {
            File.WriteAllText(MemoryFile,
                "# Harness memory\n\n" +
                "What the harness knows that outlives any one chat: the user, their projects and people, how they like\n" +
                "things done. Injected into every session, so keep it short — one line per fact, newest insight at the\n" +
                "bottom.\n\n-\n", new UTF8Encoding(false));
            created.Add(MemoryFile);
        }
        created.Add(DailyFile());
        return created;
    }

    // MARK: Reading

    /// <summary>The durable file's text (empty when it doesn't exist yet).</summary>
    public string Durable() => File.Exists(MemoryFile) ? File.ReadAllText(MemoryFile) : "";

    /// <summary>Every daily log, oldest first.</summary>
    public IReadOnlyList<string> DailyLogs()
    {
        if (!Directory.Exists(MemoryDirectory)) return [];
        return Directory.GetFiles(MemoryDirectory, "*.md")
            .Where(p => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(p), @"^\d{4}-\d{2}-\d{2}$"))
            .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>How many lines that carry a fact (not a heading or a bare dash) live in both layers.</summary>
    public int FactCount() =>
        FactLines(Durable()).Count + DailyLogs().Sum(p => FactLines(File.ReadAllText(p)).Count);

    /// <summary>The lines of a memory file that carry a fact: not blank, not a heading, not a bare bullet.</summary>
    public static IReadOnlyList<string> FactLines(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && l.TrimStart('-', '*', '+').Trim().Length > 0)
            .ToList();

    // MARK: Writing

    /// <summary>Add a line to the durable file (or today's log). The same line is never added twice.</summary>
    public bool AddLine(string line, bool durable = true)
    {
        var text = line.Trim().Replace("\r\n", " ").Replace('\n', ' ');
        if (text.Length == 0) return false;
        var target = durable ? (File.Exists(MemoryFile) ? MemoryFile : SetUp()[0]) : DailyFile();
        var existing = File.Exists(target) ? File.ReadAllText(target) : "";
        if (FactLines(existing).Any(l => string.Equals(Normalize(l), Normalize(text), StringComparison.OrdinalIgnoreCase)))
            return false;
        var bullet = text.StartsWith("- ") ? text : "- " + text;
        var separator = existing.EndsWith("\n") || existing.Length == 0 ? "" : "\n";
        File.AppendAllText(target, separator + bullet + "\n", new UTF8Encoding(false));
        return true;
    }

    // MARK: Import from another install

    public sealed record ImportResult(int FilesRead, int LinesAdded, int LinesSkipped, string Target);

    /// <summary>
    /// Fold another install's memory into this one: a `MEMORY.md`, a folder of daily logs, OpenClaw's
    /// `~/.openclaw/memory`, or a Vision/DSH data folder. Lines are deduplicated against what is here already.
    /// </summary>
    public ImportResult ImportMemories(string path, bool durable = true)
    {
        var files = new List<string>();
        if (File.Exists(path))
        {
            files.Add(path);
        }
        else if (Directory.Exists(path))
        {
            files.AddRange(Directory.GetFiles(path, "*.md", SearchOption.TopDirectoryOnly));
            if (files.Count == 0)
            {
                // OpenClaw keeps its memory under a memory/ folder; a Vision backup keeps MEMORY.md at the root.
                var nested = Path.Combine(path, "memory");
                if (Directory.Exists(nested)) files.AddRange(Directory.GetFiles(nested, "*.md", SearchOption.TopDirectoryOnly));
            }
            files.AddRange(Directory.GetFiles(path, "MEMORY.md", SearchOption.AllDirectories)
                .Where(f => !files.Contains(f, StringComparer.OrdinalIgnoreCase))
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}memory{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .Take(4));
        }
        files = files.Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) return new ImportResult(0, 0, 0, Target(durable));

        Directory.CreateDirectory(MemoryDirectory);
        var target = Target(durable);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(target)) foreach (var line in FactLines(File.ReadAllText(target))) known.Add(Normalize(line));
        var added = 0;
        var skipped = 0;
        var buffer = new StringBuilder();
        foreach (var file in files)
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var line in FactLines(text))
            {
                // A memory file that carries a secret is refused line by line, as saving one is.
                var key = Normalize(line);
                if (known.Contains(key) || SecretGuard.LooksLikeSecret(line)) { skipped++; continue; }
                known.Add(key);
                buffer.Append(line.StartsWith("- ") ? line : "- " + line).Append('\n');
                added++;
            }
        }
        if (buffer.Length > 0)
        {
            var existing = File.Exists(target) ? File.ReadAllText(target) : "";
            var separator = existing.Length == 0 || existing.EndsWith("\n") ? "" : "\n";
            File.AppendAllText(target, separator + buffer, new UTF8Encoding(false));
        }
        return new ImportResult(files.Count, added, skipped, target);
    }

    private string Target(bool durable) => durable ? (File.Exists(MemoryFile) ? MemoryFile : SetUp()[0]) : DailyFile();

    /// <summary>A line as dedupe compares it: casing and the bullet's punctuation ignored.</summary>
    private static string Normalize(string line) =>
        string.Join(' ', line.Trim().TrimStart('-', '*', '+').Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();
}
