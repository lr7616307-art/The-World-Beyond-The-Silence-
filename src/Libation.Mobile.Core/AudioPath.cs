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

    /// <summary>True for an existing private file. References are assumed present; playback reports if not.</summary>
    public static bool Exists(string? path)
        => !string.IsNullOrWhiteSpace(path) && (IsReference(path) || File.Exists(path));
}
