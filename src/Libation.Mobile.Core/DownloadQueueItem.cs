using System.Text.Json.Serialization;

namespace Libation.Mobile.Core;

public enum DownloadStatus
{
    Queued,
    Downloading,
    Completed,
    Failed,
    // The provider transfer completed, but the file remains protected and is not playable in VØRATH.
    Protected,
    // An Audible offline transfer explicitly paused by the user.
    Paused
}

/// <summary>
/// Steps a download goes through, whatever the transport. The live step is shown through
/// <see cref="DownloadQueueItem.Stage"/> using these names.
/// </summary>
public static class DownloadStages
{
    public const string Resolving = "Resolving";
    public const string Downloading = "Downloading";
    public const string Verifying = "Verifying";
    public const string Extracting = "Extracting";
    public const string Importing = "Importing";
    public const string Saving = "Saving";
    public const string WaitingForPeers = "Waiting for peers";
    public const string ConnectingToPeers = "Connecting to peers";
}

public sealed record DownloadQueueItem(
    string AudiobookId,
    DownloadStatus Status,
    DateTimeOffset AddedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? ErrorMessage = null,
    string? SourceUrl = null,
    string? DisplayTitle = null,
    long BytesReceived = 0,
    long? TotalBytes = null)
{
    /// <summary>Which source this download belongs to (derived from the id).</summary>
    [JsonIgnore]
    public AudiobookSource Source => AudiobookIds.SourceOf(AudiobookId);

    [JsonIgnore]
    public bool CanRetry => Status == DownloadStatus.Failed;

    [JsonIgnore]
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    [JsonIgnore]
    public bool CanRemove => true;

    /// <summary>The running book is shown once, in the card at the top of the page. Paused books wait in the queue list.</summary>
    [JsonIgnore]
    public bool ShowInQueueList => true;

    /// <summary>Live step of a running book (Downloading, Unlocking, Saving…). Not saved.</summary>
    [JsonIgnore]
    public string? Stage { get; init; }

    [JsonIgnore]
    public double? StagePercent { get; init; }

    private bool InLaterStage => Status == DownloadStatus.Downloading &&
        Stage is { Length: > 0 } stage && stage != "Downloading";

    [JsonIgnore]
    public bool HasProgress => BytesReceived > 0 || InLaterStage;

    [JsonIgnore]
    public double ProgressPercentage => InLaterStage && StagePercent is { } sp ? Math.Clamp(sp, 0d, 100d) : TotalBytes is > 0
        ? Math.Clamp(BytesReceived * 100d / TotalBytes.Value, 0d, 100d)
        : 0d;

    [JsonIgnore]
    public string ProgressLabel => InLaterStage
        ? (StagePercent is { } stagePercent ? $"{Stage}… {stagePercent:0}%" : $"{Stage}…")
        : TotalBytes is > 0
        ? $"{ProgressPercentage:0}% · {FormatBytes(BytesReceived)} of {FormatBytes(TotalBytes.Value)}"
        : $"{FormatBytes(BytesReceived)} downloaded";

    [JsonIgnore]
    public bool CanToggleAudibleDownload =>
        AudiobookIds.IsAudible(AudiobookId) &&
        Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused;

    /// <summary>Pause / Resume / Start is offered for every source, not only Audible.</summary>
    [JsonIgnore]
    public bool CanToggleDownload =>
        Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused;

    [JsonIgnore]
    public string DownloadActionLabel => Status switch
    {
        DownloadStatus.Downloading => "Pause",
        DownloadStatus.Paused => "Resume",
        DownloadStatus.Queued when BytesReceived > 0 => "Resume",
        DownloadStatus.Queued => "Start",
        _ => "Download"
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.0} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.00} GB";
    }

    [JsonIgnore]
    public string StatusLabel => Status switch
    {
        DownloadStatus.Queued => "Queued",
        DownloadStatus.Downloading => "Downloading",
        DownloadStatus.Completed => "Completed",
        DownloadStatus.Failed => "Failed",
        DownloadStatus.Protected => "Downloaded (protected)",
        DownloadStatus.Paused => "Paused",
        _ => "Unknown"
    };
}
