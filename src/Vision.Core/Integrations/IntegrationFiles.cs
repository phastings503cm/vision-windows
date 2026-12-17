using System.Text;

namespace Vision.Core;

/// <summary>Where the integration tools' files go: a name from the text ("a-red-fox"), a destination in the project that
/// never replaces an existing file, a write that lands whole or not at all, and the path as the user reads it.</summary>
internal static class IntegrationFiles
{
    /// <summary>A file name from free text: lowercase words joined by dashes, at most <paramref name="limit"/> characters
    /// ("a-red-fox"); "untitled" when nothing is left.</summary>
    internal static string Slug(string? text, int limit = 40)
    {
        var builder = new StringBuilder();
        var dash = false;
        foreach (var c in (text ?? "").ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(c);
                dash = false;
            }
            else if (!dash && builder.Length > 0)
            {
                builder.Append('-');
                dash = true;
            }
            if (builder.Length >= limit) break;
        }
        var slug = builder.ToString().TrimEnd('-');
        return slug.Length == 0 ? "untitled" : slug;
    }

    /// <summary><paramref name="preferred"/> resolved against the project, or <c>&lt;folder&gt;/&lt;name&gt;.&lt;ext&gt;</c>
    /// under it when none was given. A path that names a folder (ends in a slash, or is one) gets the file name added; one
    /// with another extension gets <c>.ext</c> added ("out/fox" → "out/fox.glb"). An existing file is never replaced: a
    /// number is added instead ("fox-2.glb").</summary>
    internal static string Destination(string? preferred, string folder, string name, string ext, PermissionPolicy policy)
    {
        var raw = (preferred ?? "").Trim();
        string path;
        if (raw.Length == 0)
        {
            path = policy.Resolve($"{folder}/{name}.{ext}").Path;
        }
        else
        {
            path = policy.Resolve(raw).Path;
            if (raw.EndsWith('/') || raw.EndsWith('\\') || Directory.Exists(path))
                path = Path.Combine(path, $"{name}.{ext}");
            else if (!string.Equals(Path.GetExtension(path).TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase))
                path += "." + ext;
        }
        return Unused(path);
    }

    /// <summary><paramref name="path"/>, or the first "name-N.ext" beside it that doesn't exist yet.</summary>
    internal static string Unused(string path)
    {
        if (!Path.Exists(path)) return path;
        var folder = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var n = 2; n <= 999; n++)
        {
            var candidate = Path.Combine(folder, $"{stem}-{n}{ext}");
            if (!Path.Exists(candidate)) return candidate;
        }
        return Path.Combine(folder, $"{stem}-{Guid.NewGuid().ToString("N")[..8]}{ext}");
    }

    /// <summary>Write <paramref name="data"/> to <paramref name="path"/>, making its folder first. The bytes go to a part
    /// file beside it that is then moved into place, so a half-written model never shows under the real name — and a file
    /// that appeared there meanwhile is never replaced.</summary>
    internal static void Write(byte[] data, string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var part = $"{path}.part-{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(part, data);
            File.Move(part, path, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(part); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary><paramref name="path"/> as the user reads it: relative to the project when it is inside it.</summary>
    internal static string Shown(string path, PermissionPolicy policy) =>
        policy.IsInside(path) ? Path.GetRelativePath(policy.WorkspaceRoot, path) : path;
}
