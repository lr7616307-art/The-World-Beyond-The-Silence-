namespace Libation.Mobile.Core;

/// <summary>
/// A provider pipeline that obtains a finished, playable audio file in one go
/// (licence, download, unlock) instead of handing back a URL for the generic downloader.
/// </summary>
public interface IDirectAudiobookFetcher
{
    bool CanHandle(DownloadQueueItem item);

    /// <summary>Returns the path of a finished local audio file in app-private staging.</summary>
    Task<string> FetchAsync(
        DownloadQueueItem item,
        AudibleDownloadQuality quality,
        IProgress<DownloadQueueProgress>? progress,
        CancellationToken cancellationToken = default);
}

/// <summary>A failure whose message is already safe to store and show to the user.</summary>
public sealed class DownloadFailureException(string message, Exception? inner = null)
    : Exception(message, inner);
