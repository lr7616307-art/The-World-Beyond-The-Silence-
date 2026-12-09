namespace Libation.Mobile.Archives;

/// <summary>Pure path/type rules for archive contents. No I/O.</summary>
public static class ArchiveRules
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4b", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wav" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp" };
    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz" };

    public static bool IsAudio(string name) => AudioExtensions.Contains(Path.GetExtension(name));
    public static bool IsImage(string name) => ImageExtensions.Contains(Path.GetExtension(name));
    public static bool IsArchive(string name) => ArchiveExtensions.Contains(Path.GetExtension(name));

    /// <summary>Samples, trailers and junk that must not become part of a book.</summary>
    public static bool IsIgnored(string entryPath)
    {
        var normalized = entryPath.Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        if (name.Length == 0) return true;
        if (normalized.Contains("__MACOSX/", StringComparison.Ordinal) || name.StartsWith("._", StringComparison.Ordinal)) return true;
        if (name is ".DS_Store" or "Thumbs.db" or "desktop.ini") return true;
        var ext = Path.GetExtension(name);
        if (ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase) || ext.Equals(".sfv", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".diz", StringComparison.OrdinalIgnoreCase)) return true;
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.StartsWith("sample", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("sample", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("-sample", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var part in normalized.Split('/'))
            if (part.Equals("sample", StringComparison.OrdinalIgnoreCase) || part.Equals("samples", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>A sample or trailer: kept as an extra, but never played as part of the book.</summary>
    public static bool IsSample(string entryPath)
    {
        var normalized = entryPath.Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.StartsWith("sample", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("sample", StringComparison.OrdinalIgnoreCase)) return true;
        return normalized.Split('/').Any(part => part.Equals("sample", StringComparison.OrdinalIgnoreCase) || part.Equals("samples", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Operating-system leftovers that are never part of a book.</summary>
    public static bool IsJunk(string entryPath)
    {
        var normalized = entryPath.Replace('\\', '/');
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return name.Length == 0 || normalized.Contains("__MACOSX/", StringComparison.Ordinal)
            || name.StartsWith("._", StringComparison.Ordinal) || name is ".DS_Store" or "Thumbs.db" or "desktop.ini";
    }

    /// <summary>What we keep from an archive: everything except operating-system junk (covers, info files and all).</summary>
    public static bool IsWanted(string entryPath) => !IsJunk(entryPath);

    /// <summary>A track of the book: audio that is not a sample.</summary>
    public static bool IsTrack(string entryPath) => IsAudio(entryPath) && !IsSample(entryPath);

    /// <summary>
    /// Resolves an archive entry name to a path strictly inside <paramref name="root"/>.
    /// Returns null for absolute paths, drive letters, "..", or anything that would escape (zip-slip).
    /// </summary>
    public static string? ResolveSafePath(string root, string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath) || entryPath.Contains('\0')) return null;
        var normalized = entryPath.Replace('\\', '/');
        if (normalized.StartsWith('/') || (normalized.Length >= 2 && normalized[1] == ':')) return null;
        var parts = new List<string>();
        foreach (var part in normalized.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..") return null;
            parts.Add(part);
        }
        if (parts.Count == 0) return null;
        var fullRoot = Path.GetFullPath(root);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(parts.ToArray())));
        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return combined.StartsWith(rootWithSeparator, StringComparison.Ordinal) ? combined : null;
    }
}
