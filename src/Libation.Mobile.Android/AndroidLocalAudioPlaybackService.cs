using Android.App;
using Android.Widget;
using Android.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Dash;
using AndroidX.Media3.ExoPlayer.Source;
using Android.Media;
using Android.OS;
using Libation.Mobile.Audible;
using Android.Graphics;
using NativeMediaMetadata = Android.Media.MediaMetadata;
using NativeMediaSession = Android.Media.Session.MediaSession;
using NativePlaybackState = Android.Media.Session.PlaybackState;
using NativePlaybackStateCode = Android.Media.Session.PlaybackStateCode;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Java.Util;

namespace Libation.Mobile.Android;

/// <summary>Owns audiobook playback independently of the Avalonia view lifecycle.</summary>
[Service(Name = "org.libationmobile.app.AndroidLocalAudioPlaybackService", Exported = false)]
public sealed class AndroidLocalAudioPlaybackService : Service, IPlayerListener
{
    public const string ActionPlay = "org.libationmobile.app.action.PLAY";
    public const string ActionPlayWidevineDash = "org.libationmobile.app.action.PLAY_WIDEVINE_DASH";
    public const string ActionPause = "org.libationmobile.app.action.PAUSE";
    public const string ActionResume = "org.libationmobile.app.action.RESUME";
    public const string ActionDismissNotification = "org.libationmobile.app.action.DISMISS_NOTIFICATION";
    public const string ActionSeek = "org.libationmobile.app.action.SEEK";
    public const string ActionRewind = "org.libationmobile.app.action.REWIND";
    public const string ActionForward = "org.libationmobile.app.action.FORWARD";
    public const string ActionPreviousChapter = "org.libationmobile.app.action.PREVIOUS_CHAPTER";
    public const string ActionNextChapter = "org.libationmobile.app.action.NEXT_CHAPTER";
    public const string ActionSetChapterPositions = "org.libationmobile.app.action.SET_CHAPTER_POSITIONS";
    public const string ActionSetSpeed = "org.libationmobile.app.action.SET_SPEED";
    public const string ActionRestore = "org.libationmobile.app.action.RESTORE";
    public const string ActionSetSleepTimer = "org.libationmobile.app.action.SET_SLEEP_TIMER";
    public const string ActionCancelSleepTimer = "org.libationmobile.app.action.CANCEL_SLEEP_TIMER";
    public const string ActionSaveNote = "org.libationmobile.app.action.SAVE_NOTE";
    public const string ActionSetArtwork = "org.libationmobile.app.action.SET_ARTWORK";
    public const string ExtraFilePath = "file_path";
    public const string ExtraProgressiveStreamToken = "progressive_stream_token";
    public const string ExtraProgressiveMimeType = "progressive_mime_type";
    public const string ExtraTrackPaths = "track_paths";
    public const string ExtraTrackDurations = "track_durations";
    public const string ExtraManifestUri = "widevine_manifest_uri";
    public const string ExtraOfflineKeySetId = "widevine_offline_key_set_id";
    public const string ExtraWidevineAccountId = "widevine_account_id";
    public const string ExtraWidevineAsin = "widevine_asin";
    public const string ExtraWidevineStreamKeys = "widevine_stream_keys";
    public const string ExtraWidevineContentVersionKey = "widevine_content_version_key";
    public const string ExtraTitle = "title";
    public const string ExtraArtworkPath = "artwork_path";
    public const string ExtraChapterPositions = "chapter_positions";
    public const string ExtraChapterTitles = "chapter_titles";
    public const string ExtraPosition = "position_ms";
    public const string ExtraSpeed = "playback_speed";
    public const string ExtraAutoPlay = "auto_play";
    public const string ExtraSleepDeadlineUtcTicks = "sleep_deadline_utc_ticks";
    public const string ExtraSleepChapterPosition = "sleep_chapter_position";

    private const string ChannelId = "libation_audiobook_playback";
    private const int NotificationId = 4102;
    private static readonly UUID WidevineUuid = UUID.FromString("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed");
    private IExoPlayer? _player;
    private string _title = "Audiobook";
    private string? _currentFilePath;
    // Multi-file books: ordered paths and declared durations. Empty for ordinary single-file playback.
    private string[] _trackPaths = [];
    private long[] _trackDurations = [];
    private IReadOnlyList<Libation.Mobile.Core.AudioTrack> Timeline => _trackPaths.Length < 2 ? [] :
        _trackPaths.Select((path, i) => new Libation.Mobile.Core.AudioTrack(path, i < _trackDurations.Length ? _trackDurations[i] : 0)).ToArray();
    private bool IsMultiTrack => _trackPaths.Length > 1;
    private bool _isWidevinePlayback;
    private bool _isProgressiveTelegramPlayback;
    private bool _completionPublished;
    private int _lastStartId;
    private bool _notificationDismissed = true;
    private bool _isForeground;
    private string? _widevineAsin;
    private string? _coverImagePath;
    private Bitmap? _coverBitmap;
    private float _playbackSpeed = 1f;
    private Handler? _checkpointHandler;
    private Java.Lang.Runnable? _checkpointRunnable;
    private Java.Lang.Runnable? _tickRunnable;
    private Java.Lang.Runnable? _pauseGraceRunnable;
    private Java.Lang.Runnable? _sleepTimerRunnable;
    private long? _sleepDeadlineUtcTicks;
    private long? _sleepChapterPositionMilliseconds;
    private NativeMediaSession? _mediaSession;
    private PlaybackSessionCallback? _mediaSessionCallback;
    private string? _lastSessionMetadataKey;
    private string[] _chapterTitles = [];
    private long? _pausedAtUtcTicks;

    private readonly record struct ChapterPlaybackInfo(
        string Title,
        long StartMilliseconds,
        long DurationMilliseconds,
        long ElapsedMilliseconds);

    public static AndroidLocalAudioPlaybackService? Current { get; private set; }
    public static event Action? PlaybackStateChanged;
    public static event Action<string, long>? LocalAudioPlaybackCompleted;
    public static event Action<string>? WidevinePlaybackReady;
    public static event Action<string, string>? WidevinePlaybackFailed;
    public static bool HasActivePlayer => Current?._player is not null;
    public static bool IsPlaying => Current?._player?.IsPlaying ?? false;
    public static string? CurrentFilePath => Current?._currentFilePath;
    public static long PositionMilliseconds => Current?.ReadPosition() ?? 0;
    public static long DurationMilliseconds => Current?.ReadDuration() ?? 0;
    public static float PlaybackSpeed => Current?._playbackSpeed ?? 1f;

    /// <summary>
    /// Stops this title's protected player on the Android main looper before its
    /// offline licence or cache is removed. Clear-audio playback is unaffected.
    /// </summary>
    public static async Task StopWidevinePlaybackIfCurrentAsync(
        string asin,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asin);
        var service = Current;
        if (service is null ||
            !service._isWidevinePlayback ||
            !string.Equals(service._widevineAsin, asin, StringComparison.OrdinalIgnoreCase))
            return;

        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void StopOnMainLooper()
        {
            try
            {
                if (Current == service &&
                    service._isWidevinePlayback &&
                    string.Equals(service._widevineAsin, asin, StringComparison.OrdinalIgnoreCase))
                {
                    service.StopPlayback();
                    service.StopSelf();
                    service.PublishPlaybackState();
                }
                completion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }

        if (Looper.MyLooper() == Looper.MainLooper)
        {
            StopOnMainLooper();
        }
        else
        {
            var handler = service._checkpointHandler ?? new Handler(Looper.MainLooper!);
            if (!handler.Post(new Java.Lang.Runnable(StopOnMainLooper)))
                throw new InvalidOperationException("Unable to stop protected playback before removing the offline title.");
        }

        await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        Current = this;
        PublishPlaybackState();
        CreateNotificationChannel();
        _checkpointHandler = new Handler(Looper.MainLooper!);
        RestorePauseTimestamp();
        if (IsPauseGracePeriod()) SchedulePauseGraceExpiration();
        _mediaSession = new NativeMediaSession(this, "VORATH-Audiobook");
        _mediaSessionCallback = new PlaybackSessionCallback(this);
        _mediaSession.SetCallback(_mediaSessionCallback, _checkpointHandler);
        _checkpointRunnable = new Java.Lang.Runnable(() =>
        {
            SavePlaybackSnapshot();
            if (_checkpointRunnable is not null)
                _checkpointHandler?.PostDelayed(_checkpointRunnable, 5_000);
        });
        _checkpointHandler.PostDelayed(_checkpointRunnable, 5_000);
        // While playing, refresh the notification every 2 seconds so a chapter that ends by itself,
        // and the progress bar, update without needing a pause or a skip.
        _tickRunnable = new Java.Lang.Runnable(() =>
        {
            try { if (_player?.PlayWhenReady == true) UpdateNotification(); } catch (Exception) { }
            if (_tickRunnable is not null) _checkpointHandler?.PostDelayed(_tickRunnable, 2_000);
        });
        _checkpointHandler.PostDelayed(_tickRunnable, 2_000);
        Libation.Mobile.Core.PlayerSettingsStore.Changed += OnPlayerSettingsChanged;
        RestoreSleepTimer();
        _sleepTimerRunnable = new Java.Lang.Runnable(CheckSleepTimer);
        _checkpointHandler.PostDelayed(_sleepTimerRunnable, 1_000);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        _lastStartId = startId;
        var requestedAction = intent?.Action;
        var requestedAsin = intent?.GetStringExtra(ExtraWidevineAsin);
        // Android kills the app if startForegroundService() is not followed by startForeground().
        if (requestedAction is ActionPlay or ActionPlayWidevineDash or ActionResume or ActionRestore)
            SatisfyForegroundRequirement();
        try
        {
            // A notification can outlive the service process. Restore the saved session
            // before dispatching transport actions so taps still operate on the right book.
            if (_player is null && requestedAction is
                (ActionPause or ActionSeek or ActionRewind or ActionForward or
                 ActionPreviousChapter or ActionNextChapter or ActionSetChapterPositions or ActionSetArtwork))
                RestoreSavedPlayback();

            switch (intent?.Action)
            {
                case ActionPlay:
                    StartPlayback(intent);
                    break;
                case ActionPlayWidevineDash:
                    StartWidevineDashPlayback(intent);
                    break;
                case ActionPause:
                    PauseWithOptionalFade(() =>
                    {
                        MarkPlaybackPaused();
                        SavePlaybackSnapshot();
                        UpdateNotification();
                    });
                    break;
                case ActionResume:
                    _notificationDismissed = false;
                    ClearPlaybackPausedTimestamp();
                    if (_player is null)
                    {
                        RestoreSavedPlayback(forceAutoPlay: true);
                    }
                    else
                    {
                        if (!_player.IsPlaying)
                        {
                            PromoteToForeground(BuildNotification());
                            AutoRewindBeforeResume();
                            PlayWithOptionalFadeIn();
                        }
                        else
                        {
                            // Resume pressed while a pause fade is still running: bring the volume back up.
                            ResumeFromPauseFade();
                        }
                    }
                    SavePlaybackSnapshot();
                    UpdateNotification();
                    break;
                case ActionDismissNotification:
                    // Respect the pause grace period and never dismiss active playback.
                    if (_player?.IsPlaying == true || IsPauseGracePeriod())
                        UpdateNotification();
                    else
                        DismissPlaybackNotification();
                    break;
                case ActionSeek:
                    if (_player is not null)
                    {
                        SeekToBookPosition(Math.Max(0, intent.GetLongExtra(ExtraPosition, 0)));
                        SavePlaybackSnapshot();
                    }
                    break;
                case ActionRewind:
                    SeekBy(-Libation.Mobile.Core.PlayerSettingsStore.Current.SkipBackSeconds * 1000L);
                    break;
                case ActionForward:
                    SeekBy(Libation.Mobile.Core.PlayerSettingsStore.Current.SkipForwardSeconds * 1000L);
                    break;
                case ActionPreviousChapter:
                    SeekChapter(forward: false);
                    break;
                case ActionNextChapter:
                    SeekChapter(forward: true);
                    break;
                case ActionSaveNote:
                    SaveNoteFromNotification();
                    break;
                case ActionSetSpeed:
                    SetPlaybackSpeed(intent.GetFloatExtra(ExtraSpeed, 1f));
                    SavePlaybackSnapshot();
                    break;
                case ActionRestore:
                    RestoreSavedPlayback();
                    break;
                case ActionSetSleepTimer:
                    SetSleepTimer(intent);
                    break;
                case ActionCancelSleepTimer:
                    ClearSleepTimer();
                    break;
                case ActionSetArtwork:
                    SetArtwork(intent.GetStringExtra(ExtraArtworkPath));
                    SavePlaybackSnapshot();
                    UpdateNotification();
                    break;
                case ActionSetChapterPositions:
                    SetChapterPositions(
                        intent.GetLongArrayExtra(ExtraChapterPositions),
                        intent.GetStringArrayExtra(ExtraChapterTitles));
                    UpdateNotification();
                    break;
            }
        }
        catch (Exception)
        {
            // A transient restore failure must not erase the only saved
            // position. A later app launch can retry recovery.
            // A failed command must not discard the last known-good resume point.
            // This also protects the previous audiobook when a new Play request is invalid.
            if (requestedAction == ActionPlayWidevineDash && IsValidAsin(requestedAsin))
                PublishWidevinePlaybackFailed(
                    requestedAsin!,
                    "Android could not prepare the protected Audible offline stream. Check the saved offline licence and cached audio, then retry.");

            // If player construction failed before the stream was handed to Media3,
            // remove the process-local registration so its TDLib observer is not leaked.
            if (requestedAction == ActionPlay &&
                intent?.GetStringExtra(ExtraProgressiveStreamToken) is { Length: > 0 } progressiveToken)
                AndroidLocalAudioPlayer.DiscardProgressiveStream(progressiveToken);

            SatisfyForegroundRequirement();
            StopPlayback(clearRecovery: false);
            try { StopForeground(StopForegroundFlags.Remove); } catch (Exception) { }
            _isForeground = false;
            StopSelf(startId);
        }

        PublishPlaybackState();
        return StartCommandResult.NotSticky;
    }

    private void AutoRewindBeforeResume()
    {
        var seconds = Libation.Mobile.Core.PlayerSettingsStore.Current.AutoRewindSeconds;
        if (seconds > 0) { try { SeekBy(-seconds * 1000L); } catch (Exception) { } }
    }

    private void SatisfyForegroundRequirement()
    {
        if (_isForeground) return;
        try
        {
            StartForeground(NotificationId, BuildNotification());
            _isForeground = true;
        }
        catch (Exception) { }
    }

    private void StartPlayback(Intent intent, bool preserveNotification = false)
    {
        var path = intent.GetStringExtra(ExtraFilePath);
        var progressiveToken = intent.GetStringExtra(ExtraProgressiveStreamToken);
        var isProgressiveTelegram = !string.IsNullOrWhiteSpace(progressiveToken);
        var trackPaths = intent.GetStringArrayExtra(ExtraTrackPaths);
        if (trackPaths is { Length: > 1 })
        {
            foreach (var trackPath in trackPaths)
                if (!Libation.Mobile.Core.AudioPath.Exists(trackPath))
                    throw new FileNotFoundException("An audiobook audio file was not found.", trackPath);
            path = trackPaths[0];
        }
        else
        {
            trackPaths = null;
        }
        if (!isProgressiveTelegram &&
            !Libation.Mobile.Core.AudioPath.Exists(path) && !IsRemoteHttpsAudio(path))
            throw new FileNotFoundException("Audiobook audio file was not found.", path);
        if (isProgressiveTelegram && trackPaths is not null)
            throw new InvalidOperationException("A progressive Telegram stream cannot be combined with a local track playlist.");

        if (!preserveNotification)
            DismissPlaybackNotification();
        StopPlayer();
        _title = intent.GetStringExtra(ExtraTitle);
        if (string.IsNullOrWhiteSpace(_title))
            _title = System.IO.Path.GetFileNameWithoutExtension(path);
        WidevinePlaybackRecoveryStore.Clear(this);
        _widevineAsin = null;
        _currentFilePath = isProgressiveTelegram ? "telegram-progressive://" + progressiveToken : path;
        _isProgressiveTelegramPlayback = isProgressiveTelegram;
        _trackPaths = trackPaths ?? [];
        _trackDurations = trackPaths is null ? [] : (intent.GetLongArrayExtra(ExtraTrackDurations) ?? []);
        _isWidevinePlayback = false;
        _completionPublished = false;
        _cachedFallback.Clear();
        _everReady = false;
        _chapterPositions = [];
        _chapterTitles = [];
        RestoreChapterPositionsForCurrentBook();
        _lastSessionMetadataKey = null;
        SetArtwork(intent.GetStringExtra(ExtraArtworkPath));
        _playbackSpeed = Libation.Mobile.Core.PlayerSettingsStore.Current.DefaultSpeed;
        _notificationDismissed = false;

        // A new foreground-service launch must promote promptly. A recovery of an
        // already-paused session should keep the existing notification detached/clearable.
        var initialNotification = BuildNotification();
        if (!preserveNotification || intent.GetBooleanExtra(ExtraAutoPlay, true) || IsPauseGracePeriod())
            PromoteToForeground(initialNotification);
        else
            ((NotificationManager?)GetSystemService(NotificationService))?.Notify(NotificationId, initialNotification);

        _player = CreatePlayer();
        _player.AddListener(this);
        var position = Math.Max(0L, intent.GetLongExtra(ExtraPosition, 0));
        // A book that was left at its very end starts again from the beginning instead of finishing instantly.
        if (IsMultiTrack && _trackDurations.Length == _trackPaths.Length && _trackDurations.All(d => d > 0) && position >= _trackDurations.Sum() - 1000)
            position = 0;
        if (IsMultiTrack)
        {
            foreach (var trackPath in _trackPaths) _player.AddMediaItem(MediaItem.FromUri(ToUri(trackPath)));
            var (startIndex, startOffset) = Libation.Mobile.Core.AudioTrackTimeline.Locate(Timeline, position);
            Libation.Mobile.Core.DiagnosticLog.Write($"Playing {_trackPaths.Length} files, start file {startIndex + 1} at {startOffset}ms, declared lengths [{string.Join(", ", _trackDurations)}]");
            _player.SeekTo(startIndex, startOffset);
        }
        else if (isProgressiveTelegram)
        {
            var stream = AndroidLocalAudioPlayer.TakeProgressiveStream(progressiveToken!);
            if (stream is null)
                throw new InvalidOperationException("The progressive Telegram stream expired before playback started.");

            TelegramProgressiveMediaDataSource? mediaDataSource = null;
            try
            {
                mediaDataSource = new TelegramProgressiveMediaDataSource(stream);
                stream = null!; // MediaDataSource now owns the stream.
                var mimeType = intent.GetStringExtra(ExtraProgressiveMimeType);
                var mediaItem = new MediaItem.Builder()
                    .SetUri(global::Android.Net.Uri.Parse(_currentFilePath)!)
                    .SetMimeType(string.IsNullOrWhiteSpace(mimeType) ? "audio/*" : mimeType)
                    .Build();
                TelegramProgressivePlaybackBridge.SetMediaSource(_player, mediaItem, mediaDataSource);
                mediaDataSource = null; // Media3 owns it and closes it with the source.
            }
            finally
            {
                mediaDataSource?.Close();
                stream?.Dispose();
            }
            PlaybackRecoveryStore.Clear(this);
        }
        else
        {
            _player.SetMediaItem(MediaItem.FromUri(ToUri(path!)));
            if (position > 0) _player.SeekTo(position);
        }
        _player.Prepare();
        var speed = intent.GetFloatExtra(ExtraSpeed, Libation.Mobile.Core.PlayerSettingsStore.Current.DefaultSpeed);
        if (!float.IsNaN(speed) && !float.IsInfinity(speed))
        {
            _playbackSpeed = Libation.Mobile.Core.PlaybackSpeedRules.Normalize(speed);
            _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1f);
        }
        if (intent.GetBooleanExtra(ExtraAutoPlay, true))
            _player.Play();
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }


    private static bool IsRemoteHttpsAudio(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
           uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static global::Android.Net.Uri ToUri(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var remoteUri) &&
            remoteUri.Scheme == Uri.UriSchemeHttps)
            return global::Android.Net.Uri.Parse(remoteUri.AbsoluteUri)!;
        if (!Libation.Mobile.Core.AudioPath.IsReference(path))
            return global::Android.Net.Uri.FromFile(new Java.IO.File(path))!;
        var uri = global::Android.Net.Uri.Parse(path)!;
        // A bare document address has no permission of its own; address it through the folder the user granted.
        try
        {
            var resolver = global::Android.App.Application.Context.ContentResolver!;
            return AndroidApp.GrantedTreeDocumentUri(resolver, uri) ?? uri;
        }
        catch (System.Exception) { return uri; }
    }

    /// <summary>Seeks on the whole-book timeline, switching track when the book has several files.</summary>
    private void SeekToBookPosition(long positionMilliseconds)
    {
        if (_player is null) return;
        positionMilliseconds = Math.Max(0, positionMilliseconds);
        if (IsMultiTrack)
        {
            var (index, offset) = Libation.Mobile.Core.AudioTrackTimeline.Locate(Timeline, positionMilliseconds);
            _player.SeekTo(index, offset);
        }
        else
        {
            _player.SeekTo(positionMilliseconds);
        }
    }

    private void StartWidevineDashPlayback(Intent intent)
    {
        var manifestValue = intent.GetStringExtra(ExtraManifestUri);
        if (string.IsNullOrWhiteSpace(manifestValue) ||
            !Uri.TryCreate(manifestValue, UriKind.Absolute, out var manifestUri) ||
            !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            manifestUri.UserInfo.Length != 0)
            throw new InvalidDataException("A valid HTTPS Audible DASH manifest is required.");

        var accountId = intent.GetStringExtra(ExtraWidevineAccountId);
        var asin = intent.GetStringExtra(ExtraWidevineAsin);
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(asin))
            throw new InvalidDataException("The protected Audible account/title reference is missing.");

        var keySetId = intent.GetByteArrayExtra(ExtraOfflineKeySetId);
        if (keySetId is null || keySetId.Length is 0 or > 1024)
            throw new InvalidDataException("A saved Android Widevine offline key-set identifier is required.");

        var streamKeyValues = intent.GetIntArrayExtra(ExtraWidevineStreamKeys);
        if (streamKeyValues is null || streamKeyValues.Length is 0 or > 384 ||
            streamKeyValues.Length % 3 != 0)
            throw new InvalidDataException("The saved offline DASH audio selection is invalid.");

        var contentVersionKey = intent.GetStringExtra(ExtraWidevineContentVersionKey);
        if (!AudibleWidevineCacheIdentity.IsValidContentVersionKey(contentVersionKey))
            throw new InvalidDataException("The saved Audible content-version cache reference is invalid.");
        intent.RemoveExtra(ExtraWidevineContentVersionKey);

        DismissPlaybackNotification();
        StopPlayer();
        _title = intent.GetStringExtra(ExtraTitle);
        if (string.IsNullOrWhiteSpace(_title))
            _title = "Audible audiobook";
        PlaybackRecoveryStore.Clear(this);
        _currentFilePath = null; // Protected media is never represented as a clear local file.
        _trackPaths = [];
        _trackDurations = [];
        _widevineAsin = asin;
        _isWidevinePlayback = true;
        _chapterPositions = [];
        _chapterTitles = [];
        _lastSessionMetadataKey = null;
        SetArtwork(intent.GetStringExtra(ExtraArtworkPath));
        _playbackSpeed = Libation.Mobile.Core.PlayerSettingsStore.Current.DefaultSpeed;
        _notificationDismissed = false;

        PromoteToForeground(BuildNotification());

        MediaItem mediaItem;
        try
        {
            var streamKeys = new global::Android.Runtime.JavaList<StreamKey>();
            for (var offset = 0; offset < streamKeyValues.Length; offset += 3)
            {
                var periodIndex = streamKeyValues[offset];
                var groupIndex = streamKeyValues[offset + 1];
                var trackIndex = streamKeyValues[offset + 2];
                if (periodIndex < 0 || groupIndex < 0 || trackIndex < 0)
                    throw new InvalidDataException("The saved offline DASH audio selection contains an invalid index.");
                streamKeys.Add(new StreamKey(periodIndex, groupIndex, trackIndex));
            }

            var drmConfiguration = new MediaItem.DrmConfiguration.Builder(WidevineUuid)
                .SetKeySetId(keySetId)
                .Build();
            mediaItem = new MediaItem.Builder()
                .SetUri(global::Android.Net.Uri.Parse(manifestUri.AbsoluteUri))
                .SetMimeType("application/dash+xml")
                .SetStreamKeys(streamKeys)
                .SetDrmConfiguration(drmConfiguration)
                .Build();

        }
        finally
        {
            // Media3's DRM configuration copies the supplied key-set byte array.
            CryptographicOperations.ZeroMemory(keySetId);
            intent.RemoveExtra(ExtraOfflineKeySetId);
            intent.RemoveExtra(ExtraWidevineStreamKeys);
        }

        var offlineStore = new AndroidWidevineDashOfflineStore(this);
        var cacheDataSourceFactory = offlineStore.CreatePlaybackDataSourceFactory(
            accountId, asin, manifestUri, contentVersionKey!);
        // Cache-only source: if any DASH manifest/segment is missing, playback
        // fails rather than silently falling back to the network.
        var mediaSource = new DashMediaSource.Factory(cacheDataSourceFactory)
            .CreateMediaSource(mediaItem);

        _player = CreatePlayer();
        _player.AddListener(this);
        _player.SetMediaSource(mediaSource);
        var position = Math.Max(0L, intent.GetLongExtra(ExtraPosition, 0));
        if (position > 0) _player.SeekTo(position);
        _player.Prepare();

        var speed = intent.GetFloatExtra(ExtraSpeed, Libation.Mobile.Core.PlayerSettingsStore.Current.DefaultSpeed);
        if (!float.IsNaN(speed) && !float.IsInfinity(speed))
        {
            _playbackSpeed = Libation.Mobile.Core.PlaybackSpeedRules.Normalize(speed);
            _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1f);
        }
        if (intent.GetBooleanExtra(ExtraAutoPlay, true))
            _player.Play();

        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }


    // Media3 player callbacks keep the foreground notification and service
    // lifecycle synchronized with the actual decoder state.
    private bool _everReady;

    public void OnPlaybackStateChanged(int playbackState)
    {
        try
        {
            Libation.Mobile.Core.DiagnosticLog.Write($"Player state={playbackState} (1 idle, 2 buffering, 3 ready, 4 ended) item#{_player?.CurrentMediaItemIndex} of {_player?.MediaItemCount} pos={_player?.CurrentPosition}ms dur={_player?.Duration}ms");
        }
        catch (System.Exception) { }
        if (playbackState == 3) _everReady = true;
        // An "end" before the player was ever ready means the file could not be read, not that the book was finished.
        if (playbackState == 4 && !_everReady && !_isWidevinePlayback)
        {
            Libation.Mobile.Core.DiagnosticLog.Write("Player ended before it was ready; treating it as a read failure, not as Finished.");
            if (TryPlayFromCache()) return;
            SavePlaybackSnapshot();
            StopPlayback(clearRecovery: false);
            StopSelf(_lastStartId);
            PublishPlaybackState();
            return;
        }
        if (playbackState == 3 && _isWidevinePlayback && IsValidAsin(_widevineAsin))
            PublishWidevinePlaybackReady(_widevineAsin!);

        if (playbackState == 4) // Player.STATE_ENDED
        {
            // Only a natural end of a clear local file marks the catalogue title
            // Finished. Explicit Stop, decoder errors and protected Audible
            // playback must never be interpreted as successful completion.
            if (!_isWidevinePlayback && !_completionPublished &&
                !string.IsNullOrWhiteSpace(_currentFilePath))
            {
                _completionPublished = true;
                PublishLocalAudioPlaybackCompleted(_currentFilePath, ReadDuration());
            }

            StopPlayback();
            // Do not let a delayed stop request for this completed start ID
            // terminate a newer replay command delivered to the same service.
            StopSelf(_lastStartId);
            PublishPlaybackState();
            return;
        }

        if (playbackState != 2) UpdateNotification();
        PublishPlaybackState();
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }

    public void OnPlayerError(PlaybackException? error)
    {
        try
        {
            Libation.Mobile.Core.DiagnosticLog.Write($"Player error: {error?.ErrorCodeName} {error?.Message} cause={error?.Cause?.Message} item#{_player?.CurrentMediaItemIndex} of {_trackPaths.Length} first={(_trackPaths.Length > 0 ? _trackPaths[0] : "?")}");
        }
        catch (System.Exception) { }
        if (!_isWidevinePlayback && TryPlayFromCache()) return;
        if (_isWidevinePlayback && IsValidAsin(_widevineAsin))
            PublishWidevinePlaybackFailed(
                _widevineAsin!,
                "Android could not read or decode the protected offline audio. Check the saved licence and cached segments, then retry.");

        // Decoder or source errors should stop playback, but must not erase the
        // last recoverable position. Capture the best available position before
        // releasing ExoPlayer so the user can retry after reopening the app.
        SavePlaybackSnapshot();
        StopPlayback(clearRecovery: false);
        StopSelf(_lastStartId);
        PublishPlaybackState();
    }

    private readonly System.Collections.Generic.HashSet<int> _cachedFallback = [];

    /// <summary>
    /// If ExoPlayer cannot read a file straight from the chosen folder, copy just that file into the app's own cache
    /// and carry on from the same spot, so a book never stops because of a folder-permission problem.
    /// </summary>
    private bool TryPlayFromCache()
    {
        try
        {
            var player = _player;
            if (player is null) return false;
            var index = IsMultiTrack ? player.CurrentMediaItemIndex : 0;
            var source = IsMultiTrack ? (index >= 0 && index < _trackPaths.Length ? _trackPaths[index] : null) : _currentFilePath;
            if (string.IsNullOrEmpty(source) || !Libation.Mobile.Core.AudioPath.IsReference(source) || !_cachedFallback.Add(index)) return false;
            var position = Math.Max(0L, player.CurrentPosition);
            var directory = System.IO.Path.Combine(CacheDir!.AbsolutePath, "playback");
            System.IO.Directory.CreateDirectory(directory);
            var target = System.IO.Path.Combine(directory, $"track{index}-{System.Math.Abs(source.GetHashCode())}{System.IO.Path.GetExtension(Libation.Mobile.Core.AudioPath.FileName(source, "a.m4b"))}");
            Libation.Mobile.Core.DiagnosticLog.Write($"Playback: copying track {index + 1} to the app cache and retrying.");
            var handler = _checkpointHandler ?? new Handler(Looper.MainLooper!);
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    using (var input = Libation.Mobile.Core.AudioPath.OpenRead(source))
                    using (var output = new System.IO.FileStream(target, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 1024 * 1024))
                        input.CopyTo(output, 1024 * 1024);
                    handler.Post(new Java.Lang.Runnable(() =>
                    {
                        try
                        {
                            if (!ReferenceEquals(_player, player)) return;
                            var item = MediaItem.FromUri(global::Android.Net.Uri.FromFile(new Java.IO.File(target))!);
                            player.ReplaceMediaItem(index, item);
                            player.Prepare();
                            player.SeekTo(index, position);
                            player.Play();
                            UpdateNotification();
                            PublishPlaybackState();
                        }
                        catch (System.Exception ex) { Libation.Mobile.Core.DiagnosticLog.Write("Playback retry failed: " + ex.Message); }
                    }));
                }
                catch (System.Exception ex) { Libation.Mobile.Core.DiagnosticLog.Write("Playback copy failed: " + ex.Message); }
            });
            return true;
        }
        catch (System.Exception ex)
        {
            Libation.Mobile.Core.DiagnosticLog.Write("Playback fallback failed: " + ex.Message);
            return false;
        }
    }

    public void OnAudioAttributesChanged(AndroidX.Media3.Common.AudioAttributes? value) { }
    public void OnAudioSessionIdChanged(int value) { }
    public void OnAvailableCommandsChanged(PlayerCommands? value) { }
    public void OnCues(AndroidX.Media3.Common.Text.CueGroup? value) { }
    public void OnDeviceInfoChanged(DeviceInfo? value) { }
    public void OnDeviceVolumeChanged(int volume, bool muted) { }
    public void OnEvents(IPlayer? player, PlayerEvents? events) { }
    public void OnIsLoadingChanged(bool isLoading) { }
    public void OnLoadingChanged(bool isLoading) { }
    public void OnMaxSeekToPreviousPositionChanged(long value) { }
    public void OnMediaItemTransition(MediaItem? mediaItem, int reason)
    {
        // A multi-file audiobook can move to its next media item without a UI command.
        // Refresh chapter-relative metadata and position as soon as ExoPlayer changes tracks.
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }
    public void OnMediaMetadataChanged(AndroidX.Media3.Common.MediaMetadata? metadata) { }
    public void OnMetadata(Metadata? metadata) { }
    public void OnPlayWhenReadyChanged(bool playWhenReady, int reason)
    {
        if (playWhenReady) ClearPlaybackPausedTimestamp();
        else if (_player is not null) MarkPlaybackPaused();
        UpdateNotification();
    }
    public void OnPositionDiscontinuity(PlayerPositionInfo? oldPosition, PlayerPositionInfo? newPosition, int reason)
    {
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }
    public void OnPlaybackParametersChanged(PlaybackParameters? parameters)
    {
        if (parameters is not null && float.IsFinite(parameters.Speed) && parameters.Speed > 0)
            _playbackSpeed = Libation.Mobile.Core.PlaybackSpeedRules.Normalize(parameters.Speed);
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }
    public void OnPlaybackSuppressionReasonChanged(int reason) { }
    public void OnPlayerErrorChanged(PlaybackException? error) { }
    public void OnPlaylistMetadataChanged(AndroidX.Media3.Common.MediaMetadata? metadata) { }
    public void OnRenderedFirstFrame() { }
    public void OnRepeatModeChanged(int repeatMode) { }
    public void OnSeekBackIncrementChanged(long value) { }
    public void OnSeekForwardIncrementChanged(long value) { }
    public void OnShuffleModeEnabledChanged(bool enabled) { }
    public void OnSkipSilenceEnabledChanged(bool enabled) { }
    public void OnSurfaceSizeChanged(int width, int height) { }
    public void OnTimelineChanged(Timeline? timeline, int reason) { }
    public void OnTrackSelectionParametersChanged(TrackSelectionParameters? parameters) { }
    public void OnTracksChanged(Tracks? tracks) { }
    public void OnVideoSizeChanged(VideoSize? size) { }

    private void RestoreSavedPlayback(bool forceAutoPlay = false)
    {
        var snapshot = PlaybackRecoveryStore.Load(this);
        if (snapshot is null) return;
        if ((!Libation.Mobile.Core.AudioPath.Exists(snapshot.FilePath) && !IsRemoteHttpsAudio(snapshot.FilePath)) ||
            snapshot.TrackPaths?.Any(p => !Libation.Mobile.Core.AudioPath.Exists(p)) == true)
        {
            PlaybackRecoveryStore.Clear(this);
            return;
        }

        var intent = new Intent(this, typeof(AndroidLocalAudioPlaybackService));
        intent.PutExtra(ExtraFilePath, snapshot.FilePath);
        if (snapshot.TrackPaths is { Length: > 1 })
        {
            intent.PutExtra(ExtraTrackPaths, snapshot.TrackPaths);
            intent.PutExtra(ExtraTrackDurations, snapshot.TrackDurations ?? []);
        }
        intent.PutExtra(ExtraTitle, snapshot.Title);
        intent.PutExtra(ExtraArtworkPath, snapshot.CoverImagePath);
        intent.PutExtra(ExtraPosition, snapshot.PositionMilliseconds);
        intent.PutExtra(ExtraSpeed, snapshot.PlaybackSpeed);
        intent.PutExtra(ExtraAutoPlay, forceAutoPlay || snapshot.WasPlaying);
        StartPlayback(intent, preserveNotification: true);
    }

    private void SetSleepTimer(Intent intent)
    {
        var deadline = intent.GetLongExtra(ExtraSleepDeadlineUtcTicks, 0);
        var chapterPosition = intent.GetLongExtra(ExtraSleepChapterPosition, -1);
        _sleepDeadlineUtcTicks = deadline > 0 ? deadline : null;
        _sleepChapterPositionMilliseconds = chapterPosition >= 0 ? chapterPosition : null;
        PersistSleepTimer();
    }

    private void RestoreSleepTimer()
    {
        var preferences = GetSharedPreferences("vorath_sleep_timer", FileCreationMode.Private);
        var deadline = preferences?.GetLong("deadline_utc_ticks", 0) ?? 0;
        var chapter = preferences?.GetLong("chapter_position_ms", -1) ?? -1;
        _sleepDeadlineUtcTicks = deadline > 0 ? deadline : null;
        _sleepChapterPositionMilliseconds = chapter >= 0 ? chapter : null;
    }

    private void PersistSleepTimer()
    {
        var editor = GetSharedPreferences("vorath_sleep_timer", FileCreationMode.Private)?.Edit();
        editor?.PutLong("deadline_utc_ticks", _sleepDeadlineUtcTicks ?? 0);
        editor?.PutLong("chapter_position_ms", _sleepChapterPositionMilliseconds ?? -1);
        editor?.Apply();
    }

    private void ClearSleepTimer()
    {
        _sleepDeadlineUtcTicks = null;
        _sleepChapterPositionMilliseconds = null;
        PersistSleepTimer();
    }

    private void CheckSleepTimer()
    {
        try
        {
            var settings = Libation.Mobile.Core.PlayerSettingsStore.Current;
            // With a pause fade enabled, start pausing early so the audio is silent exactly at the chapter end.
            var chapterLeadMilliseconds = settings.FadePauseResume
                ? (long)(settings.FadeMilliseconds * Math.Max(1f, _playbackSpeed)) : 0L;
            var deadlineReached = _sleepDeadlineUtcTicks is { } deadline && DateTime.UtcNow.Ticks >= deadline;
            var chapterReached = _sleepChapterPositionMilliseconds is { } chapter && _player?.IsPlaying == true
                && ReadPosition() + chapterLeadMilliseconds >= chapter;
            if (deadlineReached || chapterReached)
            {
                // Clear first: the pause may complete after a fade, and the timer must never fire twice.
                ClearSleepTimer();
                PauseWithOptionalFade(() =>
                {
                    SavePlaybackSnapshot();
                    UpdateNotification();
                });
            }
            UpdateEndOfBookFade(settings);
        }
        catch (Exception) { /* Timer checks must never interrupt playback. */ }
        finally
        {
            // A chapter timer is checked more often so fast playback cannot overshoot the chapter end.
            var delay = _sleepChapterPositionMilliseconds.HasValue ? 250 : 1_000;
            if (_sleepTimerRunnable is not null) _checkpointHandler?.PostDelayed(_sleepTimerRunnable, delay);
        }
    }

    // ---- Volume fades -------------------------------------------------------------------
    // Fades change only ExoPlayer's own output volume (IExoPlayer.Volume). The device's
    // system/stream volume is never touched, so nothing needs restoring if the app dies.

    private Java.Lang.Runnable? _fadeRunnable;
    private long _fadeStartedAt;
    private int _fadeDurationMilliseconds = 1;
    private float _fadeFrom;
    private float _fadeTo;
    private Action? _fadeCompleted;
    private bool _isFadingToPause;

    private void CancelFade()
    {
        if (_fadeRunnable is not null) _checkpointHandler?.RemoveCallbacks(_fadeRunnable);
        _fadeRunnable = null;
        _fadeCompleted = null;
        _isFadingToPause = false;
    }

    private void StartFade(float to, int durationMilliseconds, Action? completed, bool toPause = false)
    {
        CancelFade();
        if (_player is null || _checkpointHandler is null)
        {
            completed?.Invoke();
            return;
        }
        _fadeFrom = _player.Volume;
        _fadeTo = to;
        _fadeStartedAt = SystemClock.ElapsedRealtime();
        _fadeDurationMilliseconds = Math.Max(1, durationMilliseconds);
        _fadeCompleted = completed;
        _isFadingToPause = toPause;
        _fadeRunnable = new Java.Lang.Runnable(FadeStep);
        _checkpointHandler.Post(_fadeRunnable);
    }

    private void FadeStep()
    {
        var player = _player;
        if (player is null)
        {
            _fadeRunnable = null;
            _fadeCompleted = null;
            _isFadingToPause = false;
            return;
        }
        var progress = Math.Clamp((SystemClock.ElapsedRealtime() - _fadeStartedAt) / (float)_fadeDurationMilliseconds, 0f, 1f);
        player.Volume = _fadeFrom + (_fadeTo - _fadeFrom) * progress;
        if (progress >= 1f)
        {
            var completed = _fadeCompleted;
            _fadeRunnable = null;
            _fadeCompleted = null;
            _isFadingToPause = false;
            completed?.Invoke();
            return;
        }
        if (_fadeRunnable is not null) _checkpointHandler?.PostDelayed(_fadeRunnable, 30);
    }

    /// <summary>Pauses, fading out first when the user enabled pause/resume fading. Runs <paramref name="afterPause"/> once paused.</summary>
    private void PauseWithOptionalFade(Action afterPause)
    {
        var player = _player;
        if (player is null || !player.IsPlaying)
        {
            afterPause();
            return;
        }
        if (_isFadingToPause) return; // already on its way to paused
        var settings = Libation.Mobile.Core.PlayerSettingsStore.Current;
        if (!settings.FadePauseResume)
        {
            CancelFade();
            player.Volume = 1f;
            player.Pause();
            afterPause();
            return;
        }
        StartFade(0f, settings.FadeMilliseconds, () =>
        {
            if (_player is { } p)
            {
                p.Pause();
                p.Volume = 1f; // silent while paused; the next play fades in from zero again
            }
            afterPause();
        }, toPause: true);
    }

    /// <summary>Starts playback, fading in from silence when pause/resume fading is on.</summary>
    private void PlayWithOptionalFadeIn()
    {
        var player = _player;
        if (player is null) return;
        var settings = Libation.Mobile.Core.PlayerSettingsStore.Current;
        CancelFade();
        if (settings.FadePauseResume)
        {
            player.Volume = 0f;
            player.Play();
            StartFade(1f, settings.FadeMilliseconds, null);
        }
        else
        {
            player.Volume = 1f;
            player.Play();
        }
    }

    /// <summary>If the user presses play while a pause fade-out is running, cancel the pause and fade back up.</summary>
    private void ResumeFromPauseFade()
    {
        if (!_isFadingToPause || _player is null) return;
        var settings = Libation.Mobile.Core.PlayerSettingsStore.Current;
        StartFade(1f, settings.FadeMilliseconds, null);
    }

    /// <summary>Fades out over the last seconds of the whole book (not each chapter), and restores volume after a seek away.</summary>
    private void UpdateEndOfBookFade(Libation.Mobile.Core.PlayerSettings settings)
    {
        var player = _player;
        if (player is null || _isFadingToPause || !player.IsPlaying) return;
        var duration = ReadDuration();
        var remainingMedia = duration - ReadPosition();
        var speed = Math.Max(0.25f, _playbackSpeed);
        var remainingReal = (long)(remainingMedia / speed);
        var inEndWindow = settings.FadeAtEnd && duration > 0 && remainingMedia > 0
            && remainingReal <= settings.FadeMilliseconds + 1_000;
        if (inEndWindow)
        {
            if (_fadeRunnable is null && player.Volume > 0f)
                StartFade(0f, (int)Math.Max(1, remainingReal), null);
        }
        else if (_fadeRunnable is null && player.Volume < 1f)
        {
            player.Volume = 1f; // sought back out of the end window, or the setting was turned off
        }
    }

    private IExoPlayer CreatePlayer()
    {
        var settings = Libation.Mobile.Core.PlayerSettingsStore.Current;
        IExoPlayer player;
        try
        {
            var factory = new SpeechRenderersFactory(this,
                Libation.Mobile.Core.SilenceTrimmingProfile.For(settings.SilenceSensitivity));
            player = new ExoPlayerBuilder(this).SetRenderersFactory(factory).Build()!;
        }
        catch (Exception ex)
        {
            // Never block playback over an audio-processing option: fall back to the stock player.
            Libation.Mobile.Core.DiagnosticLog.Write("custom audio sink unavailable, using stock player: " + ex.GetType().Name);
            player = new ExoPlayerBuilder(this).Build()!;
        }
        player.SkipSilenceEnabled = settings.SilenceTrimming;
        return player;
    }

    private void OnPlayerSettingsChanged()
    {
        // Settings are saved by the UI on any thread of this process; apply on the main looper.
        _checkpointHandler?.Post(() =>
        {
            if (_player is { } player)
                player.SkipSilenceEnabled = Libation.Mobile.Core.PlayerSettingsStore.Current.SilenceTrimming;
        });
    }

    private void SavePlaybackSnapshot()
    {
        if (_isProgressiveTelegramPlayback)
        {
            PlaybackRecoveryStore.Clear(this);
            return; // TDLib's in-flight cache is process-owned and cannot be restored after process death.
        }
        if (_player is null) return;
        try
        {
            if (_isWidevinePlayback && !string.IsNullOrWhiteSpace(_widevineAsin))
            {
                WidevinePlaybackRecoveryStore.Save(this, new WidevinePlaybackRecoverySnapshot(
                    _widevineAsin, _title, ReadPosition(), _player.IsPlaying));
                return;
            }

            if (!string.IsNullOrWhiteSpace(_currentFilePath))
            {
                PlaybackRecoveryStore.Save(this, new PlaybackRecoverySnapshot(
                    _currentFilePath, _title, ReadPosition(), ReadDuration(), _playbackSpeed, _player.IsPlaying, _coverImagePath,
                    IsMultiTrack ? _trackPaths : null, IsMultiTrack ? _trackDurations : null));
            }
        }
        catch (Exception) { /* A checkpoint must never interrupt audio playback. */ }
    }

    private void SetPlaybackSpeed(float speed)
    {
        if (_player is null || float.IsNaN(speed) || float.IsInfinity(speed)) return;
        speed = Libation.Mobile.Core.PlaybackSpeedRules.Normalize(speed);
        _player.PlaybackParameters = new PlaybackParameters(speed, 1f);
        _playbackSpeed = speed;
    }

    private void SeekChapter(bool forward)
    {
        if (_player is null || string.IsNullOrWhiteSpace(_currentFilePath)) return;
        // Chapter indexes are supplied by the imported catalogue to the
        // foreground app. Native notification actions cannot query that UI state.
        // The service instead advances to the previous/next embedded chapter
        // positions cached in its playback session.
        var chapters = _chapterPositions;
        if (chapters.Length == 0) return;
        var position = ReadPosition();
        var current = Array.FindLastIndex(chapters, start => start <= position);
        var targetIndex = forward
            ? Math.Min(chapters.Length - 1, current + 1)
            : Math.Max(0, current - (current >= 0 && position - chapters[current] > 5_000 ? 0 : 1));
        if (targetIndex >= 0) SeekToBookPosition(chapters[targetIndex]);
        SavePlaybackSnapshot();
        UpdateNotification();
    }

    private long[] _chapterPositions = [];
    private void SetChapterPositions(long[]? positions, string[]? titles = null)
    {
        var chapters = (positions ?? [])
            .Select((start, index) => new
            {
                Start = start,
                Title = titles is not null && index < titles.Length ? titles[index] : string.Empty
            })
            .Where(chapter => chapter.Start >= 0)
            .GroupBy(chapter => chapter.Start)
            .Select(group => new
            {
                Start = group.Key,
                Title = group.Select(chapter => chapter.Title)
                    .FirstOrDefault(title => !string.IsNullOrWhiteSpace(title)) ?? string.Empty
            })
            .OrderBy(chapter => chapter.Start)
            .ToArray();

        _chapterPositions = chapters.Select(chapter => chapter.Start).ToArray();
        _chapterTitles = chapters.Select(chapter => chapter.Title).ToArray();
        PersistChapterPositionsForCurrentBook();
        _lastSessionMetadataKey = null;
    }

    private bool _forceSwipeable;
    private int _lastTickChapterStart = int.MinValue;

    private int SkipIcon(string direction, int seconds, int fallback)
    {
        try
        {
            var id = Resources?.GetIdentifier($"ic_skip_{direction}_{seconds}", "drawable", PackageName) ?? 0;
            return id != 0 ? id : fallback;
        }
        catch (Exception) { return fallback; }
    }

    private ChapterPlaybackInfo GetChapterPlaybackInfo()
    {
        var position = ReadPosition();
        var bookDuration = ReadDuration();

        if (_chapterPositions.Length == 0)
        {
            var elapsed = bookDuration > 0 ? Math.Clamp(position, 0, bookDuration) : Math.Max(0, position);
            return new ChapterPlaybackInfo(
                "Chapter information unavailable", 0, Math.Max(0, bookDuration), elapsed);
        }

        var index = Array.FindLastIndex(_chapterPositions, start => start <= position);
        if (index < 0)
        {
            var firstEnd = Math.Max(0, _chapterPositions[0]);
            return new ChapterPlaybackInfo(
                "Before first chapter",
                0,
                firstEnd,
                Math.Clamp(position, 0, firstEnd));
        }

        var start = _chapterPositions[index];
        var end = index + 1 < _chapterPositions.Length
            ? _chapterPositions[index + 1]
            : Math.Max(start, bookDuration);
        var duration = Math.Max(0, end - start);
        var title = index < _chapterTitles.Length && !string.IsNullOrWhiteSpace(_chapterTitles[index])
            ? _chapterTitles[index]
            : $"Chapter {index + 1}";
        return new ChapterPlaybackInfo(
            title, start, duration, Math.Clamp(position - start, 0, duration));
    }

    private void SeekBy(long offsetMilliseconds)
    {
        if (_player is null) return;
        var current = ReadPosition();
        var target = Math.Max(0L, current + offsetMilliseconds);
        var duration = ReadDuration();
        if (duration > 0) target = Math.Min(target, duration);
        SeekToBookPosition(target);
        SavePlaybackSnapshot();
        UpdateNotification();
    }

    private void CreateNotificationChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(
            ChannelId, "Audiobook playback", NotificationImportance.Low)
        {
            Description = "Controls for audiobook playback"
        });
    }

    private Notification BuildNotification()
    {
        if (Libation.Mobile.Core.PlayerSettingsStore.Current.NotificationPlayer == 3)
        {
            try { return BuildCardNotification(); }
            catch (Exception ex) { Libation.Mobile.Core.DiagnosticLog.Write("card notification failed: " + ex.Message); }
        }
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        var launchIntent = new Intent(this, typeof(MainActivity)).PutExtra("open_player", true).SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        var contentPendingIntent = PendingIntent.GetActivity(
            this, 4102, launchIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        // PlayWhenReady is the user's intent; IsPlaying is briefly false while buffering and made the button flip.
        var isPlaying = _player?.PlayWhenReady == true;
        var action = isPlaying ? ActionPause : ActionResume;
        var actionLabel = isPlaying ? "Pause" : "Play";
        var actionIcon = isPlaying
            ? global::Android.Resource.Drawable.IcMediaPause
            : global::Android.Resource.Drawable.IcMediaPlay;
        var controlIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(action);
        var controlPendingIntent = !isPlaying && Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? PendingIntent.GetForegroundService(
                this, 4103, controlIntent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)
            : PendingIntent.GetService(
                this, 4103, controlIntent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var dismissIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService))
            .SetAction(ActionDismissNotification);
        var dismissPendingIntent = PendingIntent.GetService(
            this, 4108, dismissIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var previousIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(ActionPreviousChapter);
        var previousPendingIntent = PendingIntent.GetService(
            this, 4106, previousIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var nextIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(ActionNextChapter);
        var nextPendingIntent = PendingIntent.GetService(
            this, 4107, nextIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var rewindIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(ActionRewind);
        var rewindPendingIntent = PendingIntent.GetService(
            this, 4104, rewindIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var forwardIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(ActionForward);
        var forwardPendingIntent = PendingIntent.GetService(
            this, 4105, forwardIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);


        var chapter = GetChapterPlaybackInfo();
        builder.SetSmallIcon(Resource.Drawable.ic_voroth_notification_playing)
            .SetContentTitle(_title)
            .SetSubText("VØRATH")
            .SetContentText(chapter.Title)
            .SetContentIntent(contentPendingIntent)
            .SetDeleteIntent(dismissPendingIntent)
            .SetOngoing(!_forceSwipeable && (_player?.PlayWhenReady == true || IsPauseGracePeriod()))
            .SetOnlyAlertOnce(true)
            .SetVisibility(NotificationVisibility.Public)
            .SetCategory(Notification.CategoryTransport)
            ;
        var skipSettings = Libation.Mobile.Core.PlayerSettingsStore.Current;
        var backIcon = SkipIcon("back", skipSettings.SkipBackSeconds, global::Android.Resource.Drawable.IcMediaRew);
        var forwardIcon = SkipIcon("fwd", skipSettings.SkipForwardSeconds, global::Android.Resource.Drawable.IcMediaFf);
        var backLabel = $"−{skipSettings.SkipBackSeconds} sec";
        var forwardLabel = $"+{skipSettings.SkipForwardSeconds} sec";
        int[] compactActions;
        if (skipSettings.NotificationPlayer == 1)
        {
            // Player 1: skip back, play/pause, skip forward, save note. No chapter buttons.
            var noteIntent = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(ActionSaveNote);
            var notePendingIntent = PendingIntent.GetService(this, 4111, noteIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            builder.AddAction(backIcon, backLabel, rewindPendingIntent)
                .AddAction(actionIcon, actionLabel, controlPendingIntent)
                .AddAction(forwardIcon, forwardLabel, forwardPendingIntent)
                .AddAction(Resource.Drawable.ic_note_star_plus, "Save note", notePendingIntent);
            compactActions = new[] { 0, 1, 2 };
        }
        else
        {
            // Player 2: previous chapter, skip back, play/pause, skip forward, next chapter. No save-note button.
            builder.AddAction(global::Android.Resource.Drawable.IcMediaPrevious, "Previous chapter", previousPendingIntent)
                .AddAction(backIcon, backLabel, rewindPendingIntent)
                .AddAction(actionIcon, actionLabel, controlPendingIntent)
                .AddAction(forwardIcon, forwardLabel, forwardPendingIntent)
                .AddAction(global::Android.Resource.Drawable.IcMediaNext, "Next chapter", nextPendingIntent);
            compactActions = new[] { 1, 2, 3 };
        }
        if (_coverBitmap is not null) builder.SetLargeIcon(_coverBitmap);
        // Android's media style gives the expanded notification a dedicated artwork area.
        UpdateMediaSession(chapter);
        builder.SetStyle(new Notification.MediaStyle()
            .SetMediaSession(_mediaSession?.SessionToken)
            .SetShowActionsInCompactView(compactActions));
        // Paused keeps the same value (no reset); an unknown duration shows no bar instead of a wrong one.
        if (chapter.DurationMilliseconds > 0)
        {
            var max = (int)Math.Min(chapter.DurationMilliseconds, int.MaxValue);
            var value = (int)Math.Clamp(chapter.ElapsedMilliseconds, 0L, max);
            builder.SetProgress(max, value, false);
        }
        else
            builder.SetProgress(0, 0, false);
        return builder.Build();
    }

    private Notification BuildCardNotification()
    {
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        var launchIntent = new Intent(this, typeof(MainActivity)).PutExtra("open_player", true).SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        var contentPendingIntent = PendingIntent.GetActivity(this, 4102, launchIntent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var isPlaying = _player?.PlayWhenReady == true;
        PendingIntent Svc(int code, string action, bool foreground = false)
        {
            var i = new Intent(this, typeof(AndroidLocalAudioPlaybackService)).SetAction(action);
            return foreground && Build.VERSION.SdkInt >= BuildVersionCodes.O
                ? PendingIntent.GetForegroundService(this, code, i, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!
                : PendingIntent.GetService(this, code, i, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        }
        var play = Svc(4103, isPlaying ? ActionPause : ActionResume, !isPlaying);
        var back = Svc(4104, ActionRewind);
        var fwd = Svc(4105, ActionForward);
        var mark = Svc(4111, ActionSaveNote);
        var dismiss = Svc(4108, ActionDismissNotification);

        var chapter = GetChapterPlaybackInfo();
        var palette = CardPalette.From(_coverBitmap);
        var settings = Libation.Mobile.Core.PlayerSettingsStore.Current;

        RemoteViews Fill(int layout, bool big)
        {
            var rv = new RemoteViews(PackageName, layout);
            rv.SetInt(Resource.Id.card_bg, "setColorFilter", palette.Background);
            rv.SetInt(Resource.Id.card_fade, "setColorFilter", palette.Background);
            if (_coverBitmap is not null) rv.SetImageViewBitmap(Resource.Id.card_cover, _coverBitmap);
            rv.SetTextViewText(Resource.Id.card_chapter, string.IsNullOrWhiteSpace(chapter.Title) ? _title : chapter.Title);
            rv.SetTextColor(Resource.Id.card_chapter, new global::Android.Graphics.Color(palette.Title));
            rv.SetTextViewText(Resource.Id.card_book, _title);
            rv.SetTextColor(Resource.Id.card_book, new global::Android.Graphics.Color(palette.Accent));
            rv.SetImageViewResource(Resource.Id.card_play, isPlaying ? Resource.Drawable.card_pause : Resource.Drawable.card_play);
            rv.SetInt(Resource.Id.card_play, "setColorFilter", palette.Title);
            rv.SetOnClickPendingIntent(Resource.Id.card_play, play);
            if (big)
            {
                rv.SetTextViewText(Resource.Id.card_source, "VØRATH");
                rv.SetTextColor(Resource.Id.card_source, new global::Android.Graphics.Color(palette.Title));
                rv.SetInt(Resource.Id.card_back, "setColorFilter", palette.Title);
                rv.SetInt(Resource.Id.card_fwd, "setColorFilter", palette.Title);
                rv.SetInt(Resource.Id.card_mark, "setColorFilter", palette.Title);
                rv.SetTextViewText(Resource.Id.card_back_text, settings.SkipBackSeconds.ToString());
                rv.SetTextViewText(Resource.Id.card_fwd_text, settings.SkipForwardSeconds.ToString());
                rv.SetTextColor(Resource.Id.card_back_text, new global::Android.Graphics.Color(palette.Title));
                rv.SetTextColor(Resource.Id.card_fwd_text, new global::Android.Graphics.Color(palette.Title));
                rv.SetOnClickPendingIntent(Resource.Id.card_back_box, back);
                rv.SetOnClickPendingIntent(Resource.Id.card_fwd_box, fwd);
                rv.SetOnClickPendingIntent(Resource.Id.card_mark, mark);
                var max = (int)Math.Min(Math.Max(chapter.DurationMilliseconds, 0), int.MaxValue);
                var value = (int)Math.Clamp(chapter.ElapsedMilliseconds, 0L, Math.Max(max, 0));
                rv.SetProgressBar(Resource.Id.card_progress, Math.Max(max, 1), value, false);
                rv.SetTextViewText(Resource.Id.card_elapsed, ClockText(chapter.ElapsedMilliseconds));
                rv.SetTextViewText(Resource.Id.card_total, max > 0 ? ClockText(max) : string.Empty);
                rv.SetTextColor(Resource.Id.card_elapsed, new global::Android.Graphics.Color(palette.Title));
                rv.SetTextColor(Resource.Id.card_total, new global::Android.Graphics.Color(palette.Title));
            }
            return rv;
        }

        builder.SetSmallIcon(Resource.Drawable.ic_voroth_notification_playing)
            .SetContentTitle(_title)
            .SetContentText(chapter.Title)
            .SetContentIntent(contentPendingIntent)
            .SetDeleteIntent(dismiss)
            .SetOngoing(!_forceSwipeable && (_player?.PlayWhenReady == true || IsPauseGracePeriod()))
            .SetOnlyAlertOnce(true)
            .SetVisibility(NotificationVisibility.Public)
            .SetCategory(Notification.CategoryTransport)
            .SetCustomContentView(Fill(Resource.Layout.notification_card_small, false))
            .SetCustomBigContentView(Fill(Resource.Layout.notification_card, true));
        if (_coverBitmap is not null) builder.SetLargeIcon(_coverBitmap);
        // The media session keeps lock-screen and headset controls working with the card style too.
        UpdateMediaSession(chapter);
        return builder.Build();
    }

    private static string ClockText(long milliseconds)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>Saves a note at the live playback position. Works with the app closed; one tap makes one note.</summary>
    private void SaveNoteFromNotification()
    {
        try
        {
            // Notification actions can arrive after Android has recreated the service.
            // Restore the saved audiobook session before resolving the note location.
            if (_player is null && !_isWidevinePlayback)
                RestoreSavedPlayback();
            if (_player is null || _isWidevinePlayback)
            {
                ShowToast("Start an audiobook to save a note.");
                return;
            }
            // Everything below belongs to the same moment: book, position, chapter and file.
            var filePath = _currentFilePath;
            var position = ReadPosition();
            var chapterStarts = _chapterPositions.ToArray();
            var chapterTitles = _chapterTitles.ToArray();
            var trackPaths = _trackPaths.ToArray();
            var trackDurations = _trackDurations.ToArray();
            var bookId = Libation.Mobile.Core.ChapterNoteStore.ResolveActive(filePath);
            if (bookId is null)
            {
                ShowToast("Could not find this audiobook. Open it once in VØRATH, then try again.");
                return;
            }
            var location = Libation.Mobile.Core.ChapterNoteLocator.Locate(position, chapterStarts, chapterTitles, trackPaths, trackDurations);
            Libation.Mobile.Core.ChapterNoteStore.Add(bookId, position, location);
            ShowToast("Note saved · " + FormatTime(position));
        }
        catch (Exception)
        {
            ShowToast("Could not save the note.");
        }
    }

    private void ShowToast(string message)
    {
        var handler = _checkpointHandler ?? new Handler(Looper.MainLooper!);
        handler.Post(new Java.Lang.Runnable(() => global::Android.Widget.Toast.MakeText(this, message, global::Android.Widget.ToastLength.Short)?.Show()));
    }

    private void SetArtwork(string? path)
    {
        _lastSessionMetadataKey = null;
        _coverImagePath = !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
        _coverBitmap?.Recycle();
        _coverBitmap?.Dispose();
        _coverBitmap = _coverImagePath is null ? null : BitmapFactory.DecodeFile(_coverImagePath);
    }

    private static string FormatTime(long milliseconds)
    {
        var value = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");
    }

    private void UpdateMediaSession(ChapterPlaybackInfo chapter)
    {
        var session = _mediaSession;
        var player = _player;
        if (session is null || player is null)
            return;

        var metadataKey = $"{_title}\0{chapter.Title}\0{chapter.StartMilliseconds}\0{chapter.DurationMilliseconds}\0{_coverImagePath}";
        if (!string.Equals(metadataKey, _lastSessionMetadataKey, StringComparison.Ordinal))
        {
            var metadata = new NativeMediaMetadata.Builder()
                .PutString(NativeMediaMetadata.MetadataKeyTitle, _title)
                .PutString(NativeMediaMetadata.MetadataKeyDisplayTitle, _title)
                .PutString(NativeMediaMetadata.MetadataKeyDisplaySubtitle, chapter.Title)
                .PutString(NativeMediaMetadata.MetadataKeyAlbum, "VØRATH")
                .PutLong(NativeMediaMetadata.MetadataKeyDuration, Math.Max(0, chapter.DurationMilliseconds));
            if (_coverBitmap is not null)
                metadata.PutBitmap(NativeMediaMetadata.MetadataKeyAlbumArt, _coverBitmap);

            session.SetMetadata(metadata.Build());
            _lastSessionMetadataKey = metadataKey;
        }

        var actions =
            NativePlaybackState.ActionPlay |
            NativePlaybackState.ActionPause |
            NativePlaybackState.ActionPlayPause |
            NativePlaybackState.ActionSeekTo |
            NativePlaybackState.ActionSkipToPrevious |
            NativePlaybackState.ActionSkipToNext |
            NativePlaybackState.ActionRewind |
            NativePlaybackState.ActionFastForward;
        var state = new NativePlaybackState.Builder()
            .SetActions(actions)
            .SetState(
                player.PlayWhenReady ? NativePlaybackStateCode.Playing : NativePlaybackStateCode.Paused,
                Math.Max(0, chapter.ElapsedMilliseconds),
                player.PlayWhenReady ? _playbackSpeed : 0f)
            .Build();

        session.SetPlaybackState(state);
        session.Active = true;
    }

    private void DispatchMediaSessionCommand(Action command)
    {
        var handler = _checkpointHandler;
        if (handler is null) return;
        handler.Post(new Java.Lang.Runnable(() =>
        {
            try { command(); }
            catch (Exception exception)
            {
                Libation.Mobile.Core.DiagnosticLog.Write(
                    "Media-session command failed: " + exception.GetType().Name);
            }
        }));
    }

    private void HandleMediaSessionPlay()
    {
        _notificationDismissed = false;
        ClearPlaybackPausedTimestamp();
        if (_player is null)
            RestoreSavedPlayback(forceAutoPlay: true);
        else if (!_player.IsPlaying)
        {
            PromoteToForeground(BuildNotification());
            AutoRewindBeforeResume();
            PlayWithOptionalFadeIn();
        }
        else
        {
            ResumeFromPauseFade();
        }
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }

    private void HandleMediaSessionPause()
    {
        PauseWithOptionalFade(() =>
        {
            MarkPlaybackPaused();
            SavePlaybackSnapshot();
            UpdateNotification();
            PublishPlaybackState();
        });
    }

    private void HandleMediaSessionSeek(long chapterPositionMilliseconds)
    {
        if (_player is null) return;
        var chapter = GetChapterPlaybackInfo();
        var relativePosition = Math.Clamp(
            chapterPositionMilliseconds, 0, Math.Max(0, chapter.DurationMilliseconds));
        SeekToBookPosition(chapter.StartMilliseconds + relativePosition);
        SavePlaybackSnapshot();
        UpdateNotification();
        PublishPlaybackState();
    }

    private sealed class PlaybackSessionCallback(AndroidLocalAudioPlaybackService service)
        : NativeMediaSession.Callback
    {
        public override void OnPlay() => service.DispatchMediaSessionCommand(service.HandleMediaSessionPlay);
        public override void OnPause() => service.DispatchMediaSessionCommand(service.HandleMediaSessionPause);
        public override void OnSeekTo(long position)
            => service.DispatchMediaSessionCommand(() => service.HandleMediaSessionSeek(position));
        public override void OnSkipToPrevious()
            => service.DispatchMediaSessionCommand(() => service.SeekChapter(forward: false));
        public override void OnSkipToNext()
            => service.DispatchMediaSessionCommand(() => service.SeekChapter(forward: true));
        public override void OnRewind()
            => service.DispatchMediaSessionCommand(() => service.SeekBy(-Libation.Mobile.Core.PlayerSettingsStore.Current.SkipBackSeconds * 1000L));
        public override void OnFastForward()
            => service.DispatchMediaSessionCommand(() => service.SeekBy(Libation.Mobile.Core.PlayerSettingsStore.Current.SkipForwardSeconds * 1000L));
    }

    private void PublishPlaybackState()
    {
        try { PlaybackStateChanged?.Invoke(); }
        catch (Exception) { /* UI observers must never interrupt playback or notification updates. */ }
    }

    private static void PublishLocalAudioPlaybackCompleted(string filePath, long durationMilliseconds)
    {
        try { LocalAudioPlaybackCompleted?.Invoke(filePath, Math.Max(0, durationMilliseconds)); }
        catch (Exception) { /* Catalogue observers must never interrupt player teardown. */ }
    }

    private static void PublishWidevinePlaybackReady(string asin)
    {
        try { WidevinePlaybackReady?.Invoke(asin); }
        catch (Exception) { /* Playback observers must never interrupt the Android player. */ }
    }

    private static void PublishWidevinePlaybackFailed(string asin, string safeMessage)
    {
        try { WidevinePlaybackFailed?.Invoke(asin, safeMessage); }
        catch (Exception) { /* Playback observers must never interrupt the Android player. */ }
    }

    private static bool IsValidAsin(string? asin) =>
        !string.IsNullOrWhiteSpace(asin) &&
        asin.Length == 10 &&
        asin.All(char.IsAsciiLetterOrDigit);

    private void UpdateNotification()
    {
        // The periodic ticker must not recreate a notification after the user
        // dismisses it or after the player has already been released.
        if (_notificationDismissed || _player is null)
            return;
        // An explicit pause must stamp its time before the notification is rebuilt; otherwise the first
        // rebuild is swipeable for an instant, which flickers and detaches it.
        if (!_player.PlayWhenReady && _pausedAtUtcTicks is null && _isForeground)
            MarkPlaybackPaused();
        else if (_player.PlayWhenReady && _pausedAtUtcTicks is not null)
            ClearPlaybackPausedTimestamp();
        _forceSwipeable = false;

        var notification = BuildNotification();
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        if (_player.PlayWhenReady)
        {
            if (!_isForeground) PromoteToForeground(notification);
            else manager?.Notify(NotificationId, notification);
            return;
        }

        // Keep the card non-clearable for five seconds after pause, then detach it
        // once so it becomes user-clearable without cancelling/recreating it.
        if (IsPauseGracePeriod())
        {
            if (!_isForeground) PromoteToForeground(notification);
            else manager?.Notify(NotificationId, notification);
            return;
        }
        if (_isForeground)
        {
            StopForeground(StopForegroundFlags.Detach);
            _isForeground = false;
        }
        manager?.Notify(NotificationId, notification);
    }

    private void PromoteToForeground(Notification notification)
    {
        StartForeground(NotificationId, notification);
        _isForeground = true;
    }

    private bool IsPauseGracePeriod()
    {
        if (_pausedAtUtcTicks is not { } pausedAt) return false;
        return DateTime.UtcNow.Ticks - pausedAt < TimeSpan.FromSeconds(5).Ticks;
    }

    private void MarkPlaybackPaused()
    {
        if (_player is null) return;
        // The grace period starts on the explicit pause, not on transient decoder buffering.
        _pausedAtUtcTicks ??= DateTime.UtcNow.Ticks;
        PersistPauseTimestamp();
        SchedulePauseGraceExpiration();
    }

    private void SchedulePauseGraceExpiration()
    {
        var handler = _checkpointHandler;
        if (handler is null || _pausedAtUtcTicks is not { } pausedAt) return;
        StopPauseGraceTimer();

        var graceTicks = TimeSpan.FromSeconds(5).Ticks;
        var elapsedTicks = Math.Max(0L, DateTime.UtcNow.Ticks - pausedAt);
        var remainingMilliseconds = Math.Max(0L,
            (long)Math.Ceiling(Math.Max(0L, graceTicks - elapsedTicks) / (double)TimeSpan.TicksPerMillisecond));
        Java.Lang.Runnable? runnable = null;
        runnable = new Java.Lang.Runnable(() =>
        {
            if (ReferenceEquals(_pauseGraceRunnable, runnable))
            {
                _pauseGraceRunnable?.Dispose();
                _pauseGraceRunnable = null;
            }

            // A resume cancels this callback; buffering never starts a pause grace timer.
            if (_player is null || _player.PlayWhenReady) return;
            UpdateNotification();
        });
        _pauseGraceRunnable = runnable;
        handler.PostDelayed(runnable, remainingMilliseconds);
    }

    private void StopPauseGraceTimer()
    {
        if (_pauseGraceRunnable is null) return;
        _checkpointHandler?.RemoveCallbacks(_pauseGraceRunnable);
        _pauseGraceRunnable.Dispose();
        _pauseGraceRunnable = null;
    }

    private void ClearPlaybackPausedTimestamp()
    {
        StopPauseGraceTimer();
        _pausedAtUtcTicks = null;
        PersistPauseTimestamp();
    }

    private void RestorePauseTimestamp()
    {
        var preferences = GetSharedPreferences("vorath_notification_state", FileCreationMode.Private);
        var ticks = preferences?.GetLong("paused_at_utc_ticks", 0) ?? 0;
        _pausedAtUtcTicks = ticks > 0 ? ticks : null;
    }

    private void PersistPauseTimestamp()
    {
        var editor = GetSharedPreferences("vorath_notification_state", FileCreationMode.Private)?.Edit();
        editor?.PutLong("paused_at_utc_ticks", _pausedAtUtcTicks ?? 0);
        editor?.Apply();
    }

    private string GetChapterMetadataKey()
    {
        var identity = _currentFilePath ?? _widevineAsin ?? _title;
        var digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
        return "book_" + digest;
    }

    private void PersistChapterPositionsForCurrentBook()
    {
        if (string.IsNullOrWhiteSpace(_currentFilePath) || _chapterPositions.Length == 0) return;
        try
        {
            var editor = GetSharedPreferences("vorath_chapter_metadata", FileCreationMode.Private)?.Edit();
            var key = GetChapterMetadataKey();
            editor?.PutString(key + "_starts", JsonSerializer.Serialize(_chapterPositions));
            editor?.PutString(key + "_titles", JsonSerializer.Serialize(_chapterTitles));
            editor?.Apply();
        }
        catch (Exception) { /* Persistence must never interrupt playback. */ }
    }

    private void RestoreChapterPositionsForCurrentBook()
    {
        if (string.IsNullOrWhiteSpace(_currentFilePath)) return;
        try
        {
            var preferences = GetSharedPreferences("vorath_chapter_metadata", FileCreationMode.Private);
            var key = GetChapterMetadataKey();
            var starts = preferences?.GetString(key + "_starts", null);
            if (string.IsNullOrWhiteSpace(starts)) return;
            _chapterPositions = JsonSerializer.Deserialize<long[]>(starts) ?? [];
            var titles = preferences?.GetString(key + "_titles", null);
            _chapterTitles = string.IsNullOrWhiteSpace(titles) ? [] : JsonSerializer.Deserialize<string[]>(titles) ?? [];
            if (_chapterTitles.Length < _chapterPositions.Length)
                _chapterTitles = _chapterTitles.Concat(Enumerable.Repeat(string.Empty, _chapterPositions.Length - _chapterTitles.Length)).ToArray();
        }
        catch (Exception)
        {
            _chapterPositions = [];
            _chapterTitles = [];
        }
    }

    private void DismissPlaybackNotification()
    {
        _notificationDismissed = true;

        // Remove the notification without touching ExoPlayer. This is used both
        // for normal teardown and for the user-initiated DeleteIntent while paused.
        StopForeground(StopForegroundFlags.Remove);
        _isForeground = false;
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.Cancel(NotificationId);
    }

    private long ReadPosition()
    {
        try
        {
            if (_player is null) return 0;
            var position = Math.Max(0, _player.CurrentPosition);
            return IsMultiTrack
                ? Libation.Mobile.Core.AudioTrackTimeline.ToBookPosition(Timeline, _player.CurrentMediaItemIndex, position)
                : position;
        }
        catch (Exception) { return 0; }
    }

    private long ReadDuration()
    {
        try
        {
            if (_player is null) return 0;
            var current = Math.Max(0, _player.Duration);
            if (!IsMultiTrack) return current;
            // Use declared lengths; if the current file has none yet, use what the decoder reports.
            var timeline = Timeline;
            var index = Math.Clamp(_player.CurrentMediaItemIndex, 0, timeline.Count - 1);
            var total = Libation.Mobile.Core.AudioTrackTimeline.TotalDuration(timeline);
            return timeline[index].SafeDuration == 0 ? total + current : total;
        }
        catch (Exception) { return 0; }
    }

    private void StopPlayer()
    {
        if (_player is null) return;
        try { _player.Stop(); } catch (Exception) { }
        _player.Release();
        _player.Dispose();
        _player = null;
        _currentFilePath = null;
        _trackPaths = [];
        _trackDurations = [];
        _isProgressiveTelegramPlayback = false;
    }

    private void StopPlayback(bool clearRecovery = true)
    {
        DismissPlaybackNotification();
        if (_mediaSession is not null) _mediaSession.Active = false;
        StopPlayer();
        if (clearRecovery)
        {
            if (_isWidevinePlayback) WidevinePlaybackRecoveryStore.Clear(this);
            else PlaybackRecoveryStore.Clear(this);
        }
        _isWidevinePlayback = false;
        _widevineAsin = null;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    /// <summary>
    /// When the service stops while paused, the notification stays and becomes swipeable; only the person removes it.
    /// While playing it cannot stay (the player is going away), so it is removed.
    /// </summary>
    private void KeepOrRemoveNotificationOnStop()
    {
        try
        {
            if (!_notificationDismissed && _player is { PlayWhenReady: false })
            {
                _forceSwipeable = true;
                var notification = BuildNotification();
                try { StopForeground(StopForegroundFlags.Detach); } catch (Exception) { }
                _isForeground = false;
                ((NotificationManager?)GetSystemService(NotificationService))?.Notify(NotificationId, notification);
                return;
            }
        }
        catch (Exception) { }
        RemoveNotificationNow();
    }

    private void RemoveNotificationNow()
    {
        _notificationDismissed = true;
        try { StopForeground(StopForegroundFlags.Remove); } catch (Exception) { }
        _isForeground = false;
        try { ((NotificationManager?)GetSystemService(NotificationService))?.Cancel(NotificationId); } catch (Exception) { }
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        SavePlaybackSnapshot();
        // Swiping the app away must not stop a book that is playing: the foreground service carries on.
        if (_player?.PlayWhenReady == true)
        {
            Libation.Mobile.Core.DiagnosticLog.Write("app removed from Recents while playing; playback continues");
            base.OnTaskRemoved(rootIntent);
            return;
        }
        StopPauseGraceTimer();
        KeepOrRemoveNotificationOnStop();
        base.OnTaskRemoved(rootIntent);
        StopSelf();
    }

    public override void OnDestroy()
    {
        Libation.Mobile.Core.PlayerSettingsStore.Changed -= OnPlayerSettingsChanged;
        CancelFade();
        SavePlaybackSnapshot();
        StopPauseGraceTimer();
        if (_checkpointRunnable is not null)
            _checkpointHandler?.RemoveCallbacks(_checkpointRunnable);
        if (_sleepTimerRunnable is not null)
            _checkpointHandler?.RemoveCallbacks(_sleepTimerRunnable);
        if (_tickRunnable is not null) _checkpointHandler?.RemoveCallbacks(_tickRunnable);
        _tickRunnable?.Dispose(); _tickRunnable = null;
        _checkpointRunnable?.Dispose();
        _checkpointRunnable = null;
        _sleepTimerRunnable?.Dispose();
        _sleepTimerRunnable = null;
        _checkpointHandler = null;
        // Playback position is already checkpointed for next resume.
        KeepOrRemoveNotificationOnStop();
        if (_mediaSession is not null) _mediaSession.Active = false;
        StopPlayer();
        _mediaSession?.SetCallback(null);
        _mediaSession?.Release();
        _mediaSession?.Dispose();
        _mediaSession = null;
        _mediaSessionCallback = null;
        _coverBitmap?.Recycle();
        _coverBitmap?.Dispose();
        _coverBitmap = null;
        if (Current == this) Current = null;
        PublishPlaybackState();
        base.OnDestroy();
    }
}
