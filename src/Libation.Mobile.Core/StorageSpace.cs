namespace Libation.Mobile.Core;

/// <summary>
/// Free storage for a folder. Some platforms (Android) report 0 bytes through DriveInfo for the app's data
/// folder, which would make every download look like it does not fit, so the platform supplies a real reader
/// and a 0 from the generic fallback counts as "unknown" (no check) instead of "full".
/// </summary>
public static class StorageSpace
{
    /// <summary>Set by the platform (Android: StatFs). Returns free bytes for an existing folder, or null.</summary>
    public static Func<string, long?>? Provider { get; set; }

    public static long? GetFreeBytes(string path)
    {
        try
        {
            var directory = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                directory = Path.GetDirectoryName(directory);
            if (string.IsNullOrEmpty(directory)) return null;

            if (Provider is { } provider)
            {
                try { if (provider(directory) is { } value && value >= 0) return value; }
                catch (Exception) { /* fall through to the generic reader */ }
            }
            var root = Path.GetPathRoot(directory);
            if (string.IsNullOrEmpty(root)) return null;
            var free = new DriveInfo(root).AvailableFreeSpace;
            return free > 0 ? free : null;
        }
        catch (Exception) { return null; }
    }
}
