using Libation.Mobile.Core;

namespace Libation.Mobile.Rust;

/// <summary>
/// Plugs the LibriSync-style pipeline (licence, download, unlock, validate)
/// into the existing download queue for Audible titles ("provider:ASIN" ids).
/// </summary>
public sealed class LibriSyncDirectFetcher(RustAudiobookDownloader downloader) : IDirectAudiobookFetcher, IDownloadCacheCleaner
{
    public Func<DownloadQueueItem, CancellationToken, Task<DirectBookInfo?>>? BookInfoLookup { get; set; }

    public const string ProviderPrefix = "provider:";

    public bool CanHandle(DownloadQueueItem item)
        => item.AudiobookId.StartsWith(ProviderPrefix, StringComparison.Ordinal);

    public Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!CanHandle(item)) return Task.CompletedTask;
        var asin = item.AudiobookId[ProviderPrefix.Length..];
        return downloader.RemovePartialCacheAsync(asin, cancellationToken);
    }

    public async Task<string> FetchAsync(
        DownloadQueueItem item,
        AudibleDownloadQuality quality,
        IProgress<DownloadQueueProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        var asin = item.AudiobookId[ProviderPrefix.Length..];
        DirectBookInfo? info = null;
        try
        {
            if (BookInfoLookup is { } lookup)
                info = await lookup(item, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* Tags are a bonus; the download itself must still run. */ }

        var title = !string.IsNullOrWhiteSpace(info?.Title) ? info!.Title
            : string.IsNullOrWhiteSpace(item.DisplayTitle) ? asin : item.DisplayTitle;
        var request = new AudiobookDownloadRequest(
            new AudiobookMetadata(asin, title,
                info?.Author ?? string.Empty, info?.Narrator ?? string.Empty,
                info?.Series ?? string.Empty, info?.Description ?? string.Empty,
                CoverUrls.Upgrade(info?.CoverUrl)),
            quality == AudibleDownloadQuality.Normal ? "Normal" : "High");

        var stage = DownloadStage.Licensing;
        long lastReceived = 0;
        long? lastTotal = null;
        var relay = new SyncProgress<AudiobookDownloadProgress>(p =>
        {
            stage = p.Stage;
            // Unlocking and checking have no byte counts; show them as nearly done.
            if (p.Stage == DownloadStage.Downloading)
            {
                lastReceived = p.BytesReceived;
                lastTotal = p.TotalBytes;
            }
            var (received, total) = p.Stage switch
            {
                DownloadStage.Downloading => (p.BytesReceived, p.TotalBytes),
                DownloadStage.Licensing => (0L, (long?)null),
                _ => (lastTotal ?? lastReceived, lastTotal ?? lastReceived)
            };
            var label = p.Stage switch
            {
                DownloadStage.Licensing => "Getting licence",
                DownloadStage.Downloading => "Downloading",
                DownloadStage.Decrypting => "Unlocking",
                _ => "Checking file"
            };
            progress?.Report(new DownloadQueueProgress(item.AudiobookId, received, total, p.Percentage, label));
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
        catch (DownloadFailureException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            var name = stage switch
            {
                DownloadStage.Licensing => "Getting the licence",
                DownloadStage.Downloading => "Downloading",
                DownloadStage.Decrypting => "Unlocking the audiobook",
                _ => "Checking the audiobook"
            };
            throw new DownloadFailureException(DownloadDiagnostics.Describe(name, exception), exception);
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
