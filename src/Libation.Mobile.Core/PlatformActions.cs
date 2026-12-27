namespace Libation.Mobile.Core;

/// <summary>Platform hooks (set by the Android host) for sharing and opening a file's folder.</summary>
public static class PlatformActions
{
    /// <summary>Shares plain text (title, text).</summary>
    public static Action<string, string>? ShareText { get; set; }

    /// <summary>Opens the folder that holds a file in the file manager. Returns false when it cannot.</summary>
    public static Func<string, bool>? OpenFileLocation { get; set; }
}
