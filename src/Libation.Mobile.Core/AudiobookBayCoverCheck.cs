namespace Libation.Mobile.Core;

/// <summary>Recognises real image bytes so error pages and placeholder stubs never become a card cover.</summary>
public static class AudiobookBayCoverCheck
{
    /// <summary>Smaller than this is a placeholder or tracking pixel, not artwork.</summary>
    public const int MinimumBytes = 2048;

    public static string? ExtensionFor(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < MinimumBytes) return null;
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
        if (bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return ".webp";
        return null;
    }
}
