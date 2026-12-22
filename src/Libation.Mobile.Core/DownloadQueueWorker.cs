namespace Libation.Mobile.Core;

/// <summary>
/// Resolves a provider-issued, authorized HTTPS media URL and a staging destination.
/// Implementations must not bypass access controls or decrypt protected media.
/// </summary>
public interface IAuthorizedAudioDownloadSource
{
    Task<AuthorizedAudioDownload> ResolveAsync(
        string audiobookId, CancellationToken cancellationToken = default);

    Task<AuthorizedAudioDownload> ResolveAsync(
        DownloadQueueItem item, CancellationToken cancellationToken = default)
        => ResolveAsync(item.AudiobookId, cancellationToken);
}

/// <summary>
/// Implemented by handlers that can publish a book made of several audio files. A transport signals
/// this by returning a directory: its audio files, in natural name order, are the book's tracks.
/// </summary>
public interface IMultiFileDownloadCompletionHandler
{
    Task PublishTracksAsync(
        DownloadQueueItem item,
        IReadOnlyList<string> stagingFilePaths,
        CancellationToken cancellationToken = default);
}

public interface IAudioDownloadCompletionHandler
{
    /// <summary>
    /// Publishes a fully downloaded, unprotected audio file to the user's selected
    /// destination and attaches a playable local copy to the VØRATH catalogue.
    /// </summary>
    Task PublishAsync(
        DownloadQueueItem item,
        string stagingFilePath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Publishes provider-protected media without decrypting it or attaching it to the
/// local player. Implementations must retain the provider's protection.
/// </summary>
public interface IProtectedAudioDownloadCompletionHandler
{
    Task PublishProtectedAsync(
        DownloadQueueItem item,
        string stagingFilePath,
        AudioProtectionDescriptor protection,
        CancellationToken cancellationToken = default);
}

public sealed record AuthorizedAudioDownload(Uri DownloadUri, string DestinationPath)
{
    public AudioProtectionDescriptor Protection { get; init; } = AudioProtectionDescriptor.Unprotected;
    public IReadOnlyDictionary<string, string>? RequestHeaders { get; init; }
}

public sealed record DownloadQueueProgress(
    string AudiobookId,
    long BytesReceived,
    long? TotalBytes,
    double? Percentage,
    string? Stage = null);

/// <summary>
/// Executes one queued download using a provider-supplied authorized URL.
/// Only one item is processed at a time to limit bandwidth and memory use.
/// </summary>
public sealed class DownloadQueueWorker
{
    private readonly IDownloadQueue _queue;
    private readonly AudioFileDownloader _downloader;
    private readonly IAuthorizedAudioDownloadSource _source;
    private readonly IAudioDownloadCompletionHandler? _completionHandler;
    private readonly List<IDownloadTransport> _transports = [];
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _itemTokens = new();

    /// <summary>Stops one running book (it becomes Paused) without touching the others.</summary>
    public bool PauseItem(string audiobookId)
    {
        if (!_itemTokens.TryGetValue(audiobookId, out var source)) return false;
        try { Task.Run(() => source.Cancel()); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    public DownloadQueueWorker(
        IDownloadQueue queue,
        AudioFileDownloader downloader,
        IAuthorizedAudioDownloadSource source,
        IAudioDownloadCompletionHandler? completionHandler = null,
        IDirectAudiobookFetcher? directFetcher = null,
        Func<AudibleDownloadQuality>? quality = null,
        IEnumerable<IDownloadTransport>? transports = null)
    {
        // Other sources are tried first; the Audible pipeline keeps behaving exactly as before.
        if (transports is not null) _transports.AddRange(transports);
        if (directFetcher is not null) _transports.Add(new DirectFetcherTransport(directFetcher, quality));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _completionHandler = completionHandler;
    }

    /// <summary>Removes per-book partial data without clearing shared provider metadata or engine state.</summary>
    public async Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        foreach (var transport in _transports)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (transport.CanHandle(item) && transport is IDownloadCacheCleaner cleaner)
                await cleaner.RemovePartialCacheAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (_source is IDownloadCacheCleaner sourceCleaner)
            await sourceCleaner.RemovePartialCacheAsync(item, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Requeues items left in Downloading state after process death. The app does not
    /// automatically restart them on mobile data; the user starts the pending queue.
    /// </summary>
    public async Task<int> RecoverInterruptedDownloadsAsync(CancellationToken cancellationToken = default)
    {
        var items = await _queue.GetItemsAsync(cancellationToken);
        var recovered = 0;
        foreach (var item in items.Where(x => x.Status == DownloadStatus.Downloading))
        {
            // Provider IDs are routed through their own authorized source by
            // RoutedAudioDownloadSource. Requeueing them here preserves the same
            // restart behaviour as ordinary HTTPS downloads.
            await _queue.UpdateStatusAsync(
                item.AudiobookId, DownloadStatus.Queued, cancellationToken: cancellationToken);
            recovered++;
        }
        return recovered;
    }

    public async Task<bool> ProcessNextAsync(
        IProgress<DownloadQueueProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? preferredAudiobookId = null)
    {
        // The gate only covers choosing a book and marking it Downloading, so several
        // callers can each pick a different book and then transfer in parallel.
        await _runGate.WaitAsync(cancellationToken);
        var gateHeld = true;
        try
        {
            // Only Queued books are ever started here. A Paused book stays paused until the
            // user resumes it (which turns it back into Queued). The book the user just asked
            // for goes first; otherwise the oldest queued book.
            var item = PickNext(await _queue.GetItemsAsync(cancellationToken), preferredAudiobookId);

            if (item is null)
                return false;

            await _queue.UpdateStatusAsync(
                item.AudiobookId, DownloadStatus.Downloading,
                cancellationToken: cancellationToken);
            _runGate.Release();
            gateHeld = false;
            // Publish the state transition immediately, before provider URL
            // resolution or the first network read. The UI can show Pause now.
            progress?.Report(new DownloadQueueProgress(
                item.AudiobookId, item.BytesReceived, item.TotalBytes, item.ProgressPercentage));

            using var itemSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _itemTokens[item.AudiobookId] = itemSource;
            var itemToken = itemSource.Token;
            AuthorizedAudioDownload? target = null;
            QueueProgressReporter? transferProgress = null;
            string? directPath = null;
            try
            {
                var transport = _transports.FirstOrDefault(t => t.CanHandle(item));
                if (transport is not null)
                {
                    // Licence, unlock, and copying a book into the user's folder are heavy I/O.
                    // They must never run on the caller's (UI) thread or Android reports
                    // "app isn't responding".
                    var directProgress = new DirectProgress(_queue, item.AudiobookId, progress);
                    DiagnosticLog.Write($"worker start book={item.AudiobookId}");
                    directPath = await Task.Run(async () =>
                    {
                        var path = await transport.FetchAsync(item, directProgress, itemToken)
                            .ConfigureAwait(false);
                        await directProgress.FlushAsync().ConfigureAwait(false);
                        if (_completionHandler is not null)
                        {
                            directProgress.Report(new DownloadQueueProgress(
                                item.AudiobookId, 0, null, 100, "Saving"));
                            try
                            {
                                if (Directory.Exists(path))
                                {
                                    if (_completionHandler is not IMultiFileDownloadCompletionHandler multi)
                                        throw new InvalidOperationException("This build cannot save books made of several files.");
                                    var files = AudioTrackTimeline.NaturalOrder(
                                        Directory.GetFiles(path).Where(f => LocalAudioImportService.IsSupportedFileName(f)),
                                        f => Path.GetFileName(f)).ToList();
                                    if (files.Count == 0) throw new InvalidDataException("The download contained no audio files.");
                                    await multi.PublishTracksAsync(item, files, itemToken).ConfigureAwait(false);
                                }
                                else
                                    await _completionHandler.PublishAsync(item, path, itemToken)
                                        .ConfigureAwait(false);
                            }
                            catch (DownloadFailureException) { throw; }
                            catch (Exception publishException) when (publishException is not OperationCanceledException)
                            {
                                throw new DownloadFailureException(
                                    DownloadDiagnostics.Describe("Saving to your folder", publishException),
                                    publishException);
                            }
                        }
                        return path;
                    }, CancellationToken.None).ConfigureAwait(true);
                    DiagnosticLog.Write("worker marking completed");
                    await _queue.UpdateStatusAsync(
                        item.AudiobookId, DownloadStatus.Completed,
                        cancellationToken: itemToken);
                    DiagnosticLog.Phase = "idle";
                    DiagnosticLog.Write("worker completed");
                    return true;
                }

                // Some Audible API adapters cannot pass a CancellationToken to the
                // underlying licence request. Race the await against cancellation so
                // Pause responds immediately even when provider resolution is pending.
                target = await AwaitWithCancellationAsync(
                    _source.ResolveAsync(item, itemToken), itemToken);
                if (target is null)
                    throw new InvalidOperationException("The audio provider returned no download target.");

                transferProgress = new QueueProgressReporter(_queue, item.AudiobookId, progress);
                var result = await _downloader.DownloadAsync(
                    target.DownloadUri,
                    target.DestinationPath,
                    transferProgress,
                    itemToken,
                    target.RequestHeaders);
                await transferProgress.FlushAsync();

                if (target.Protection.RequiresProtectedMediaPipeline)
                {
                    if (_completionHandler is not IProtectedAudioDownloadCompletionHandler protectedPublisher)
                        throw new NotSupportedException(
                            "Audible granted protected media, but this build has no protected-file publisher.");

                    await protectedPublisher.PublishProtectedAsync(
                        item, result.FilePath, target.Protection, itemToken);
                    await _queue.UpdateStatusAsync(
                        item.AudiobookId, DownloadStatus.Protected,
                        cancellationToken: itemToken);
                }
                else
                {
                    if (_completionHandler is not null)
                        await _completionHandler.PublishAsync(item, result.FilePath, itemToken);

                    await _queue.UpdateStatusAsync(
                        item.AudiobookId, DownloadStatus.Completed,
                        cancellationToken: itemToken);
                }
                return true;
            }
            catch (Exception) when (itemToken.IsCancellationRequested)
            {
                // Pausing stops a transport in many ways (cancelled task, closed stream, stopped
                // engine). Whatever it throws once the user asked to stop is a pause, not a failure.
                if (transferProgress is not null)
                    await transferProgress.FlushAsync();
                await TrySetStatusAsync(item.AudiobookId, DownloadStatus.Paused, null);
                if (cancellationToken.IsCancellationRequested)
                    throw; // the whole run was paused
                return true; // only this book was paused; keep serving the queue
            }
            catch (Exception exception)
            {
                if (transferProgress is not null)
                    await transferProgress.FlushAsync();
                // Provider/network exceptions can include signed media URLs or query tokens.
                // Persist only a stable, user-safe category; never store raw exception text.
                DiagnosticLog.Write($"worker failed book={item.AudiobookId} {exception.GetType().Name}"
                    + (exception is TorrentException or TelegramDownloadException ? ": " + exception.Message : string.Empty));
                await TrySetStatusAsync(item.AudiobookId, DownloadStatus.Failed, GetSafeFailureMessage(exception));
                return true;
            }
            finally
            {
                _itemTokens.TryRemove(item.AudiobookId, out _);
                // The app's completion handler copies into SAF and app-private storage.
                // Do not retain staging copies after publication or a failed attempt.
                if (_completionHandler is not null && target is not null)
                    TryDeleteStagingFile(target.DestinationPath);
                if (_completionHandler is not null && directPath is not null)
                    TryDeleteStagingFile(directPath);
            }
        }
        finally
        {
            if (gateHeld)
                _runGate.Release();
        }
    }

    // A book removed from the queue while it was stopping no longer exists; that is fine.
    private async Task TrySetStatusAsync(string id, DownloadStatus status, string? error)
    {
        try { await _queue.UpdateStatusAsync(id, status, error, CancellationToken.None); }
        catch (KeyNotFoundException) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>Chooses the next book to run. Paused, failed and finished books are never chosen.</summary>
    public static DownloadQueueItem? PickNext(IEnumerable<DownloadQueueItem> items, string? preferredAudiobookId = null)
    {
        var queued = items.Where(x => x.Status == DownloadStatus.Queued).ToList();
        if (preferredAudiobookId is not null &&
            queued.FirstOrDefault(x => x.AudiobookId == preferredAudiobookId) is { } preferred)
            return preferred;
        return queued.OrderBy(x => x.AddedAtUtc).FirstOrDefault();
    }

    private static void TryDeleteStagingFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class DirectProgress(
        IDownloadQueue queue,
        string audiobookId,
        IProgress<DownloadQueueProgress>? progress) : IProgress<DownloadQueueProgress>
    {
        private DownloadQueueProgress? _last;
        private DateTimeOffset _lastPersisted = DateTimeOffset.MinValue;

        public void Report(DownloadQueueProgress value)
        {
            if (value.Stage == "Saving" && _last is { } before)
                value = value with { BytesReceived = before.BytesReceived, TotalBytes = before.TotalBytes };
            _last = value;
            progress?.Report(value);
            var now = DateTimeOffset.UtcNow;
            if (now - _lastPersisted < TimeSpan.FromSeconds(1)) return;
            _lastPersisted = now;
            _ = Persist(value);
        }

        public Task FlushAsync() => _last is { } v ? Persist(v) : Task.CompletedTask;

        private async Task Persist(DownloadQueueProgress v)
        {
            try { await queue.UpdateProgressAsync(audiobookId, v.BytesReceived, v.TotalBytes, CancellationToken.None); }
            catch (Exception) { /* A progress checkpoint must never fail the download. */ }
        }
    }

    private sealed class QueueProgressReporter(
        IDownloadQueue queue,
        string audiobookId,
        IProgress<DownloadQueueProgress>? progress) : IProgress<AudioDownloadProgress>
    {
        private readonly object _gate = new();
        private Task _pendingWrite = Task.CompletedTask;
        private long _lastPersistedBytes;
        private long? _lastPersistedTotal;
        private DateTimeOffset _lastPersistedAt = DateTimeOffset.MinValue;
        private AudioDownloadProgress? _lastValue;

        public void Report(AudioDownloadProgress value)
        {
            progress?.Report(new DownloadQueueProgress(
                audiobookId, value.BytesReceived, value.TotalBytes, value.Percentage));

            var now = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                _lastValue = value;
                if (value.BytesReceived - _lastPersistedBytes < 1024 * 1024 &&
                    value.TotalBytes == _lastPersistedTotal &&
                    now - _lastPersistedAt < TimeSpan.FromSeconds(1))
                    return;

                ScheduleWrite(value, now);
            }
        }

        public Task FlushAsync()
        {
            lock (_gate)
            {
                if (_lastValue is { } value &&
                    (value.BytesReceived != _lastPersistedBytes || value.TotalBytes != _lastPersistedTotal))
                    ScheduleWrite(value, DateTimeOffset.UtcNow);
                return _pendingWrite;
            }
        }

        private void ScheduleWrite(AudioDownloadProgress value, DateTimeOffset now)
        {
            _lastPersistedBytes = value.BytesReceived;
            _lastPersistedTotal = value.TotalBytes;
            _lastPersistedAt = now;
            _pendingWrite = _pendingWrite.ContinueWith(
                async _ =>
                {
                    try
                    {
                        await queue.UpdateProgressAsync(
                            audiobookId, value.BytesReceived, value.TotalBytes,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // A progress checkpoint must never interrupt the media stream.
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private static async Task<T> AwaitWithCancellationAsync<T>(
        Task<T> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A provider adapter may not be able to cancel its underlying request.
            // Observe any later fault so the abandoned request cannot surface an
            // unobserved task exception after the queue has already paused.
            _ = operation.ContinueWith(
                static completed => { _ = completed.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private static string GetSafeFailureMessage(Exception exception) => exception switch
    {
        DownloadFailureException => exception.Message,
        // Messages of our own source transports are written for the user and never carry URLs or tokens.
        TorrentException or TelegramDownloadException => exception.Message,
        HttpRequestException => "The download request failed. Check your connection and retry.",
        InvalidDataException => "The downloaded audio failed validation.",
        UnauthorizedAccessException => "The app cannot write to the selected download location.",
        InvalidOperationException => "The provider could not authorize this download.",
        ArgumentException => exception.Message,
        _ => "The download could not be completed. Please retry."
    };
}
