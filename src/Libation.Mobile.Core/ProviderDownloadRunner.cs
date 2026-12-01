namespace Libation.Mobile.Core;

/// <summary>
/// Runs queued provider (Audible) titles through the provider downloader one at a time, then moves
/// the finished file into the library so it plays like any imported audiobook.
/// </summary>
public sealed class ProviderDownloadRunner(
    IDownloadQueue queue,
    ILibraryRepository repository,
    IProviderAudiobookDownloader downloader,
    AudiobookFileImportService importer)
{
    private const string ProviderPrefix = "provider:";
    private readonly SemaphoreSlim _runGate = new(1, 1);

    /// <summary>Puts provider items left "Downloading" by a killed process back in the queue.</summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        var recovered = 0;
        foreach (var item in await queue.GetItemsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (item.Status != DownloadStatus.Downloading || !IsProvider(item.AudiobookId)) continue;
            await queue.UpdateStatusAsync(item.AudiobookId, DownloadStatus.Queued, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            recovered++;
        }
        return recovered;
    }

    /// <summary>Processes the oldest queued provider title. Returns false when there is none.</summary>
    public async Task<bool> ProcessNextAsync(
        IProgress<ProviderDownloadReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var item = (await queue.GetItemsAsync(cancellationToken).ConfigureAwait(false))
                .Where(x => x.Status == DownloadStatus.Queued && IsProvider(x.AudiobookId))
                .OrderBy(x => x.AddedAtUtc)
                .FirstOrDefault();
            if (item is null) return false;

            await queue.UpdateStatusAsync(item.AudiobookId, DownloadStatus.Downloading,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            try
            {
                var book = (await repository.GetBooksAsync(cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(x => x.Id == item.AudiobookId)
                    ?? throw new ProviderDownloadException("This title is no longer in your library. Sync and try again.");

                var relay = new SyncProgress<ProviderDownloadProgress>(p =>
                    progress?.Report(new ProviderDownloadReport(book.Id, book.Title, p.Message, p.Percentage)));
                var downloaded = await downloader.DownloadAsync(book, relay, cancellationToken).ConfigureAwait(false);

                var imported = await importer.ImportExistingFileAsync(book.Id, downloaded.FilePath, cancellationToken)
                    .ConfigureAwait(false);

                // Re-read: a library sync may have updated this entry while the download ran.
                var fresh = (await repository.GetBooksAsync(cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(x => x.Id == book.Id) ?? book;
                await repository.UpsertAsync(fresh with
                {
                    AudioFilePath = imported.AudioFilePath,
                    FileSizeBytes = imported.FileSizeBytes,
                    Chapters = imported.Chapters.Count > 0 ? imported.Chapters : fresh.Chapters,
                    CoverImagePath = string.IsNullOrWhiteSpace(fresh.CoverImagePath) ? imported.CoverImagePath : fresh.CoverImagePath,
                    Length = string.IsNullOrWhiteSpace(fresh.Length) ? imported.Length : fresh.Length,
                    Description = string.IsNullOrWhiteSpace(fresh.Description) ? imported.Description : fresh.Description
                }, cancellationToken).ConfigureAwait(false);

                await queue.UpdateStatusAsync(item.AudiobookId, DownloadStatus.Completed,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await queue.UpdateStatusAsync(item.AudiobookId, DownloadStatus.Queued,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception)
            {
                // Only text written for the user is stored; raw exceptions can carry signed URLs.
                await queue.UpdateStatusAsync(item.AudiobookId, DownloadStatus.Failed,
                    SafeMessage(exception), cancellationToken: CancellationToken.None).ConfigureAwait(false);
                return true;
            }
        }
        finally
        {
            _runGate.Release();
        }
    }

    public static bool IsProvider(string audiobookId)
        => audiobookId.StartsWith(ProviderPrefix, StringComparison.Ordinal);

    private static string SafeMessage(Exception exception) => exception switch
    {
        ProviderDownloadException e => e.Message,
        HttpRequestException => "The download failed. Check your connection and retry.",
        InvalidDataException => "The downloaded audio failed validation. Retry the download.",
        UnauthorizedAccessException or IOException => "The app could not save the audiobook on this device.",
        NotSupportedException => "This audio format is not supported.",
        _ => "The download could not be completed. Please retry."
    };

    /// <summary>Like Progress&lt;T&gt; but invokes inline, so the caller's own context decides threading.</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
