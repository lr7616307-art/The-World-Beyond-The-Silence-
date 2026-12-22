namespace Libation.Mobile.Core;

/// <summary>
/// One way of getting a book's audio onto the device (Audible licence pipeline, Telegram media,
/// a torrent...). The worker owns queueing, slots, pause and failure handling; a transport only
/// fetches and returns finished, unprotected audio in app-private staging.
/// </summary>
public interface IDownloadTransport
{
    bool CanHandle(DownloadQueueItem item);

    /// <summary>
    /// Returns the path of a finished local audio file in staging. Report steps with
    /// <see cref="DownloadQueueProgress.Stage"/> (see <see cref="DownloadStages"/>).
    /// Must honour <paramref name="cancellationToken"/>; cancellation means Pause.
    /// </summary>
    Task<string> FetchAsync(
        DownloadQueueItem item,
        IProgress<DownloadQueueProgress> progress,
        CancellationToken cancellationToken = default);
}

/// <summary>Removes the unfinished temporary data belonging to one queue entry.</summary>
public interface IDownloadCacheCleaner
{
    Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default);
}

/// <summary>The existing Audible pipeline, exposed through the shared transport interface.</summary>
public sealed class DirectFetcherTransport(
    IDirectAudiobookFetcher fetcher,
    Func<AudibleDownloadQuality>? quality) : IDownloadTransport, IDownloadCacheCleaner
{
    public bool CanHandle(DownloadQueueItem item) => fetcher.CanHandle(item);

    public Task<string> FetchAsync(
        DownloadQueueItem item, IProgress<DownloadQueueProgress> progress, CancellationToken cancellationToken = default)
        => fetcher.FetchAsync(item, quality?.Invoke() ?? AudibleDownloadQuality.High, progress, cancellationToken);

    public Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
        => fetcher is IDownloadCacheCleaner cleaner && fetcher.CanHandle(item)
            ? cleaner.RemovePartialCacheAsync(item, cancellationToken)
            : Task.CompletedTask;
}
