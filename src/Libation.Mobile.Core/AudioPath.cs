namespace Libation.Mobile.Core;

/// <summary>
/// An audiobook's audio is either a private file path or a reference (content:// address) to
/// a file that stays in the user's own folder. References are never copied into the app.
/// </summary>
public static class AudioPath
{
    public static bool IsReference(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.StartsWith("content://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens a content:// reference for reading. Set by the platform (Android ContentResolver).</summary>
    public static Func<string, Stream>? ReferenceOpener { get; set; }

    /// <summary>File name of a content:// reference (for example "Book.m4b"). Set by the platform.</summary>
    /// <summary>Permanently deletes a picked/saved file reference. Returns false when it could not be deleted.</summary>
    public static Func<string, bool>? ReferenceDeleter { get; set; }

    /// <summary>Deletes the folder holding a reference, only when safe (never the user's chosen root folder). Returns false when not deleted.</summary>
    public static Func<string, bool>? ReferenceFolderDeleter { get; set; }

    public static Func<string, string?>? ReferenceNameResolver { get; set; }

    /// <summary>Asks the platform to keep read access to a picked reference after the app restarts. Best effort.</summary>
    public static Action<string>? ReferencePersister { get; set; }

    /// <summary>Optional: opens a reference as a seekable stream (file descriptor). Returns null when not possible.</summary>
    public static Func<string, Stream?>? ReferenceSeekableOpener { get; set; }

    /// <summary>A seekable stream for a path or reference, or null. Never copies the audio.</summary>
    public static Stream? TryOpenSeekable(string path)
    {
        try
        {
            if (!IsReference(path)) return File.OpenRead(path);
            return ReferenceSeekableOpener?.Invoke(path);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Opens a private file or a reference for reading.</summary>
    public static Stream OpenRead(string path)
        => IsReference(path)
            ? (ReferenceOpener ?? throw new IOException("This file cannot be opened on this device."))(path)
            : File.OpenRead(path);

    /// <summary>A usable file name for a private file or a reference; falls back to <paramref name="fallback"/>.</summary>
    public static string FileName(string path, string fallback)
    {
        if (IsReference(path))
        {
            var resolved = ReferenceNameResolver?.Invoke(path);
            return string.IsNullOrWhiteSpace(resolved) ? fallback : resolved;
        }
        return Path.GetFileName(path);
    }

    /// <summary>
    /// Verifies that the stored audio resource can actually be opened and read.
    /// A content:// URI is not considered available merely because its string is saved:
    /// Android may have revoked access or the document may have been moved or deleted.
    /// </summary>
    public static bool CanRead(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var stream = OpenRead(path);
            return stream.CanRead && stream.ReadByte() >= 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>True only when the referenced audio resource can be opened and read.</summary>
    public static bool Exists(string? path) => CanRead(path);
}
