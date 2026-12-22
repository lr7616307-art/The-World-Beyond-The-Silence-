using Android.Content;
using System.Collections.Concurrent;
using Libation.Mobile.Core;
using Libation.Mobile.Audible;
using Libation.Mobile.UI.Views;

namespace Libation.Mobile.Android;

/// <summary>UI adapter for the playback service, including crash-safe session recovery.</summary>
public sealed class AndroidLocalAudioPlayer : ILocalAudioPlayer, ITelegramProgressiveAudioPlayer, IStreamingAudioPlayer, ILocalAudioPlayerStateNotifier, ILocalAudioPlayerCompletionNotifier, ISleepTimerAudioPlayer, IChapterPositionAudioPlayer
{
    private static Context AppContext => global::Android.App.Application.Context;

    public event EventHandler? PlaybackStateChanged;
    public event EventHandler<AudioPlaybackCompletedEventArgs>? PlaybackCompleted;

    public AndroidLocalAudioPlayer()
    {
        AndroidLocalAudioPlaybackService.PlaybackStateChanged += OnServicePlaybackStateChanged;
        AndroidLocalAudioPlaybackService.LocalAudioPlaybackCompleted += OnServiceLocalAudioPlaybackCompleted;

        // Rehydrate the last session when the app is opened after a process death
        // or device restart. The saved play/pause state is respected.
        var widevineSnapshot = WidevinePlaybackRecoveryStore.Load(AppContext);
        if (widevineSnapshot is not null)
        {
            _ = RestoreWidevinePlaybackAsync(widevineSnapshot);
            return;
        }

        var snapshot = PlaybackRecoveryStore.Load(AppContext);
        if (snapshot is not null)
        {
            var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionRestore);
            if (global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.O)
                AppContext.StartForegroundService(intent);
            else
                AppContext.StartService(intent);
        }
    }

    private static async Task RestoreWidevinePlaybackAsync(WidevinePlaybackRecoverySnapshot snapshot)
    {
        try
        {
            var factory = MainView.PlatformWidevinePlaybackCoordinatorFactory;
            if (factory is null)
                return;

            var coordinator = await factory(CancellationToken.None).ConfigureAwait(false);
            if (coordinator is null)
                return;

            await coordinator.PlayAsync(
                snapshot.Asin,
                snapshot.Title,
                snapshot.PositionMilliseconds,
                snapshot.WasPlaying,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Keep the non-secret checkpoint so the next app launch can retry.
            // The UI can still open and the DRM/cache failure is not logged.
        }
    }

    private PlaybackRecoverySnapshot? Recovery => PlaybackRecoveryStore.Load(AppContext);

    // Once ExoPlayer has been created, all values come from that live engine.
    // The saved snapshot is only a fallback while its service is being restored.
    public bool IsPlaying => AndroidLocalAudioPlaybackService.HasActivePlayer
        ? AndroidLocalAudioPlaybackService.IsPlaying
        : Recovery?.WasPlaying == true;
    public string? CurrentFilePath => AndroidLocalAudioPlaybackService.CurrentFilePath ?? Recovery?.FilePath;
    public long PositionMilliseconds => AndroidLocalAudioPlaybackService.HasActivePlayer
        ? AndroidLocalAudioPlaybackService.PositionMilliseconds
        : Recovery?.PositionMilliseconds ?? 0;
    public long DurationMilliseconds => AndroidLocalAudioPlaybackService.HasActivePlayer
        ? AndroidLocalAudioPlaybackService.DurationMilliseconds
        : Recovery?.DurationMilliseconds ?? 0;
    public float PlaybackSpeed => AndroidLocalAudioPlaybackService.HasActivePlayer
        ? AndroidLocalAudioPlaybackService.PlaybackSpeed
        : Recovery?.PlaybackSpeed ?? 1f;

    private void OnServicePlaybackStateChanged()
        => PlaybackStateChanged?.Invoke(this, EventArgs.Empty);

    private void OnServiceLocalAudioPlaybackCompleted(string filePath, long durationMilliseconds)
        => PlaybackCompleted?.Invoke(this, new AudioPlaybackCompletedEventArgs(filePath, durationMilliseconds));

    public void Play(string filePath, long startPositionMilliseconds = 0, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Libation.Mobile.Core.AudioPath.Exists(filePath))
            throw new FileNotFoundException("Imported audiobook audio was not found.", filePath);
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionPlay);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraFilePath, filePath);
        if (!string.IsNullOrWhiteSpace(title)) intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTitle, title);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraPosition, Math.Max(0, startPositionMilliseconds));
        StartService(intent, foreground: true);
    }

    private static readonly ConcurrentDictionary<string, Stream> ProgressiveStreams = new(StringComparer.Ordinal);

    public void PlayProgressive(Stream stream, string mimeType, long startPositionMilliseconds = 0, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(stream);
        var token = Guid.NewGuid().ToString("N");
        if (!ProgressiveStreams.TryAdd(token, stream))
            throw new InvalidOperationException("Could not register the progressive Telegram stream.");

        try
        {
            var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionPlay);
            intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraProgressiveStreamToken, token);
            intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraProgressiveMimeType,
                string.IsNullOrWhiteSpace(mimeType) ? "audio/*" : mimeType);
            intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraFilePath, "telegram-progressive://" + token);
            if (!string.IsNullOrWhiteSpace(title)) intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTitle, title);
            intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraPosition, Math.Max(0, startPositionMilliseconds));
            StartService(intent, foreground: true);
        }
        catch
        {
            if (ProgressiveStreams.TryRemove(token, out var abandoned))
                abandoned.Dispose();
            throw;
        }
    }

    internal static Stream? TakeProgressiveStream(string token)
        => ProgressiveStreams.TryRemove(token, out var stream) ? stream : null;

    internal static void DiscardProgressiveStream(string token)
    {
        if (ProgressiveStreams.TryRemove(token, out var stream))
        {
            try { stream.Dispose(); } catch (Exception) { }
        }
    }

    public void PlayStream(Uri streamUri, long startPositionMilliseconds = 0, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(streamUri);
        if (!streamUri.IsAbsoluteUri || streamUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Only absolute HTTPS audio streams are supported.", nameof(streamUri));
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionPlay);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraFilePath, streamUri.AbsoluteUri);
        if (!string.IsNullOrWhiteSpace(title)) intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTitle, title);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraPosition, Math.Max(0, startPositionMilliseconds));
        StartService(intent, foreground: true);
    }

    public void PlayTracks(IReadOnlyList<AudioTrack> tracks, long startPositionMilliseconds = 0, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(tracks);
        if (tracks.Count == 0) throw new ArgumentException("At least one track is required.", nameof(tracks));
        if (tracks.Count == 1) { Play(tracks[0].Path, startPositionMilliseconds, title); return; }
        foreach (var track in tracks)
            if (!Libation.Mobile.Core.AudioPath.Exists(track.Path))
                throw new FileNotFoundException("An imported audiobook audio file was not found.", track.Path);
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionPlay);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraFilePath, tracks[0].Path);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTrackPaths, tracks.Select(t => t.Path).ToArray());
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTrackDurations, tracks.Select(t => t.SafeDuration).ToArray());
        if (!string.IsNullOrWhiteSpace(title)) intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTitle, title);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraPosition, Math.Max(0, startPositionMilliseconds));
        StartService(intent, foreground: true);
    }

    /// <summary>
    /// Starts protected Audible DASH playback through Media3 using a persisted
    /// Android Widevine offline key-set identifier. The identifier is passed
    /// only in an explicit in-app service intent and is never written to recovery
    /// preferences or the audiobook catalogue.
    /// </summary>
    public static void StartWidevineDash(
        Uri manifestUri,
        byte[] offlineKeySetId,
        string title,
        string accountId,
        string asin,
        int[] streamKeyValues,
        string contentVersionKey,
        long startPositionMilliseconds = 0,
        bool autoPlay = true)
    {
        ArgumentNullException.ThrowIfNull(manifestUri);
        ArgumentNullException.ThrowIfNull(offlineKeySetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(asin);
        ArgumentNullException.ThrowIfNull(streamKeyValues);

        if (!manifestUri.IsAbsoluteUri ||
            !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            manifestUri.UserInfo.Length != 0)
            throw new ArgumentException("Protected Audible playback requires an HTTPS DASH manifest.", nameof(manifestUri));
        if (offlineKeySetId.Length is 0 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(offlineKeySetId));
        if (asin.Length != 10 || asin.Any(character => !char.IsAsciiLetterOrDigit(character)))
            throw new ArgumentException("A valid Audible ASIN is required.", nameof(asin));
        if (streamKeyValues.Length is 0 or > 384 || streamKeyValues.Length % 3 != 0 ||
            streamKeyValues.Any(value => value < 0))
            throw new ArgumentException("The offline DASH audio stream selection is invalid.", nameof(streamKeyValues));
        if (!AudibleWidevineCacheIdentity.IsValidContentVersionKey(contentVersionKey))
            throw new ArgumentException("The Audible cache content-version key is invalid.", nameof(contentVersionKey));

        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionPlayWidevineDash);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraManifestUri, manifestUri.AbsoluteUri);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraOfflineKeySetId, offlineKeySetId);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraTitle, title);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraWidevineAccountId, accountId);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraWidevineAsin, asin);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraWidevineStreamKeys, streamKeyValues);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraWidevineContentVersionKey, contentVersionKey);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraPosition, Math.Max(0, startPositionMilliseconds));
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraAutoPlay, autoPlay);
        StartService(intent, foreground: true);
    }

    /// <summary>
    /// Starts protected playback and waits until Media3 reports STATE_READY.
    /// A successful service start alone is not treated as successful playback.
    /// </summary>
    public static async Task StartWidevineDashAsync(
        Uri manifestUri,
        byte[] offlineKeySetId,
        string title,
        string accountId,
        string asin,
        int[] streamKeyValues,
        string contentVersionKey,
        long startPositionMilliseconds = 0,
        bool autoPlay = true,
        CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnReady(string readyAsin)
        {
            if (string.Equals(readyAsin, asin, StringComparison.OrdinalIgnoreCase))
                completion.TrySetResult(true);
        }

        void OnFailed(string failedAsin, string safeMessage)
        {
            if (string.Equals(failedAsin, asin, StringComparison.OrdinalIgnoreCase))
                completion.TrySetException(new InvalidOperationException(safeMessage));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout.Token);
        AndroidLocalAudioPlaybackService.WidevinePlaybackReady += OnReady;
        AndroidLocalAudioPlaybackService.WidevinePlaybackFailed += OnFailed;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            StartWidevineDash(
                manifestUri,
                offlineKeySetId,
                title,
                accountId,
                asin,
                streamKeyValues,
                contentVersionKey,
                startPositionMilliseconds,
                autoPlay);

            try
            {
                await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await AndroidLocalAudioPlaybackService.StopWidevinePlaybackIfCurrentAsync(
                    asin, CancellationToken.None).ConfigureAwait(false);
                throw new TimeoutException(
                    "Android did not confirm that the saved Audible offline stream became ready within 30 seconds.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await AndroidLocalAudioPlaybackService.StopWidevinePlaybackIfCurrentAsync(
                    asin, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            AndroidLocalAudioPlaybackService.WidevinePlaybackReady -= OnReady;
            AndroidLocalAudioPlaybackService.WidevinePlaybackFailed -= OnFailed;
        }
    }

    public void Pause() { ObjectDisposedException.ThrowIf(_disposed, this); AppContext.StartService(CreateIntent(AndroidLocalAudioPlaybackService.ActionPause)); }
    public void Resume() { ObjectDisposedException.ThrowIf(_disposed, this); AppContext.StartService(CreateIntent(AndroidLocalAudioPlaybackService.ActionResume)); }

    public void Seek(long positionMilliseconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionSeek);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraPosition, Math.Max(0, positionMilliseconds));
        AppContext.StartService(intent);
    }

    public SleepTimerSnapshot? GetSleepTimer()
    {
        var preferences = AppContext.GetSharedPreferences("vorath_sleep_timer", FileCreationMode.Private);
        var deadlineTicks = preferences?.GetLong("deadline_utc_ticks", 0) ?? 0;
        var chapterPosition = preferences?.GetLong("chapter_position_ms", -1) ?? -1;
        if (deadlineTicks <= 0 && chapterPosition < 0) return null;
        DateTimeOffset? deadline = deadlineTicks > 0
            ? new DateTimeOffset(deadlineTicks, TimeSpan.Zero) : null;
        return new SleepTimerSnapshot(deadline, chapterPosition >= 0 ? chapterPosition : null);
    }

    public void SetSleepTimer(DateTimeOffset? deadline, long? chapterPositionMilliseconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionSetSleepTimer);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraSleepDeadlineUtcTicks, deadline?.UtcDateTime.Ticks ?? 0);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraSleepChapterPosition, chapterPositionMilliseconds ?? -1);
        AppContext.StartService(intent);
    }

    public void CancelSleepTimer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AppContext.StartService(CreateIntent(AndroidLocalAudioPlaybackService.ActionCancelSleepTimer));
    }
    public void SetChapterPositions(IEnumerable<long> chapterStartPositionsMilliseconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(chapterStartPositionsMilliseconds);
        var positions = chapterStartPositionsMilliseconds.Where(x => x >= 0).Distinct().OrderBy(x => x).ToArray();
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionSetChapterPositions);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraChapterPositions, positions);
        AppContext.StartService(intent);
    }

    public void SetChapterMetadata(IEnumerable<AudiobookChapter> chapters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(chapters);
        var ordered = chapters
            .Where(chapter => chapter.StartPositionMilliseconds >= 0)
            .OrderBy(chapter => chapter.StartPositionMilliseconds)
            .ToArray();
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionSetChapterPositions);
        intent.PutExtra(
            AndroidLocalAudioPlaybackService.ExtraChapterPositions,
            ordered.Select(chapter => chapter.StartPositionMilliseconds).ToArray());
        intent.PutExtra(
            AndroidLocalAudioPlaybackService.ExtraChapterTitles,
            ordered.Select(chapter => chapter.Title ?? string.Empty).ToArray());
        AppContext.StartService(intent);
    }

    public void SetArtwork(string? coverImagePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionSetArtwork);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraArtworkPath, coverImagePath);
        AppContext.StartService(intent);
    }

    public void SetPlaybackSpeed(float speed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (float.IsNaN(speed) || float.IsInfinity(speed)) throw new ArgumentOutOfRangeException(nameof(speed));
        var intent = CreateIntent(AndroidLocalAudioPlaybackService.ActionSetSpeed);
        intent.PutExtra(AndroidLocalAudioPlaybackService.ExtraSpeed, Libation.Mobile.Core.PlaybackSpeedRules.Normalize(speed));
        AppContext.StartService(intent);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AndroidLocalAudioPlaybackService.PlaybackStateChanged -= OnServicePlaybackStateChanged;
        AndroidLocalAudioPlaybackService.LocalAudioPlaybackCompleted -= OnServiceLocalAudioPlaybackCompleted;
    }
    private bool _disposed;

    private static Intent CreateIntent(string action) => new Intent(AppContext, typeof(AndroidLocalAudioPlaybackService)).SetAction(action);
    private static void StartService(Intent intent, bool foreground = false)
    {
        if (foreground && global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.O)
            AppContext.StartForegroundService(intent);
        else
            AppContext.StartService(intent);
    }
}
