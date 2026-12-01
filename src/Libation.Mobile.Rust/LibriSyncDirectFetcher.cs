using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Plugs the LibriSync-style pipeline (licence, download, unlock with ffmpeg, validate)
/// into the existing download queue for Audible titles ("provider:ASIN" ids).
/// </summary>
public sealed class LibriSyncDirectFetcher(RustAudiobookDownloader downloader) : IDirectAudiobookFetcher
{
    public const string ProviderPrefix = "provider:";

    public bool CanHandle(DownloadQueueItem item)
        => item.AudiobookId.StartsWith(ProviderPrefix, StringComparison.Ordinal);

    public async Task<string> FetchAsync(
        DownloadQueueItem item,
        AudibleDownloadQuality quality,
        IProgress<DownloadQueueProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        var asin = item.AudiobookId[ProviderPrefix.Length..];
        var request = new AudiobookDownloadRequest(
            new AudiobookMetadata(asin, string.IsNullOrWhiteSpace(item.DisplayTitle) ? asin : item.DisplayTitle),
            quality == AudibleDownloadQuality.Normal ? "Normal" : "High");

        var relay = new Progress<AudiobookDownloadProgress>(p =>
        {
            // Unlocking and checking have no byte counts; show them as nearly done.
            var (received, total) = p.Stage switch
            {
                DownloadStage.Downloading => (p.BytesReceived, p.TotalBytes),
                DownloadStage.Licensing => (0L, (long?)null),
                _ => (100L, (long?)100L)
            };
            progress?.Report(new DownloadQueueProgress(item.AudiobookId, received, total, p.Percentage));
        });

        try
        {
            var result = await downloader.DownloadAsync(request, relay, cancellationToken).ConfigureAwait(false);
            return result.FilePath;
        }
        catch (AudibleLicenseException exception)
        {
            throw new DownloadFailureException(exception.Message, exception);
        }
        catch (RustBridgeException exception)
        {
            throw new DownloadFailureException("The download engine reported an error. Please retry.", exception);
        }
    }
}
