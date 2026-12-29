namespace Libation.Mobile.Core;

/// <summary>Platform hooks (set by the Android host) for sharing and opening a file's folder.</summary>
public static class PlatformActions
{
    /// <summary>Shares plain text (title, text).</summary>
    public static Action<string, string>? ShareText { get; set; }

    /// <summary>Opens the folder that holds a file in the file manager. Returns false when it cannot.</summary>
    public static Func<string, bool>? OpenFileLocation { get; set; }

    /// <summary>Asks for permission to look at audio files on the device. False when the person still has to allow it.</summary>
    public static Func<bool>? EnsureStorageAccess { get; set; }

    /// <summary>Looks through the device for audio files with one of these names or exactly this size. Returns file references.</summary>
    public static Func<IReadOnlyList<string>, long, CancellationToken, Task<IReadOnlyList<string>>>? FindAudioFiles { get; set; }
}
