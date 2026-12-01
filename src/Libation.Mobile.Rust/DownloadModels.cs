namespace Libation.Mobile.Rust;

public enum DownloadStage
{
    Licensing,
    Downloading,
    Decrypting,
    Validating
}

/// <param name="Percentage">0-100, or null when the total is not known yet.</param>
public sealed record AudiobookDownloadProgress(
    DownloadStage Stage,
    double? Percentage,
    long BytesReceived = 0,
    long? TotalBytes = null);

/// <summary>Tags written into the finished audiobook file.</summary>
public sealed record AudiobookMetadata(
    string Asin,
    string Title,
    string Authors = "",
    string Narrators = "",
    string Series = "",
    string Description = "",
    string CoverUrl = "",
    double? DurationSeconds = null);

public sealed record AudiobookDownloadRequest(AudiobookMetadata Metadata, string Quality = "High");

/// <summary>A finished, decrypted audiobook sitting in the app's working folder.</summary>
public sealed record DownloadedAudiobook(string FilePath, long SizeBytes);

/// <summary>What Audible licensed for one title: where to fetch it and how to unlock it.</summary>
public sealed record AudiobookLicense(
    Uri DownloadUri,
    long TotalBytes,
    string FileType,
    string FileExtension,
    string? AaxcKey,
    string? AaxcIv,
    string? ActivationBytes,
    IReadOnlyDictionary<string, string> RequestHeaders)
{
    public bool IsPlainAudio => FileType == "mp3";
}

/// <summary>Audible refused or throttled the licence request. Message is safe to show.</summary>
public sealed class AudibleLicenseException(string message, bool throttled) : InvalidOperationException(message)
{
    public bool IsThrottled { get; } = throttled;
}
