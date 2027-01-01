using Avalonia;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Libation.Mobile.UI.Services;
using Libation.Mobile.UI.Controls;

namespace Libation.Mobile.UI.Views;

public partial class MainView : UserControl
{
    private readonly MainViewModel _viewModel;
    private readonly System.Diagnostics.Stopwatch _viewConstructionClock = System.Diagnostics.Stopwatch.StartNew();
    private static WeakReference<MainView>? _activeView;
    private static IStorageProvider? _lastStorageProvider;
    private readonly HashSet<ScrollViewer> _tgAvatarScrollViewers = [];

    /// <summary>
    /// The folder picker/SAF provider belongs to the window. A running download can outlive the
    /// view that started it (screen off, app switched, activity recreated), so keep the last live one.
    /// </summary>
    private IStorageProvider? CurrentStorageProvider()
    {
        var live = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (live is not null) _lastStorageProvider = live;
        return live ?? _lastStorageProvider;
    }
    
    /// <summary>Tapping the playback notification opens the full player.</summary>
    public static void OpenPlayerFromNotification()
    {
        if (_activeView is not null && _activeView.TryGetTarget(out var view))
            Avalonia.Threading.Dispatcher.UIThread.Post(() => view._viewModel.OpenFullPlayer());
    }

    /// <summary>Called from the Android activity when the app leaves the foreground.</summary>
    public static void SaveUiStateOnPause()
    {
        if (_activeView is not null && _activeView.TryGetTarget(out var view)) view._viewModel.SaveUiStateNow();
    }

    public static bool TryHandleSystemBack()
    {
        if (_activeView is null || !_activeView.TryGetTarget(out var view)) return false;
        if (view._isAccountDetailPageOpen)
        {
            view.CloseAccountDetailPage();
            return true;
        }
        // Back first dismisses the speed panel; it must not close the player underneath it.
        if (view.ResolveControl(view.SpeedSheet, "SpeedSheet") is { IsVisible: true } speedSheet)
        {
            speedSheet.IsVisible = false;
            return true;
        }

        // Archive.org is hosted as an overlay with its own nested discover/search/catalogue/
        // details/download-selection state. Let it consume Back before the parent Library
        // navigation gets a chance to return to the Add section.
        if (view.FindControl<Border>("ArchiveOrgPageOverlay") is { IsVisible: true }
            && view.FindControl<ContentControl>("ArchiveOrgPageHost")?.Content is ArchiveOrgPage archivePage
            && archivePage.TryHandleSystemBack())
            return true;

        // Android gives the active IME first chance to consume Back. If it reaches the app,
        // collapse the full-page Telegram editor before allowing navigation to leave the chat.
        if (view._viewModel.IsTgComposeExpanded)
        {
            view._viewModel.IsTgComposeExpanded = false;
            return true;
        }

        return view._viewModel.TryNavigateBack();
    }
    private ILocalAudioPlayer? _localAudioPlayer;
    private TelegramCatalogueService? _telegramCatalogue;
    private readonly IDownloadQueue? _downloadQueue;
    private readonly DownloadQueueWorker? _downloadWorker;
    private readonly IAudioDownloadCompletionHandler? _downloadCompletionHandler;
    // The run state is static: a recreated view must see (and control) downloads an earlier view started.
    private static CancellationTokenSource? _downloadRunCts;
    private static TaskCompletionSource? _downloadRunCompletion;
    private static readonly System.Threading.SemaphoreSlim _downloadRunGate = new(1, 1);
    private static bool _downloadQueueRestartRequested;

    /// <summary>Everything that owns running work. Built once per process and reused by every view.</summary>
    private sealed record AppCore(MainViewModel ViewModel, IDownloadQueue Queue, DownloadQueueWorker Worker,
        IAudioDownloadCompletionHandler Completion, TelegramCatalogueService? Telegram);
    private static AppCore? _core;

    private static IStorageProvider? LiveStorageProvider()
        => _activeView is not null && _activeView.TryGetTarget(out var view) ? view.CurrentStorageProvider() : _lastStorageProvider;

    private string? _playingAudiobookId;
    private long _playbackSessionGeneration;
    private readonly DispatcherTimer _playbackProgressTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
    private long? _pendingSeekTargetMs;
    private DateTimeOffset _pendingSeekSetAt;
    private bool? _lastShownPlaying;
    private readonly DispatcherTimer _playbackCheckpointTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _sleepTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset? _sleepTimerEndsAt;
    private bool _sleepAtBookEnd;
    private long? _sleepAtPositionMilliseconds;
    private bool _isSavingPlaybackPosition;
    private bool _isUpdatingPlaybackSlider;
    private bool _isSeekingPlaybackSlider;
    private bool _audibleSignInPanelAttached;
    private bool _isAccountDetailPageOpen;
    private StackPanel? _observedAccountPanel;
    private CancellationTokenSource? _chapterMetadataLoadCts;
    private string? _chapterMetadataLoadBookId;
    private string? _chapterInfoStatusBookId;
    private string? _chapterInfoStatusTitle;
    private string? _chapterInfoStatusMessage;
    private static readonly FilePickerFileType AudioFileType = new("Audiobook audio") { Patterns = ["*.mp3", "*.m4a", "*.m4b", "*.aac", "*.flac", "*.ogg", "*.opus", "*.wav"] };
    private static readonly FilePickerFileType CoverImageFileType = new("Audiobook cover image") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"] };

    private readonly UiStallWatchdog _stallWatchdog;

    private static T MeasureStartupStep<T>(string name, Func<T> action)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try { return action(); }
        finally { DiagnosticLog.Write($"startup step '{name}' completed in {timer.ElapsedMilliseconds}ms"); }
    }

    private void AttachAudibleSignInPanel()
    {
        if (_audibleSignInPanelAttached || PlatformSignInViewModelFactory?.Invoke() is not { } signInViewModel)
            return;
        if (this.FindControl<StackPanel>("AccountContentPanel") is not { } accountStack)
            return;

        accountStack.Children.Insert(
            Math.Min(2, accountStack.Children.Count),
            AudibleSignInPanel.Create(
                signInViewModel,
                OpenAudibleAccountDetailsPage,
                () => _ = BeginAudibleSignInAsync()));

        if (this.FindControl<ContentControl>("AudibleAccountDetailContent") is { } audibleDetails)
            audibleDetails.Content = AudibleSignInPanel.CreateDetailsPage(
                signInViewModel,
                CloseAccountDetailPage,
                SyncLibraryAndUpdateAccountAsync,
                async () =>
                {
                    await DisconnectAudibleAccountAsync(signInViewModel);
                    if (!signInViewModel.HasConnectedAccount)
                        CloseAccountDetailPage();
                });

        _viewModel.SetAudibleConnected(signInViewModel.HasConnectedAccount);
        signInViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(AudibleSignInViewModel.HasConnectedAccount) or null)
                _viewModel.SetAudibleConnected(signInViewModel.HasConnectedAccount);
        };
        _audibleSignInPanelAttached = true;
        DiagnosticLog.Write("startup step 'Audible sign-in panel attached' completed");
    }

    private AppCore BuildCore()
    {
        var dataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var downloadTempDirectory = string.IsNullOrWhiteSpace(PlatformPersistentDownloadDirectory)
            ? Path.Combine(dataDirectory, "download-temp")
            : Path.GetFullPath(PlatformPersistentDownloadDirectory);
        Directory.CreateDirectory(downloadTempDirectory);
        PlaybackHistoryStore.UseDirectory(dataDirectory);
        PlaybackLogStore.UseDirectory(dataDirectory);
        ListeningQueueStore.UseDirectory(dataDirectory);
        AudiobookPlaylistStore.UseDirectory(dataDirectory);
        var repository = new JsonLibraryRepository(Path.Combine(dataDirectory, "library.json"));
        var queue = MeasureStartupStep("download queue factory", () => PlatformDownloadQueueFactory?.Invoke())
            ?? new JsonDownloadQueue(Path.Combine(dataDirectory, "download-queue.json"));
                var provider = MeasureStartupStep("library provider factory", () => PlatformLibraryCatalogProviderFactory?.Invoke());
        var syncService = provider is null ? null : new LibrarySyncService(provider, repository);
        var syncStateStore = new JsonSyncStateStore(Path.Combine(dataDirectory, "library-sync-state.json"));
        var downloadSettingsStore = new JsonDownloadSettingsStore(Path.Combine(dataDirectory, "download-settings.json"));
        var audioDirectory = Path.Combine(dataDirectory, "audiobooks");
        var coverDirectory = Path.Combine(dataDirectory, "covers");
        var audioImport = new LocalAudioImportService(audioDirectory);
        var telegramStore = new JsonTelegramCatalogueStore(Path.Combine(dataDirectory, "telegram-catalogue.json"));
        MainViewModel? constructedViewModel = null;
        var torrentServices = MeasureStartupStep("torrent services factory", () => PlatformTorrentFactory?.Invoke(
            repository, dataDirectory, downloadTempDirectory,
            () => constructedViewModel?.CurrentDownloadSettings.DeleteArchivesAfterImport ?? false));
        var telegramMessageSource = MeasureStartupStep("Telegram message source factory", () => PlatformTelegramMessageSourceFactory?.Invoke());
        var audiobookBayAccountService = MeasureStartupStep("Audiobook Bay account factory", () => PlatformAudiobookBayAccountServiceFactory?.Invoke());
        var telegramCatalogue = telegramMessageSource is { } catalogueSource
            ? new TelegramCatalogueService(catalogueSource, telegramStore, repository) { CoverDirectory = coverDirectory }
            : null;
        var viewModel = new MainViewModel(repository, queue, syncService, audioImport, new CoverArtImportService(coverDirectory),
            syncStateStore, PlatformWidevineDiagnosticFactory, new AudiobookFileImportService(audioImport, coverDirectory),
            MeasureStartupStep("audiobook details provider factory", () => PlatformAudiobookDetailsProviderFactory?.Invoke()), downloadSettingsStore,
            MeasureStartupStep("Telegram account factory", () => PlatformTelegramAccountServiceFactory?.Invoke()),
            telegramCatalogue,
            torrentServices?.Library,
            audiobookBayAccountService);
        constructedViewModel = viewModel;
        viewModel.TelegramUploader = telegramMessageSource as ITelegramUploader;
        viewModel.AudibleLibraryAddPage = MeasureStartupStep("Audible library add factory", () => PlatformAudibleLibraryAddPageFactory?.Invoke());
        viewModel.AudibleMarketplaceProvider = PlatformAudibleMarketplaceProvider;
        var downloadPublisher = new StorageFolderAudioDownloadPublisher(
            () => LiveStorageProvider(),
            downloadSettingsStore, repository, audioImport,
            new AudiobookFileImportService(audioImport, coverDirectory),
            new CoverArtImportService(coverDirectory));
                var ordinaryDownloadSource = new QueuedHttpsAudioDownloadSource(Path.Combine(downloadTempDirectory, "download-staging"));
        var routedDownloadSource = new RoutedAudioDownloadSource(
            ordinaryDownloadSource,
            cancellationToken => PlatformAudibleDownloadSourceFactory is null
                ? Task.FromResult<IAuthorizedAudioDownloadSource?>(null)
                : PlatformAudibleDownloadSourceFactory(viewModel.CurrentDownloadSettings.AudibleQuality, cancellationToken));
        var directFetcher = MeasureStartupStep("direct audiobook fetcher factory", () => PlatformDirectAudiobookFetcherFactory?.Invoke());
        if (directFetcher is not null)
            directFetcher.BookInfoLookup = async (queueItem, lookupToken) =>
            {
                var match = (await repository.GetBooksAsync(lookupToken))
                    .FirstOrDefault(entry => entry.Id == queueItem.AudiobookId);
                return match is null
                    ? null
                    : new DirectBookInfo(match.Title, match.Author, match.Narrator, match.Series,
                        match.Description, match.CoverImageUrl);
            };
        var worker = new DownloadQueueWorker(
            queue,
            new AudioFileDownloader(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }),
            routedDownloadSource,
            downloadPublisher,
            directFetcher,
            () => viewModel.CurrentDownloadSettings.AudibleQuality,
            new[]
            {
                MeasureStartupStep("Telegram transport factory", () => PlatformTelegramTransportFactory?.Invoke(
                    telegramStore, Path.Combine(downloadTempDirectory, "telegram-staging"),
                    () => viewModel.CurrentDownloadSettings.DeleteArchivesAfterImport)),
                torrentServices?.Transport,
                new LibriVoxDownloadTransport(new LibriVoxCatalogueService(),
                    Path.Combine(downloadTempDirectory, "librivox-staging")),
                CreateArchiveOrgDownloadTransport(downloadTempDirectory)
            }.OfType<IDownloadTransport>().ToArray());
        return new AppCore(viewModel, queue, worker, downloadPublisher, telegramCatalogue);
    }

    public MainView()
    {
        DiagnosticLog.Write("app view created");
        _stallWatchdog = new UiStallWatchdog();
        // Reopening the app builds a new view; the work-owning objects are kept from the first one.
        if (_core is null)
        {
            _core = BuildCore();
        }
        else
        {
            DiagnosticLog.Write("app view recreated; reusing the running app core");
            if (_activeView is not null && _activeView.TryGetTarget(out var previous)) previous.DataContext = null;
            _core.ViewModel.DetachViewHandlers();
        }
        _viewModel = _core.ViewModel;
        _downloadQueue = _core.Queue;
        _downloadWorker = _core.Worker;
        _downloadCompletionHandler = _core.Completion;
        _telegramCatalogue = _core.Telegram;
        _viewModel.UniversalArchiveSearchProvider = SearchArchiveOrgUniversalAsync;
        // The platform player adapter is created after the first Home frame.
        InitializeComponent();
        DiagnosticLog.Write($"startup milestone: MainView constructed and XAML loaded in {_viewConstructionClock.ElapsedMilliseconds}ms");
        DataContext = _viewModel;
        // Some Android/Avalonia startup paths do not populate generated x:Name fields.
        // Resolve the controls from the live visual tree so player updates still reach them.
        ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider")
            ?.AddHandler(
                Avalonia.Input.InputElement.PointerPressedEvent,
                PlaybackSeekSliderPointerPressed,
                Avalonia.Interactivity.RoutingStrategies.Bubble,
                handledEventsToo: true);
        ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider")
            ?.AddHandler(
                Avalonia.Input.InputElement.PointerReleasedEvent,
                PlaybackSeekSliderPointerReleased,
                Avalonia.Interactivity.RoutingStrategies.Bubble,
                handledEventsToo: true);
        ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider")
            ?.AddHandler(
                Avalonia.Input.InputElement.PointerCaptureLostEvent,
                PlaybackSeekSliderPointerCaptureLost,
                Avalonia.Interactivity.RoutingStrategies.Bubble,
                handledEventsToo: true);
        if (ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider") is { } previewSlider)
            Avalonia.AvaloniaObjectExtensions.GetObservable(
                previewSlider, Avalonia.Controls.Primitives.RangeBase.ValueProperty)
                .Subscribe(new SeekPreviewObserver(this));
        WireSpeedPanel();
        AttachSwipeToMiniPlayer();
        AttachLongPress();
        AttachHomeScrollRestore();
        AttachTelegramGestures();
        AttachHandleDrag("PlayerDragHandle", "FullPlayerRoot", () => _viewModel.CloseFullPlayer());
        AttachHandleDrag("DetailsDragHandle", "MainScrollViewer", () => _viewModel.CloseBookDetails());
        AttachPlaybackStateNotifications();
        _activeView = new WeakReference<MainView>(this);
        PlatformDownloadQueuePauseAction = () =>
        {
            if (_activeView is not null && _activeView.TryGetTarget(out var activeView))
                Dispatcher.UIThread.Post(async () => await activeView.PauseDownloadQueueAsync());
        };
        PlatformDownloadQueueResumeAction = () =>
        {
            if (_activeView is not null && _activeView.TryGetTarget(out var activeView))
                Dispatcher.UIThread.Post(async () => await activeView.ResumeOrStartAsync());
        };
        PlatformDownloadPauseBookAction = id =>
        {
            if (_activeView is not null && _activeView.TryGetTarget(out var activeView))
                Dispatcher.UIThread.Post(async () => await activeView.PauseOneDownloadAsync(id, quiet: true));
        };
        PlatformDownloadResumeBookAction = id =>
        {
            if (_activeView is not null && _activeView.TryGetTarget(out var activeView))
                Dispatcher.UIThread.Post(async () => await activeView.ResumeItemAsync(id));
        };
        PlatformWidevineOfflineDownloadCompletedAction = asin =>
        {
            if (_activeView is null || !_activeView.TryGetTarget(out var activeView))
                return;
            Dispatcher.UIThread.Post(() => _ = activeView.MarkWidevineOfflineDownloadCompletedAsync(asin));
        };
        PlatformWidevineOfflineDownloadQueueChangedAction = () =>
        {
            if (_activeView is null || !_activeView.TryGetTarget(out var activeView))
                return;
            Dispatcher.UIThread.Post(async () =>
            {
                try { await activeView._viewModel.RefreshDownloadQueueAsync(); }
                catch (Exception exception)
                {
                    System.Diagnostics.Debug.WriteLine($"Could not refresh Audible download queue: {exception.Message}");
                }
            });
        };
        Loaded += MainViewLoaded;
        Unloaded += MainViewUnloaded;
    }

    public MainView(ILibraryRepository repository, IDownloadQueue downloadQueue, LibrarySyncService? syncService = null)
    {
        _stallWatchdog = new UiStallWatchdog();
        _viewModel = new MainViewModel(repository, downloadQueue, syncService);
        PlaybackHistoryStore.UseDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        PlaybackLogStore.UseDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        ListeningQueueStore.UseDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        _downloadQueue = downloadQueue;
        InitializeComponent();
        DataContext = _viewModel;
        _activeView = new WeakReference<MainView>(this);
        Loaded += MainViewLoaded;
        Unloaded += MainViewUnloaded;
    }

    private bool _shellRevealed;

    private void RevealAppShell()
    {
        if (_shellRevealed)
            return;
        _shellRevealed = true;
        var shell = this.FindControl<Grid>("AppShellRoot");
        if (shell is null)
            return;
        shell.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
        shell.Opacity = 1;
    }

    private void AccountPanelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != Avalonia.Visual.IsVisibleProperty || sender is not StackPanel { IsVisible: true })
            return;
        Dispatcher.UIThread.Post(() =>
        {
            AttachAudibleSignInPanel();
            RefreshTelegramXAddon();
            _ = _viewModel.LoadTelegramAccountDetailsAsync();
        }, DispatcherPriority.Background);
    }

    private void TgAvatarListLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not ListBox list)
            return;

        // ListBox owns its ScrollViewer; observing that internal viewer preserves
        // virtualization (there is deliberately no outer ScrollViewer).
        Dispatcher.UIThread.Post(() =>
        {
            var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if (scroller is null || !_tgAvatarScrollViewers.Add(scroller))
                return;

            var archived = list.Name == "TgArchivedList";
            scroller.ScrollChanged += (_, _) =>
            {
                var remaining = scroller.Extent.Height - (scroller.Offset.Y + scroller.Viewport.Height);
                if (remaining <= 420)
                    _ = _viewModel.LoadMoreTgAvatarsAsync(archived);
            };
        }, DispatcherPriority.Background);
    }

    private void MainViewLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _liveInstance = this;
        _stallWatchdog.Resume();
        Dispatcher.UIThread.Post(RevealAppShell, DispatcherPriority.Render);
        DiagnosticLog.Write($"startup milestone: MainView attached after {_viewConstructionClock.ElapsedMilliseconds}ms");
        RunPendingTelegramAdd();
        if (this.FindControl<StackPanel>("AccountContentPanel") is { } accountPanel)
        {
            if (!ReferenceEquals(_observedAccountPanel, accountPanel))
            {
                if (_observedAccountPanel is not null)
                    _observedAccountPanel.PropertyChanged -= AccountPanelPropertyChanged;
                _observedAccountPanel = accountPanel;
                _observedAccountPanel.PropertyChanged += AccountPanelPropertyChanged;
            }
            if (accountPanel.IsVisible)
                Dispatcher.UIThread.Post(() =>
                {
                    AttachAudibleSignInPanel();
                    RefreshTelegramXAddon();
                    _ = _viewModel.LoadTelegramAccountDetailsAsync();
                }, DispatcherPriority.Background);
        }
        _playbackProgressTimer.Tick -= PlaybackProgressTimerTick;
        _playbackProgressTimer.Tick += PlaybackProgressTimerTick;
        _playbackCheckpointTimer.Tick -= PlaybackCheckpointTimerTick;
        _playbackCheckpointTimer.Tick += PlaybackCheckpointTimerTick;
        _sleepTimer.Tick -= SleepTimerTick;
        _sleepTimer.Tick += SleepTimerTick;
        // The view can be unloaded (app in background) and loaded again while the book keeps
        // playing. Keep the clock moving whenever something is playing.
        if (_localAudioPlayer?.IsPlaying == true || _playingAudiobookId is not null)
            _playbackProgressTimer.Start();

        // Let Avalonia present the first Home frame before opening the local
        // catalogue and restoring the playback adapter. This avoids making
        // disk initialization part of the first visible frame.
        Dispatcher.UIThread.Post(
            async () =>
            {
                try
                {
                    await InitializeAndRestorePlaybackAsync();
                }
                catch (Exception ex)
                {
                    // A catalogue or playback-restore failure must not crash the UI thread.
                    System.Diagnostics.Debug.WriteLine($"Audiobook startup initialization failed: {ex}");
                    _viewModel.ReportAudioStatus("Your library could not be fully loaded. The app is still available; try Reload from Home.");
                }
            },
            DispatcherPriority.Background);
    }

    private async Task InitializeAndRestorePlaybackAsync()
    {
        var startupClock = System.Diagnostics.Stopwatch.StartNew();
        // Restore the player adapter without waiting for accounts, network services or queue repair.
        _localAudioPlayer ??= PlatformLocalAudioPlayerFactory?.Invoke();
        AttachPlaybackStateNotifications();

        await _viewModel.InitializeForFastStartupAsync();
        _viewModel.RefreshPlaybackHistory();
        _viewModel.RefreshUpNext();
        _viewModel.RefreshPlaylists();
        DiagnosticLog.Write($"startup milestone: local Home data ready after {startupClock.ElapsedMilliseconds}ms");

        RestoreCurrentPlaybackFromLocalState();

        // These operations can be slow and are not prerequisites for the first usable screen.
        Dispatcher.UIThread.Post(
            async () => await CompleteStartupInBackgroundAsync(startupClock),
            DispatcherPriority.Background);
    }

    private void RestoreCurrentPlaybackFromLocalState()
    {
        if (_localAudioPlayer?.CurrentFilePath is not { Length: > 0 } currentPath)
            return;

        var currentBook = _viewModel.FindArchiveOrgBookForPlayback(currentPath)
            ?? _viewModel.LocalAudioBooks.FirstOrDefault(book =>
                string.Equals(book.AudioFilePath, currentPath, StringComparison.Ordinal));
        if (currentBook is null)
            return;

        _playingAudiobookId = currentBook.Id;
        // The foreground service is authoritative when restoring an already-running session.
        ShowSpeedInUi(_localAudioPlayer.PlaybackSpeed);
        System.Threading.Interlocked.Increment(ref _playbackSessionGeneration);
        _viewModel.SetNowPlayingBook(currentBook.Id);
        _ = _viewModel.RecordPlaybackHistoryAsync(currentBook.Id, _localAudioPlayer.PositionMilliseconds, _localAudioPlayer.DurationMilliseconds);
        _localAudioPlayer.SetArtwork(currentBook.CoverImagePath);
        _viewModel.ReportAudioStatus((_localAudioPlayer.IsPlaying ? "Playing: " : "Paused: ") + currentBook.Title);
        _playbackProgressTimer.Start();
        if (_localAudioPlayer.IsPlaying)
            _playbackCheckpointTimer.Start();
        RestoreSleepTimerUi();
        if (string.IsNullOrWhiteSpace(currentBook.StreamingAudioUri))
            BeginChapterMetadataLoad(currentBook.Id);
        UpdatePlaybackProgressUi();
    }

    private async Task CompleteStartupInBackgroundAsync(System.Diagnostics.Stopwatch startupClock)
    {
        try
        {
            _localAudioPlayer ??= PlatformLocalAudioPlayerFactory?.Invoke();
            AttachPlaybackStateNotifications();
            RestoreCurrentPlaybackFromLocalState();

            // Tier 2: accounts, network services, queue recovery and the native cores start only
            // after Home has been interactive for a moment, never competing with the first frames.
            await Task.Delay(TimeSpan.FromMilliseconds(2500));
            await _viewModel.CompleteStartupInitializationAsync();

            await _viewModel.InitializeAudiobookBayAccountAsync();
            if (_downloadWorker is not null)
            {
                // Do not interrupt a live foreground-service transfer when the activity is recreated.
                var recovered = 0;
                if (_downloadRunCts is { } activeRun)
                {
                    if (activeRun.IsCancellationRequested && _downloadRunCompletion is { } completion)
                        await completion.Task;
                }
                else
                {
                    recovered = await _downloadWorker.RecoverInterruptedDownloadsAsync();
                }

                await _viewModel.RefreshDownloadQueueAsync();
                if (recovered > 0)
                    _viewModel.ReportDownloadSettingsStatus(
                        $"{recovered} interrupted download(s) were returned to the queue. Tap Start pending downloads when you are ready.");
            }

            await ValidateSavedDownloadFolderBookmarkAsync();
            await OfferFirstRunDownloadFolderAsync();

            if (PlatformSignInViewModelFactory?.Invoke() is { } accountViewModel)
                await accountViewModel.LoadStatusAsync();

            await AuditWidevineOfflineLibraryAsync(CancellationToken.None);
            UpdateAudibleAccountSummary();
            DiagnosticLog.Write($"startup milestone: background initialization completed after {startupClock.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            // Background recovery must never take down the already usable Home screen.
            DiagnosticLog.Write($"background startup task failed: {ex.GetType().Name}: {ex.Message}");
            _viewModel.ReportAudioStatus("Some background data could not be refreshed. The app remains available.");
        }
    }

    private void RestoreSleepTimerUi()
    {
        if (_localAudioPlayer is not ISleepTimerAudioPlayer timerPlayer)
            return;

        var snapshot = timerPlayer.GetSleepTimer();
        if (snapshot is null)
            return;

        _sleepTimerEndsAt = snapshot.Deadline;
        _sleepAtPositionMilliseconds = snapshot.ChapterPositionMilliseconds;
        _sleepTimer.Start();
        UpdateSleepTimerButton();
    }

    /// <summary>Tapping anywhere on a book card (except its Play, menu and select controls) opens the details.</summary>
    private Avalonia.Threading.DispatcherTimer? _longPressTimer;
    private Avalonia.Point _longPressOrigin;
    private bool _longPressFired;

    /// <summary>
    /// Long-press is watched on the scroller with tunnelling handlers, so it still sees the touch
    /// when the scroller or a child has captured the pointer.
    /// </summary>
    private void AttachLongPress()
    {
        var scroller = ResolveControl(MainScrollViewer, "MainScrollViewer");
        if (scroller is null) return;
        scroller.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, ScrollerPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        scroller.AddHandler(Avalonia.Input.InputElement.PointerMovedEvent, ScrollerPointerMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        scroller.AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, (_, _) => CancelLongPress(), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        scroller.AddHandler(Avalonia.Input.InputElement.PointerCaptureLostEvent, (_, _) => CancelLongPress(), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
    }

    private static Control? FindBookCard(object? source)
    {
        for (var v = source as Avalonia.Visual; v is not null; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
        {
            if (v is Button) return null;
            if (v is Control c && c.Classes.Contains("bookcard")) return c;
        }
        return null;
    }

    private void ScrollerPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        CancelLongPress();
        _longPressFired = false;
        if (FindBookCard(e.Source) is not { DataContext: Audiobook book } card) return;
        _longPressOrigin = e.GetPosition((Avalonia.Visual)sender!);
        var id = book.Id;
        _longPressTimer = new Avalonia.Threading.DispatcherTimer(Avalonia.Threading.DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(550) };
        _longPressTimer.Tick += (_, _) =>
        {
            CancelLongPress();
            _longPressFired = true;
            if (!_viewModel.IsSelectionMode) _viewModel.BeginSelectionWith(id);
            else _viewModel.ToggleAudiobookSelection(id);
        };
        _longPressTimer.Start();
    }

    private void ScrollerPointerMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (_longPressTimer is null) return;
        var p = e.GetPosition((Avalonia.Visual)sender!);
        if (Math.Abs(p.X - _longPressOrigin.X) > 8 || Math.Abs(p.Y - _longPressOrigin.Y) > 8) CancelLongPress();
    }

    private void CancelLongPress()
    {
        _longPressTimer?.Stop();
        _longPressTimer = null;
    }

    private async void BookCardTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (sender is not Control { DataContext: Audiobook book }) return;
        if (_longPressFired) { _longPressFired = false; return; }
        if (_viewModel.IsSelectionMode)
        {
            // While selecting, a tap anywhere on the card (except the checkbox, which toggles itself) only toggles it.
            if (!(e.Source is Avalonia.Visual cb && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<CheckBox>(cb, true) is not null))
                _viewModel.ToggleAudiobookSelection(book.Id);
            return;
        }
        if (e.Source is Avalonia.Visual source &&
            (Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Button>(source, true) is not null ||
             Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<CheckBox>(source, true) is not null))
            return;
        _viewModel.OpenBookDetails(book.Id);
        await _viewModel.LoadProviderBookDetailsAsync(book.Id);
    }

    private void ToggleUpNextPanelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var show = !_viewModel.IsUpNextPanelVisible;
        _viewModel.IsPlayerHistoryPanelVisible = false;
        _viewModel.IsPlayerDetailsPanelVisible = false;
        _viewModel.IsUpNextPanelVisible = show;
    }
    private void TogglePlayerHistoryPanelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var show = !_viewModel.IsPlayerHistoryPanelVisible;
        _viewModel.IsUpNextPanelVisible = false;
        _viewModel.IsPlayerDetailsPanelVisible = false;
        _viewModel.IsPlayerHistoryPanelVisible = show;
    }
    private async void TogglePlayerDetailsPanelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.NowPlayingBook is not { } book) return;
        _viewModel.OpenBookDetails(book.Id);
        await _viewModel.LoadProviderBookDetailsAsync(book.Id);
    }
    private void OpenQueuePickerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenQueuePicker();
    private void CloseQueuePickerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseQueuePicker();
    private void QueuePickerBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == id);
        if (book is null) return;
        var added = _viewModel.AddToUpNext(id);
        _viewModel.ReportAudioStatus(added ? "Added to Queue: " + book.Title : "Already in Queue.");
        _viewModel.CloseQueuePicker();
        _viewModel.IsUpNextPanelVisible = true;
        _viewModel.IsPlayerHistoryPanelVisible = false;
        _viewModel.IsPlayerDetailsPanelVisible = false;
    }
    private void OpenPlayerSettingsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenPlayerSettingsPage();
    private void OpenDownloadSettingsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenDownloadSettingsPage();
    private void CloseSettingsSubPageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseSettingsSubPage();

    private async void PlayUpNextNowClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string audiobookId }) return;
        var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is null) return;
        _viewModel.RemoveFromUpNext(audiobookId);
        _viewModel.IsUpNextPanelVisible = false;
        _viewModel.IsPlayerHistoryPanelVisible = false;
        _viewModel.IsPlayerDetailsPanelVisible = false;
        await PlayAudiobookAsync(book);
    }


    private void CreatePlaylistClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var ok = _viewModel.CreatePlaylistFromDraft();
        _viewModel.ReportAudioStatus(ok ? "Playlist created." : "Enter a unique playlist name (1–80 characters).");
    }
    private void RenamePlaylistClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var ok = _viewModel.RenameSelectedPlaylist();
        _viewModel.ReportAudioStatus(ok ? "Playlist renamed." : "Could not rename playlist. Check the name.");
    }
    private void DeletePlaylistClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var ok = _viewModel.DeleteSelectedPlaylist();
        _viewModel.ReportAudioStatus(ok ? "Playlist deleted." : "Select a playlist first.");
    }
    private void SelectPlaylistClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) _viewModel.SelectedPlaylistId = id;
    }
    private void AddDetailBookToPlaylistClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.DetailBook is not { } book) return;
        var ok = _viewModel.AddBookToSelectedPlaylist(book.Id);
        _viewModel.ReportAudioStatus(ok ? "Added to playlist: " + book.Title : "Select a playlist or this audiobook is already in it.");
    }
    private void RemovePlaylistBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) _viewModel.RemoveBookFromSelectedPlaylist(id);
    }
    private async void PlaySelectedPlaylistClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var books = _viewModel.SelectedPlaylistBooks.ToArray();
        if (books.Length == 0) { _viewModel.ReportAudioStatus("This playlist has no available audiobooks."); return; }
        ListeningQueueStore.Clear();
        foreach (var book in books) _viewModel.AddToUpNext(book.Id);
        var first = _viewModel.TakeNextFromUpNext();
        if (first is not null) await PlayAudiobookAsync(first);
        _viewModel.ReportAudioStatus("Playing playlist: " + (_viewModel.SelectedPlaylist?.Name ?? "Playlist"));
    }

    private void RemoveUpNextClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string audiobookId }) _viewModel.RemoveFromUpNext(audiobookId);
    }
    private void MoveUpNextUpClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string audiobookId }) return;
        var index = _viewModel.UpNextBooks.ToList().FindIndex(book => book.Id == audiobookId);
        if (index > 0) _viewModel.MoveUpNext(audiobookId, index - 1);
    }

    private async void PlayHistoryEntryClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string audiobookId }) return;
        var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is not null)
        {
            _viewModel.IsPlayerHistoryPanelVisible = false;
            await PlayAudiobookAsync(book);
        }
    }

    private async void PlayAudioClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book })
        {
            if (_viewModel.IsSelectionMode) { _viewModel.ToggleAudiobookSelection(book.Id); return; }
            await PlayAudiobookAsync(book);
        }
    }

    private async void PlayMenuBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookMenu();
        await PlayAudiobookAsync(book);
    }

    private void ConvertMenuBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is { } book) _viewModel.OpenConvertPage(book.Id);
    }
    private void CloseConvertClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseConvertPage();
    private void ConvertOperationClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { Tag: string t }) _viewModel.SetConvertOperation(t); }
    private void ConvertFormatClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { Tag: string t } && Enum.TryParse<Libation.Mobile.Core.Conversion.ConvertFormat>(t, out var f)) _viewModel.SetConvertFormat(f); }
    private void ConvertQualityClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { Tag: string t } && Enum.TryParse<Libation.Mobile.Core.Conversion.ConvertQuality>(t, out var q)) _viewModel.SetConvertQuality(q); }
    private void ConvertCustomStepClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { Tag: string t } && int.TryParse(t, out var d)) _viewModel.StepConvertCustom(d); }
    private void ConvertKeepMetadataClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleConvertKeepMetadata();
    private void ConvertReplaceClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleConvertReplace();
    private async void StartConvertClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.StartConvertAsync();
    private void CancelConvertClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CancelCurrentConvert();
    private void OpenConversionSettingsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenConversionSettingsPage();
    private void AutoConvertToggleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleAutoConvert();
    private void AutoFormatClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleAutoFormat();
    private void AutoQualityClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleAutoQuality();
    private void AutoSizeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleAutoSize();
    private void AutoChargingClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleAutoCharging();
    private void AutoKeepClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleAutoKeep();
    private void NotificationPlayerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleNotificationPlayer();

    private async void ScanMissingFileClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookMenu();
        await _viewModel.ScanMissingFileAsync(book.Id);
    }

    private async void PlayDetailBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.DetailBook is { } book)
            await PlayAudiobookAsync(book);
    }

    private async Task PlayAudiobookAsync(Audiobook book)
    {
        // Tapping play on the book that is already loaded pauses it; tapping again resumes.
        if (_localAudioPlayer is not null && _playingAudiobookId == book.Id)
        {
            if (_localAudioPlayer.IsPlaying) PauseAudioClicked(null, new Avalonia.Interactivity.RoutedEventArgs());
            else ResumeAudioClicked(null, new Avalonia.Interactivity.RoutedEventArgs());
            return;
        }
        if (string.IsNullOrWhiteSpace(book.AudioFilePath) &&
            book.Source == AudiobookSource.ArchiveOrg && !string.IsNullOrWhiteSpace(book.StreamingAudioUri))
        {
            await PlayArchiveOrgAudiobookAsync(book);
            return;
        }
        if (_localAudioPlayer is null)
        {
            _viewModel.ReportAudioStatus("Audio playback is unavailable on this platform.");
            return;
        }

        var playbackSessionGeneration = System.Threading.Interlocked.Increment(ref _playbackSessionGeneration);
        try
        {
            var resumeAt = _viewModel.GetResumePositionMilliseconds(book.Id);
            // Never read from a growing TDLib cache file while a Telegram transfer is active.
            // Wait for the normal download/import pipeline to finish, then play the local copy.
            if (book.Source == AudiobookSource.Telegram && string.IsNullOrWhiteSpace(book.AudioFilePath))
            {
                _viewModel.ReportAudioStatus(
                    "Download this Telegram audiobook first. Progressive playback is disabled to protect download speed.");
                return;
            }

            if (string.IsNullOrWhiteSpace(book.AudioFilePath) || !AudioPath.Exists(book.AudioFilePath))
            {
                _viewModel.ReportAudioStatus($"Audiobook unavailable: \"{book.Title}\" could not be found or accessed. It may have been moved or removed from the device.");
                return;
            }

            if (book.IsMultiTrack)
                _localAudioPlayer.PlayTracks(book.Tracks, resumeAt, book.Title);
            else
                _localAudioPlayer.Play(book.AudioFilePath, resumeAt, book.Title);

            _localAudioPlayer.SetArtwork(book.CoverImagePath);
            _playingAudiobookId = book.Id;
            ApplySavedBookSpeed(book.Id);
            _viewModel.SetNowPlayingBook(book.Id);
            await _viewModel.RecordPlaybackHistoryAsync(book.Id, resumeAt, _localAudioPlayer.DurationMilliseconds);
            await _viewModel.RecordPlaybackLogAsync(book.Id, "Played", resumeAt, _localAudioPlayer.DurationMilliseconds);
            _playbackProgressTimer.Start();
            _playbackCheckpointTimer.Start();
            _viewModel.ReportAudioStatus("Playing: " + book.Title);
            UpdatePlaybackProgressUi();

            await _viewModel.MarkPlaybackStartedAsync(book.Id);
            if (playbackSessionGeneration != System.Threading.Interlocked.Read(ref _playbackSessionGeneration))
                return;
            BeginChapterMetadataLoad(book.Id);
        }
        catch (FileNotFoundException)
        {
            if (playbackSessionGeneration == System.Threading.Interlocked.Read(ref _playbackSessionGeneration))
                _viewModel.ReportAudioStatus($"Audiobook unavailable: \"{book.Title}\" was removed or moved from the device.");
        }
        catch (DirectoryNotFoundException)
        {
            if (playbackSessionGeneration == System.Threading.Interlocked.Read(ref _playbackSessionGeneration))
                _viewModel.ReportAudioStatus($"Audiobook unavailable: the folder containing \"{book.Title}\" no longer exists.");
        }
        catch (Exception)
        {
            if (playbackSessionGeneration == System.Threading.Interlocked.Read(ref _playbackSessionGeneration))
                _viewModel.ReportAudioStatus($"Could not open \"{book.Title}\". The file may be inaccessible or damaged. Check its location and try again.");
        }
    }

    private async void PauseAudioClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_localAudioPlayer is null || _playingAudiobookId is null) return;
        try
        {
            _localAudioPlayer.Pause();
            // Keep UI polling active while paused so notification controls stay in sync.
            _playbackCheckpointTimer.Stop();
            await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, _localAudioPlayer.PositionMilliseconds);
            await _viewModel.RecordPlaybackHistoryAsync(_playingAudiobookId, _localAudioPlayer.PositionMilliseconds, _localAudioPlayer.DurationMilliseconds);
            await _viewModel.RecordPlaybackLogAsync(_playingAudiobookId, "Paused", _localAudioPlayer.PositionMilliseconds, _localAudioPlayer.DurationMilliseconds);
            UpdatePlaybackProgressUi();
            _viewModel.ReportAudioStatus("Playback paused. Your position has been saved.");
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not pause playback cleanly.");
        }
    }

    private void ResumeAudioClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_localAudioPlayer is null || _playingAudiobookId is null) return;
        try
        {
            _localAudioPlayer.Resume();
            _ = _viewModel.RecordPlaybackLogAsync(_playingAudiobookId, "Played", _localAudioPlayer.PositionMilliseconds, _localAudioPlayer.DurationMilliseconds);
            _playbackProgressTimer.Start();
            _playbackCheckpointTimer.Start();
            var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == _playingAudiobookId);
            if (book is not null) _viewModel.ReportAudioStatus("Playing: " + book.Title);
            UpdatePlaybackProgressUi();
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not resume playback.");
        }
    }

    private void CycleSkipBackClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleSkipBack();
    private void CycleSkipForwardClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleSkipForward();
    private void CycleDefaultSpeedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleDefaultSpeed();
    private void CycleAutoRewindClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleAutoRewind();
    private void ToggleKeepScreenOnClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleKeepScreenOn();

    private async void RewindAudioClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await SeekRelativeAsync(-PlayerSettingsStore.Current.SkipBackSeconds * 1000L);

    private void SetSleepSheetVisible(bool visible)
    {
        // Generated x:Name fields can be null in this project; look the control up by name.
        var sheet = ResolveControl(SleepTimerSheet, "SleepTimerSheet");
        if (sheet is not null) sheet.IsVisible = visible;
        else DiagnosticLog.Write("sleep timer sheet control not found");
    }

    private void SleepTimerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_localAudioPlayer is null || _playingAudiobookId is null)
        {
            _viewModel.ReportAudioStatus("Start an audiobook before setting a sleep timer.");
            return;
        }
        DiagnosticLog.Write("sleep timer sheet opened");
        SetSleepSheetVisible(true);
    }

    private void SleepSheetBodyTapped(object? sender, Avalonia.Input.TappedEventArgs e) => e.Handled = true;

    private void CloseSleepSheetClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => SetSleepSheetVisible(false);

    private void SleepOptionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        SetSleepSheetVisible(false);
        DiagnosticLog.Write("sleep option " + ((sender as Button)?.Tag ?? "?"));
        if (sender is not Button { Tag: string option } || _localAudioPlayer is null || _playingAudiobookId is null)
            return;

        if (option == "off")
        {
            CancelSleepTimer();
            _viewModel.ReportAudioStatus("Sleep timer is off.");
            return;
        }

        var timerPlayer = _localAudioPlayer as ISleepTimerAudioPlayer;
        if (int.TryParse(option, out var minutes))
        {
            _sleepAtPositionMilliseconds = null;
            _sleepTimerEndsAt = DateTimeOffset.UtcNow.AddMinutes(minutes);
            timerPlayer?.SetSleepTimer(_sleepTimerEndsAt, null);
            _sleepTimer.Start();
            UpdateSleepTimerButton();
            _viewModel.ReportAudioStatus($"Playback will stop in {minutes} minutes.");
            return;
        }

        long? target = null;
        if (option == "chapter")
        {
            var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == _playingAudiobookId);
            var chapters = AudiobookChapterService.Normalize(book?.Chapters, _localAudioPlayer.DurationMilliseconds);
            target = AudiobookChapterService.GetNextChapterPosition(chapters, _localAudioPlayer.PositionMilliseconds);
            if (target is null) // the last chapter, or no chapter list: this runs to the end of the book
                target = Math.Max(0, _localAudioPlayer.DurationMilliseconds - 300);
        }
        else if (option == "book")
        {
            target = Math.Max(0, _localAudioPlayer.DurationMilliseconds - 300);
        }
        if (target is null) return;

        _sleepTimerEndsAt = null;
        _sleepAtPositionMilliseconds = target;
        _sleepAtBookEnd = option == "book";
        timerPlayer?.SetSleepTimer(null, target);
        _sleepTimer.Start();
        UpdateSleepTimerButton();
        _viewModel.ReportAudioStatus(option == "book"
            ? "Playback will stop at the end of the book."
            : "Playback will stop at the end of this chapter.");
    }

    private void CancelSleepTimer()
    {
        _sleepTimer.Stop();
        _sleepTimerEndsAt = null;
        _sleepAtPositionMilliseconds = null;
        _sleepAtBookEnd = false;
        if (_localAudioPlayer is ISleepTimerAudioPlayer timerPlayer)
            timerPlayer.CancelSleepTimer();
        UpdateSleepTimerButton();
    }

    private void UpdateSleepTimerButton()
    {
        var sleepLabel = ResolveControl(SleepTimerCaptionLabel, "SleepTimerCaptionLabel");
        if (sleepLabel is null)
            return;

        if (_sleepAtPositionMilliseconds is not null)
        {
            sleepLabel.Text = _sleepAtBookEnd ? "⏱ End of book" : "⏱ End of chapter";
            return;
        }

        if (_sleepTimerEndsAt is not { } endsAt)
        {
            sleepLabel.Text = "⏱ Timer";
            return;
        }

        var remaining = endsAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            sleepLabel.Text = "⏱ Stopping…";
            return;
        }

        var totalSeconds = (int)Math.Ceiling(remaining.TotalSeconds);
        sleepLabel.Text = totalSeconds >= 3600
            ? $"⏱ {totalSeconds / 3600}:{totalSeconds % 3600 / 60:D2}:{totalSeconds % 60:D2}"
            : $"⏱ {totalSeconds / 60:D2}:{totalSeconds % 60:D2}";
    }

    private async void SleepTimerTick(object? sender, EventArgs e)
    {
        if (!_playbackProgressTimer.IsEnabled && _localAudioPlayer?.IsPlaying == true)
            _playbackProgressTimer.Start();
        var reached = false;
        if (_sleepAtPositionMilliseconds is { } target)
            reached = _localAudioPlayer is not null && _localAudioPlayer.PositionMilliseconds >= target;
        else if (_sleepTimerEndsAt is { } endsAt)
            reached = DateTimeOffset.UtcNow >= endsAt;
        else
        {
            _sleepTimer.Stop();
            UpdateSleepTimerButton();
            return;
        }

        if (!reached)
        {
            UpdateSleepTimerButton();
            return;
        }

        var playerToStop = _localAudioPlayer;
        var bookId = _playingAudiobookId;
        CancelSleepTimer();
        if (playerToStop is null || bookId is null)
            return;

        try
        {
            playerToStop.Pause();
            await _viewModel.SavePlaybackPositionForBookAsync(bookId, playerToStop.PositionMilliseconds);
            UpdatePlaybackProgressUi();
            _viewModel.ReportAudioStatus("Sleep timer finished. Playback paused and position saved.");
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Sleep timer finished, but playback could not be paused cleanly.");
        }
    }

    private async void ForwardAudioClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await SeekRelativeAsync(PlayerSettingsStore.Current.SkipForwardSeconds * 1000L);

    private async Task SeekRelativeAsync(long offsetMilliseconds)
    {
        if (_localAudioPlayer is null || _playingAudiobookId is null)
        {
            _viewModel.ReportAudioStatus("Start an audiobook before using the skip controls.");
            return;
        }

        try
        {
            var target = Math.Max(0, _localAudioPlayer.PositionMilliseconds + offsetMilliseconds);
            var duration = _localAudioPlayer.DurationMilliseconds;
            if (duration > 0) target = Math.Min(target, duration);
            _localAudioPlayer.Seek(target);
            await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, target);
            var skippedSeconds = Math.Abs(offsetMilliseconds / 1000L);
            _viewModel.ReportAudioStatus(offsetMilliseconds < 0
                ? $"Moved back {skippedSeconds} seconds. Playback position saved."
                : $"Moved forward {skippedSeconds} seconds. Playback position saved.");
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not change the playback position.");
        }
    }

    private async void MainViewUnloaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Do not cancel the ADRM queue when the UI unloads or the activity
        // moves to the background. The foreground notification service keeps
        // the process alive while the worker continues independently of this view.
        _stallWatchdog.Pause();
        if (_observedAccountPanel is not null)
        {
            _observedAccountPanel.PropertyChanged -= AccountPanelPropertyChanged;
            _observedAccountPanel = null;
        }
        _playbackProgressTimer.Stop();
        _playbackCheckpointTimer.Stop();
        _sleepTimer.Stop();
        // Detached cover controls clear their Source; release the shared decoded-image
        // caches as well so backgrounding does not retain tens of megabytes of bitmaps.
        AsyncCoverImage.ReleaseCache();
        ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider")
            ?.RemoveHandler(Avalonia.Input.InputElement.PointerPressedEvent, PlaybackSeekSliderPointerPressed);
        ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider")
            ?.RemoveHandler(Avalonia.Input.InputElement.PointerReleasedEvent, PlaybackSeekSliderPointerReleased);
        ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider")
            ?.RemoveHandler(Avalonia.Input.InputElement.PointerCaptureLostEvent, PlaybackSeekSliderPointerCaptureLost);
        _isSeekingPlaybackSlider = false;
        if (_localAudioPlayer is ILocalAudioPlayerStateNotifier notifier)
            notifier.PlaybackStateChanged -= LocalAudioPlayerStateChanged;
        if (_localAudioPlayer is ILocalAudioPlayerCompletionNotifier completionNotifier)
            completionNotifier.PlaybackCompleted -= LocalAudioPlaybackCompleted;
        _chapterMetadataLoadCts?.Cancel();
        _sleepTimer.Tick -= SleepTimerTick;
        _playbackProgressTimer.Tick -= PlaybackProgressTimerTick;
        _playbackCheckpointTimer.Tick -= PlaybackCheckpointTimerTick;
        if (_localAudioPlayer is null) return;
        try
        {
            if (_playingAudiobookId is not null)
            {
                // The Android foreground service owns playback independently of
                // this view. Unloading the UI must checkpoint progress, not pause
                // the audiobook; the service continues while the app is backgrounded.
                await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, _localAudioPlayer.PositionMilliseconds);
            }
        }
        catch (Exception) { /* Cleanup must continue even if saving progress fails. */ }
        finally
        {
            _localAudioPlayer.Dispose();
            _localAudioPlayer = null;
            _playingAudiobookId = null;
        }
    }

    private void UpdatePlaybackProgressUi()
    {
        var player = _localAudioPlayer;
        var position = Math.Max(0, player?.PositionMilliseconds ?? 0);
        var duration = Math.Max(0, player?.DurationMilliseconds ?? 0);
        var isPlaying = player?.IsPlaying == true;

        // After a jump the player needs a moment to catch up. Until it does, show the place the
        // listener chose, so the thumb never snaps back and then forward again.
        if (_pendingSeekTargetMs is { } pendingTarget)
        {
            if (Math.Abs(position - pendingTarget) < 1500 ||
                DateTimeOffset.UtcNow - _pendingSeekSetAt > TimeSpan.FromSeconds(2))
                _pendingSeekTargetMs = null;
            else
                position = pendingTarget;
        }

        // The mini player, expanded player and notification all read the same
        // ExoPlayer-backed adapter. Notifications push transitions; this timer
        // keeps elapsed/remaining time fresh between transitions.
        var playPauseButton = ResolveControl(PlayPauseButton, "PlayPauseButton");
        var miniPlayPauseButton = ResolveControl(MiniPlayPauseButton, "MiniPlayPauseButton");
        var miniProgressBar = ResolveControl(MiniPlayerProgress, "MiniPlayerProgress");
        var miniElapsedLabel = ResolveControl(MiniPlayerElapsedLabel, "MiniPlayerElapsedLabel");
        var miniDurationLabel = ResolveControl(MiniPlayerDurationLabel, "MiniPlayerDurationLabel");
        var seekSlider = ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider");
        var positionLabel = ResolveControl(PlaybackPositionLabel, "PlaybackPositionLabel");
        var durationLabel = ResolveControl(PlaybackDurationLabel, "PlaybackDurationLabel");
        var remainingLabel = ResolveControl(PlaybackRemainingLabel, "PlaybackRemainingLabel");

        var playPauseGeometry = isPlaying
            ? "M 5 4 H 9 V 20 H 5 Z M 15 4 H 19 V 20 H 15 Z"
            : "M 7.33 3 L 21.33 12 L 7.33 21 Z";
        if (playPauseButton is not null)
            playPauseButton.Foreground = ThemeMap.Brush("#FFFFFF");
        if (miniPlayPauseButton is not null)
            miniPlayPauseButton.Foreground = ThemeMap.Brush("#FFFFFF");

        // Only rebuild the icons when play/pause actually changes; this runs several times a second.
        if (_lastShownPlaying != isPlaying)
        {
            _lastShownPlaying = isPlaying;
            if (playPauseButton?.Content is Avalonia.Controls.Shapes.Path mainPlayPauseIcon)
            {
                mainPlayPauseIcon.Data = Avalonia.Media.Geometry.Parse(playPauseGeometry);
                mainPlayPauseIcon.Fill = ThemeMap.Brush("#FFFFFF");
                mainPlayPauseIcon.Stroke = ThemeMap.Brush("#FFFFFF");
            }
            if (miniPlayPauseButton?.Content is Avalonia.Controls.Shapes.Path miniPlayPauseIcon)
            {
                miniPlayPauseIcon.Data = Avalonia.Media.Geometry.Parse(playPauseGeometry);
                miniPlayPauseIcon.Fill = ThemeMap.Brush("#FFFFFF");
                miniPlayPauseIcon.Stroke = ThemeMap.Brush("#FFFFFF");
            }
        }
        if (miniProgressBar is not null)
            miniProgressBar.Value = duration > 0
                ? Math.Clamp(position * 100d / duration, 0d, 100d)
                : 0d;
        if (miniElapsedLabel is not null)
            miniElapsedLabel.Text = duration > 0
                ? FormatPlaybackTime(Math.Clamp(position, 0, duration))
                : "--:--";
        if (miniDurationLabel is not null)
            miniDurationLabel.Text = duration > 0
                ? FormatPlaybackTime(duration)
                : "--:--";

        UpdateCurrentChapterUi(position, duration);
        _viewModel.UpdateCurrentChapterPosition(position);

        // The main timeline represents the entire audiobook, not the current chapter.
        // Keep chapter navigation and chapter title separate from whole-book seeking.
        if (seekSlider is null || positionLabel is null || durationLabel is null || remainingLabel is null)
            return;

        var hasCurrentChapter = TryGetCurrentChapterRange(position, duration, out var chapterStart, out var chapterEnd);
        var seekRangeStart = hasCurrentChapter ? chapterStart : 0;
        var seekRangeEnd = hasCurrentChapter ? chapterEnd : duration;
        var seekRangeDuration = Math.Max(0, seekRangeEnd - seekRangeStart);

        _isUpdatingPlaybackSlider = true;
        try
        {
            // With chapter markers, the slider is scoped to the current chapter.
            // Without markers (or before the first marker), it remains whole-book.
            seekSlider.Maximum = Math.Max(1, seekRangeDuration);
            if (!_isSeekingPlaybackSlider)
                seekSlider.Value = duration > 0
                    ? Math.Clamp(position - seekRangeStart, 0, seekRangeDuration)
                    : 0;
            seekSlider.IsEnabled = duration > 0 && _playingAudiobookId is not null;

            positionLabel.Text = duration > 0
                ? FormatPlaybackTime(hasCurrentChapter
                    ? Math.Clamp(position - chapterStart, 0, Math.Max(0, chapterEnd - chapterStart))
                    : Math.Clamp(position, 0, duration))
                : "--:--";
            durationLabel.Text = duration > 0
                ? "−" + FormatPlaybackTime(Math.Max(0, duration - position))
                : "−--:--";
            remainingLabel.Text = duration > 0
                ? "−" + FormatPlaybackTime(Math.Max(0, (hasCurrentChapter ? chapterEnd : duration) - position))
                : "−--:--";
        }
        finally { _isUpdatingPlaybackSlider = false; }
    }

    private T? ResolveControl<T>(T? generatedControl, string name) where T : Control
        => generatedControl ?? this.FindControl<T>(name);

    private void AttachPlaybackStateNotifications()
    {
        if (_localAudioPlayer is ILocalAudioPlayerStateNotifier notifier)
        {
            notifier.PlaybackStateChanged -= LocalAudioPlayerStateChanged;
            notifier.PlaybackStateChanged += LocalAudioPlayerStateChanged;
        }
        if (_localAudioPlayer is ILocalAudioPlayerCompletionNotifier completionNotifier)
        {
            completionNotifier.PlaybackCompleted -= LocalAudioPlaybackCompleted;
            completionNotifier.PlaybackCompleted += LocalAudioPlaybackCompleted;
        }
    }

    private void LocalAudioPlayerStateChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (_localAudioPlayer?.IsPlaying == true && !_playbackProgressTimer.IsEnabled)
                _playbackProgressTimer.Start();
            UpdatePlaybackProgressUi();
        }, DispatcherPriority.Background);

    private void LocalAudioPlaybackCompleted(object? sender, AudioPlaybackCompletedEventArgs e)
    {
        // Capture which play request was current when the engine reported EOF.
        // A replay of the same audiobook gets a different generation even though
        // its catalogue ID and file path are identical.
        var playbackSessionGeneration = System.Threading.Interlocked.Read(ref _playbackSessionGeneration);
        Dispatcher.UIThread.Post(
            () => _ = HandleLocalAudioPlaybackCompletedAsync(e, playbackSessionGeneration),
            DispatcherPriority.Normal);
    }

    private async Task HandleLocalAudioPlaybackCompletedAsync(
        AudioPlaybackCompletedEventArgs e,
        long playbackSessionGeneration)
    {
        // Match by the completed file path rather than the currently selected row:
        // ExoPlayer may finish just as the user navigates to another screen/title.
        var completedBook = _viewModel.LocalAudioBooks.FirstOrDefault(book =>
            !string.IsNullOrWhiteSpace(book.AudioFilePath) &&
            string.Equals(book.AudioFilePath, e.FilePath, StringComparison.Ordinal));
        if (completedBook is null)
            return;

        await _viewModel.RecordPlaybackHistoryAsync(completedBook.Id, e.DurationMilliseconds, e.DurationMilliseconds, completed: true);
        await _viewModel.MarkPlaybackCompletedAsync(completedBook.Id);

        // Do not let an earlier completion callback clear a replay of the same
        // audiobook. IDs are not session-unique, so compare the generation as
        // well. If replay began while the completion save was in flight, restore
        // the new session's In progress status after the older Finished write.
        if (playbackSessionGeneration != System.Threading.Interlocked.Read(ref _playbackSessionGeneration))
        {
            if (string.Equals(_playingAudiobookId, completedBook.Id, StringComparison.Ordinal))
                await _viewModel.MarkPlaybackStartedAsync(completedBook.Id);
            return;
        }

        // A different audiobook may have started while this completion was
        // being saved. Its player must remain untouched.
        if (!string.Equals(_playingAudiobookId, completedBook.Id, StringComparison.Ordinal))
            return;

        _playbackProgressTimer.Stop();
        _playbackCheckpointTimer.Stop();
        _sleepTimer.Stop();
        _chapterMetadataLoadCts?.Cancel();
        _chapterMetadataLoadCts = null;
        _chapterMetadataLoadBookId = null;
        _chapterInfoStatusBookId = null;
        _chapterInfoStatusTitle = null;
        _chapterInfoStatusMessage = null;

        _viewModel.ClearNowPlayingBook(completedBook.Id);
        _playingAudiobookId = null;
        var nextBook = _viewModel.TakeNextFromUpNext();
        if (nextBook is not null)
        {
            _viewModel.ReportAudioStatus("Up Next: " + nextBook.Title);
            await PlayAudiobookAsync(nextBook);
            return;
        }
        _viewModel.ReportAudioStatus("Finished: " + completedBook.Title);
    }

    private void BeginChapterMetadataLoad(string audiobookId)
    {
        _chapterMetadataLoadCts?.Cancel();
        _chapterMetadataLoadCts = null;
        _chapterMetadataLoadBookId = audiobookId;
        _chapterInfoStatusBookId = audiobookId;

        var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is null)
        {
            _chapterInfoStatusTitle = "Chapter information unavailable";
            _chapterInfoStatusMessage = "The current audiobook could not be found in the local catalogue.";
            UpdatePlaybackProgressUi();
            return;
        }

        var chapters = AudiobookChapterService.Normalize(book.Chapters);
        if (chapters.Count > 0)
        {
            _chapterInfoStatusBookId = null;
            _chapterInfoStatusTitle = null;
            _chapterInfoStatusMessage = null;
            SetPlayerChapterPositions(book);
            UpdatePlaybackProgressUi();
            return;
        }

        _chapterInfoStatusTitle = "Loading chapter information…";
        _chapterInfoStatusMessage = "Checking the audiobook file for embedded chapter markers.";
        UpdatePlaybackProgressUi();

        var cancellation = new CancellationTokenSource();
        _chapterMetadataLoadCts = cancellation;
        _ = LoadChapterMetadataWithTimeoutAsync(audiobookId, cancellation);
    }

    private async Task LoadChapterMetadataWithTimeoutAsync(string audiobookId, CancellationTokenSource cancellation)
    {
        var timedOut = false;
        try
        {
            var loadTask = _viewModel.LoadChapterMetadataAsync(audiobookId, cancellation.Token);
            var completed = await Task.WhenAny(loadTask, Task.Delay(TimeSpan.FromSeconds(5)));
            if (completed != loadTask)
            {
                timedOut = true;
                cancellation.Cancel();
                SetChapterInformationStatus(
                    audiobookId,
                    "Chapter information unavailable",
                    "Reading embedded chapter markers took longer than 5 seconds. Playback can continue; add markers in audiobook details if needed.");
                _ = ObserveTimedOutChapterLoadAsync(loadTask, cancellation, audiobookId);
                return;
            }

            var loaded = await loadTask;
            if (!string.Equals(_playingAudiobookId, audiobookId, StringComparison.Ordinal))
                return;

            var refreshedBook = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == audiobookId);
            var chapters = AudiobookChapterService.Normalize(refreshedBook?.Chapters);
            if (loaded && chapters.Count > 0 && refreshedBook is not null)
            {
                _chapterInfoStatusBookId = null;
                _chapterInfoStatusTitle = null;
                _chapterInfoStatusMessage = null;
                SetPlayerChapterPositions(refreshedBook);
                UpdatePlaybackProgressUi();
            }
            else
            {
                SetChapterInformationStatus(
                    audiobookId,
                    "Chapter information unavailable",
                    "No embedded chapter markers were found. Add chapter markers in audiobook details.");
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A new audiobook or view lifecycle cancelled this metadata read.
        }
        catch (Exception ex)
        {
            SetChapterInformationStatus(
                audiobookId,
                "Chapter information unavailable",
                $"Chapter metadata could not be read ({ex.GetType().Name}). Playback can continue.");
        }
        finally
        {
            if (!timedOut)
            {
                if (ReferenceEquals(_chapterMetadataLoadCts, cancellation))
                {
                    _chapterMetadataLoadCts = null;
                    _chapterMetadataLoadBookId = null;
                }
                cancellation.Dispose();
            }
        }
    }

    private async Task ObserveTimedOutChapterLoadAsync(
        Task<bool> loadTask,
        CancellationTokenSource cancellation,
        string audiobookId)
    {
        try { await loadTask; }
        catch (Exception) { /* The visible timeout state has already been reported. */ }
        finally
        {
            if (ReferenceEquals(_chapterMetadataLoadCts, cancellation))
            {
                _chapterMetadataLoadCts = null;
                _chapterMetadataLoadBookId = null;
            }
            cancellation.Dispose();
        }
    }

    private void SetChapterInformationStatus(string audiobookId, string title, string message)
    {
        if (!string.Equals(_playingAudiobookId, audiobookId, StringComparison.Ordinal))
            return;
        _chapterInfoStatusBookId = audiobookId;
        _chapterInfoStatusTitle = title;
        _chapterInfoStatusMessage = message;
        UpdatePlaybackProgressUi();
    }

    private bool TryGetCurrentChapterRange(
        long positionMilliseconds,
        long durationMilliseconds,
        out long chapterStart,
        out long chapterEnd)
    {
        chapterStart = 0;
        chapterEnd = Math.Max(0, durationMilliseconds);

        var book = _playingAudiobookId is null
            ? null
            : _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == _playingAudiobookId);
        var chapters = AudiobookChapterService.Normalize(book?.Chapters, durationMilliseconds);
        var currentIndex = AudiobookChapterService.FindCurrentChapterIndex(chapters, positionMilliseconds);
        if (currentIndex < 0)
            return false;

        chapterStart = chapters[currentIndex].StartPositionMilliseconds;
        chapterEnd = currentIndex + 1 < chapters.Count
            ? chapters[currentIndex + 1].StartPositionMilliseconds
            : Math.Max(chapterStart, durationMilliseconds);
        return chapterEnd >= chapterStart;
    }

    private void SetPlayerChapterPositions(Audiobook book)
    {
        if (_localAudioPlayer is not IChapterPositionAudioPlayer chapterPlayer) return;
        var chapters = AudiobookChapterService.Normalize(book.Chapters, _localAudioPlayer.DurationMilliseconds);
        chapterPlayer.SetChapterMetadata(chapters);
    }

    private void UpdateCurrentChapterUi(long positionMilliseconds, long durationMilliseconds)
    {
        var titleLabel = ResolveControl(CurrentChapterTitleLabel, "CurrentChapterTitleLabel");
        var progressLabel = ResolveControl(ChapterProgressLabel, "ChapterProgressLabel");
        if (titleLabel is null || progressLabel is null)
            return;

        var book = _playingAudiobookId is null
            ? null
            : _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == _playingAudiobookId);
        var chapters = AudiobookChapterService.Normalize(book?.Chapters, durationMilliseconds);
        var currentIndex = AudiobookChapterService.FindCurrentChapterIndex(chapters, positionMilliseconds);

        if (chapters.Count == 0)
        {
            titleLabel.Text = _chapterInfoStatusBookId == _playingAudiobookId
                ? _chapterInfoStatusTitle ?? "Chapter information unavailable"
                : book is null ? "No audiobook selected" : "Chapter information unavailable";
            progressLabel.Text = _chapterInfoStatusBookId == _playingAudiobookId
                ? _chapterInfoStatusMessage ?? "No embedded chapter markers are available."
                : book is null
                    ? "Choose an audiobook to display chapter information."
                    : "No embedded chapter markers were found. Add markers in audiobook details.";
            return;
        }

        if (currentIndex < 0)
        {
            titleLabel.Text = "Before first chapter";
            progressLabel.Text = $"Starts at {FormatPlaybackTime(chapters[0].StartPositionMilliseconds)}";
            return;
        }

        var current = chapters[currentIndex];
        var end = currentIndex + 1 < chapters.Count
            ? chapters[currentIndex + 1].StartPositionMilliseconds
            : durationMilliseconds;
        titleLabel.Text = current.Title;
        var chapterDuration = Math.Max(0, end - current.StartPositionMilliseconds);
        var chapterElapsed = Math.Clamp(positionMilliseconds - current.StartPositionMilliseconds, 0, chapterDuration);
        progressLabel.Text = chapterDuration > 0
            ? $"Chapter {currentIndex + 1} of {chapters.Count} · {FormatPlaybackTime(chapterElapsed)} / {FormatPlaybackTime(chapterDuration)}"
            : $"Chapter {currentIndex + 1} of {chapters.Count} · Duration unavailable";
    }

    private static string FormatPlaybackTime(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private long GetAudiobookSeekTarget(double sliderValue, long currentPosition, long duration)
    {
        var targetOffset = Math.Max(0, (long)sliderValue);
        if (TryGetCurrentChapterRange(currentPosition, duration, out var chapterStart, out var chapterEnd))
        {
            return Math.Clamp(chapterStart + targetOffset, chapterStart, chapterEnd);
        }

        return duration > 0 ? Math.Clamp(targetOffset, 0, duration) : targetOffset;
    }

    // ---- Swipe the full player down to shrink it into the mini player ----
    private Avalonia.Point? _swipeStart;
    private DateTimeOffset _swipeStartedAt;
    private bool _swipeActive;
    private bool _swipeAnimating;

    private void AttachSwipeToMiniPlayer()
    {
        var root = ResolveControl(FullPlayerRoot, "FullPlayerRoot");
        if (root is null) return;
        root.RenderTransform = new Avalonia.Media.TranslateTransform();
        root.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, SwipePressed,
            Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        root.AddHandler(Avalonia.Input.InputElement.PointerMovedEvent, SwipeMoved,
            Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        root.AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, SwipeReleased,
            Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        root.AddHandler(Avalonia.Input.InputElement.PointerCaptureLostEvent, SwipeCaptureLost,
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // ---- Swipe the book details page down to close it (only when scrolled to the top) ----

    /// <summary>Drag a handle bar down: the page follows the finger live, then closes or springs back.</summary>
    private void AttachHandleDrag(string handleName, string targetName, Action close)
    {
        var handle = this.FindControl<Control>(handleName);
        var target = this.FindControl<Control>(targetName);
        if (handle is null || target is null) return;
        if (target.RenderTransform is not Avalonia.Media.TranslateTransform) target.RenderTransform = new Avalonia.Media.TranslateTransform();
        Avalonia.Point? start = null;
        var startedAt = DateTimeOffset.UtcNow;
        var animating = false;
        handle.PointerPressed += (_, e) =>
        {
            if (animating) return;
            start = e.GetPosition(this);
            startedAt = DateTimeOffset.UtcNow;
            e.Pointer.Capture(handle);
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (start is not { } s || animating) return;
            SetPlayerOffset(target, Math.Max(0, e.GetPosition(this).Y - s.Y));
        };
        async void End(double? endY)
        {
            if (start is not { } s) return;
            start = null;
            if (animating) return;
            var dy = Math.Max(0, (endY ?? s.Y) - s.Y);
            var elapsed = Math.Max(1, (DateTimeOffset.UtcNow - startedAt).TotalMilliseconds);
            var height = Math.Max(1, target.Bounds.Height);
            animating = true;
            try
            {
                if (dy > height * 0.18 || (dy / elapsed > 0.6 && dy > 50))
                {
                    await AnimatePlayerOffsetAsync(target, dy, height, 180);
                    close();
                    SetPlayerOffset(target, 0);
                }
                else await AnimatePlayerOffsetAsync(target, dy, 0, 160);
            }
            finally { animating = false; }
        }
        handle.PointerReleased += (_, e) => { End(e.GetPosition(this).Y); e.Pointer.Capture(null); };
        handle.PointerCaptureLost += (_, _) => End(null);
    }

    private double _homeScrollOffset;
    private double _lastFabScrollOffset;
    private bool _forceScrollTopOnNextPageChange;
    private bool _audiobookBayAutoLoadInFlight;

    /// <summary>Returning to a page restores its remembered position unless navigation explicitly requests the top.</summary>
    private readonly Dictionary<string, double> _scrollOffsets = [];
    private string? _scrollKey;
    private double _currentScrollOffset;
    private bool _scrollSettling;
    private bool _scrollUpdatePending;

    /// <summary>One key per page the scroller can show; null while a full-screen overlay (player, chapters) covers it.</summary>
    private string? ScrollPageKey()
    {
        var vm = _viewModel;
        if (vm.IsFullPlayerVisible || vm.IsChaptersVisible) return null;
        if (vm.IsEditVisible) return "edit";
        if (vm.IsBookDetailsVisible) return "details";
        var tab = vm.IsHomeTab ? "home" : vm.IsHomeSearchVisible ? "home-search"
            : vm.IsLibraryRootVisible ? "library-" + (vm.IsAudibleSourceSelected ? "audible" : vm.IsTelegramSourceSelected ? "telegram" : "audiobookbay")
            : vm.IsFreeLibraryPickerPage ? "free-library-sources"
            : vm.IsAudibleSearchPage ? "audible-search"
            : vm.IsAudiobookBayHomePage ? "audiobookbay-home"
            : vm.IsAudiobookBayLatestPage ? "audiobookbay-latest"
            : vm.IsLibriVoxDetailsPage ? "librivox-details"
            : vm.IsLibriVoxPage ? "librivox"
            : vm.IsTelegramManagePage ? "tg-manage"
            : vm.IsTelegramChannelPage ? "tg-channel" : vm.IsTorrentAddPage ? "torrent-add"
            : vm.IsPodcastEpisodesPage ? "podcast" : vm.IsTelegramUploadPage ? "tg-upload"
            : vm.IsAudibleAccountTab ? "account" : vm.IsDownloadsPageVisible ? "downloads" : vm.IsSettingsTab ? "settings" : "other";
        return tab;
    }

    /// <summary>Coming back to a list returns to the exact spot; opening a new page starts at its top.</summary>
    private void AttachHomeScrollRestore()
    {
        var scroller = ResolveControl(MainScrollViewer, "MainScrollViewer");
        if (scroller is null) return;
        _scrollKey = ScrollPageKey();
        scroller.ScrollChanged += (_, _) =>
        {
            if (_scrollUpdatePending) return;
            _scrollUpdatePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _scrollUpdatePending = false;
                var y = scroller.Offset.Y;
                if (!_scrollSettling) _currentScrollOffset = y;

                // Coalesce bursts into one lightweight render-priority update.
                if (_viewModel.IsHomeTab) _homeScrollOffset = y;
                var delta = y - _lastFabScrollOffset;
                if (Math.Abs(delta) > 1.5) CancelLongPress();
                _lastFabScrollOffset = y;
                if (y < 24 || delta < -3) _viewModel.SetImportFabScrolledAway(false);
                else if (delta > 3) _viewModel.SetImportFabScrolledAway(true);

                if (y < 0)
                {
                    scroller.Offset = new Avalonia.Vector(scroller.Offset.X, 0);
                    y = 0;
                }

                var remaining = scroller.Extent.Height - (y + scroller.Viewport.Height);
                if (_viewModel.IsLibraryRootVisible && _viewModel.IsAudibleSourceSelected
                    && remaining < Math.Max(720, scroller.Viewport.Height * 1.25))
                    _viewModel.LoadMoreAudibleBooks();

                if (_viewModel.IsAudibleSearchPage && remaining < 1200)
                    _ = _viewModel.LoadMoreAudibleResultsAsync();

                if (_viewModel.IsHomeTab &&
                    remaining < Math.Max(720, scroller.Viewport.Height * 1.25))
                    _viewModel.LoadMoreHomeLocalAudiobooks();

                TryLoadMoreAudiobookBayFromScroll(scroller);
                TryLoadMoreLibriVoxFromScroll(scroller);
            }, DispatcherPriority.Render);
        };
        _viewModel.PropertyChanged += (_, args) =>
        {
            var key = ScrollPageKey();
            if (key is not null && key != _scrollKey)
            {
                if (_scrollKey is not null) _scrollOffsets[_scrollKey] = _currentScrollOffset;
                _scrollKey = key;
                var remembered = _forceScrollTopOnNextPageChange
                    || key is "details" or "edit" or "tg-channel"
                    ? 0d
                    : _scrollOffsets.GetValueOrDefault(key, 0d);
                _scrollSettling = true;
                void Apply() => scroller.Offset = new Avalonia.Vector(0, remembered);
                Avalonia.Threading.Dispatcher.UIThread.Post(Apply, Avalonia.Threading.DispatcherPriority.Loaded);
                Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                {
                    Apply();
                    _currentScrollOffset = scroller.Offset.Y;
                    _scrollSettling = false;
                    TryLoadMoreAudiobookBayFromScroll(scroller);
                    TryLoadMoreLibriVoxFromScroll(scroller);
                }, TimeSpan.FromMilliseconds(160));
            }

            // A short first page may not create enough content to scroll. Check again
            // after paging finishes so the next page loads until the viewport is filled.
            if (args.PropertyName == nameof(MainViewModel.IsAudiobookBayBusy) && !_viewModel.IsAudiobookBayBusy)
                Avalonia.Threading.DispatcherTimer.RunOnce(
                    () => TryLoadMoreAudiobookBayFromScroll(scroller), TimeSpan.FromMilliseconds(100));
            if (args.PropertyName == nameof(MainViewModel.IsLibriVoxBusy) && !_viewModel.IsLibriVoxBusy)
                Avalonia.Threading.DispatcherTimer.RunOnce(
                    () => TryLoadMoreLibriVoxFromScroll(scroller), TimeSpan.FromMilliseconds(100));
        };
    }

    private void TryLoadMoreAudiobookBayFromScroll(ScrollViewer scroller)
    {
        if (_audiobookBayAutoLoadInFlight || !_viewModel.IsAudiobookBayLatestPage || !_viewModel.CanLoadMoreAudiobookBay)
            return;

        var remaining = scroller.Extent.Height - (scroller.Offset.Y + scroller.Viewport.Height);
        if (remaining > 480) return;

        _audiobookBayAutoLoadInFlight = true;
        _ = LoadNextAudiobookBayPageFromScrollAsync(scroller);
    }
    private async void AudiobookBayPageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AudiobookBayPageButton page }) await _viewModel.GoToAudiobookBayPageAsync(page.Number);
    }

    private async Task LoadNextAudiobookBayPageFromScrollAsync(ScrollViewer scroller)
    {
        try
        {
            await _viewModel.LoadMoreAudiobookBayAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Audiobook Bay automatic paging failed: " + ex.GetType().Name);
        }
        finally
        {
            _audiobookBayAutoLoadInFlight = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => TryLoadMoreAudiobookBayFromScroll(scroller));
        }
    }


    private bool _libriVoxAutoLoadInFlight;

    private void TryLoadMoreLibriVoxFromScroll(ScrollViewer scroller)
    {
        if (_libriVoxAutoLoadInFlight || !_viewModel.IsLibriVoxPage || !_viewModel.CanLoadMoreLibriVox)
            return;

        var remaining = scroller.Extent.Height - (scroller.Offset.Y + scroller.Viewport.Height);
        if (remaining > 480) return;

        _libriVoxAutoLoadInFlight = true;
        _ = LoadNextLibriVoxBatchFromScrollAsync(scroller);
    }

    private async Task LoadNextLibriVoxBatchFromScrollAsync(ScrollViewer scroller)
    {
        try
        {
            await _viewModel.LoadMoreLibriVoxAsync();
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("LibriVox automatic loading failed: " + exception.GetType().Name);
        }
        finally
        {
            _libriVoxAutoLoadInFlight = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => TryLoadMoreLibriVoxFromScroll(scroller));
        }
    }

    private void ResetVisibleScrollToTop()
    {
        var scroller = ResolveControl(MainScrollViewer, "MainScrollViewer");
        if (scroller is null) return;
        if (_scrollKey is not null) _scrollOffsets[_scrollKey] = 0;
        var key = ScrollPageKey();
        if (key is not null) _scrollOffsets[key] = 0;
        _currentScrollOffset = 0;
        _scrollSettling = true;
        void Apply() => scroller.Offset = new Avalonia.Vector(0, 0);
        Avalonia.Threading.Dispatcher.UIThread.Post(Apply, Avalonia.Threading.DispatcherPriority.Loaded);
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            Apply();
            _currentScrollOffset = 0;
            _scrollSettling = false;
        }, TimeSpan.FromMilliseconds(240));
    }

    private void NavigateToTabAtTop(int tabIndex)
    {
        _forceScrollTopOnNextPageChange = true;
        try { _viewModel.SelectTab(tabIndex); }
        finally { _forceScrollTopOnNextPageChange = false; }
        ResetVisibleScrollToTop();
    }

    private void SelectLibrarySourceAtTop(int sourceIndex)
    {
        _forceScrollTopOnNextPageChange = true;
        try { _viewModel.SelectLibrarySource(sourceIndex); }
        finally { _forceScrollTopOnNextPageChange = false; }
        ResetVisibleScrollToTop();
    }

    private void OpenDownloadsPageAtTop()
    {
        _forceScrollTopOnNextPageChange = true;
        try { _viewModel.OpenDownloadsPage(); }
        finally { _forceScrollTopOnNextPageChange = false; }
        ResetVisibleScrollToTop();
    }

    private void SwipePressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (_swipeAnimating || sender is not Control root) return;
        // The seek bar owns horizontal drags; never start a swipe from it.
        if (e.Source is Avalonia.Visual source &&
            Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Slider>(source, true) is not null)
        {
            _swipeStart = null;
            return;
        }
        _swipeStart = e.GetPosition(root);
        _swipeStartedAt = DateTimeOffset.UtcNow;
        _swipeActive = false;
    }

    private void SwipeMoved(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (_swipeStart is not { } start || _swipeAnimating || sender is not Control root) return;
        var dy = e.GetPosition(root).Y - start.Y;
        var dx = e.GetPosition(root).X - start.X;
        if (!_swipeActive)
        {
            // Wait until the finger clearly moves down more than sideways.
            if (dy < 14 || Math.Abs(dy) < Math.Abs(dx) * 1.5) return;
            _swipeActive = true;
        }
        SetPlayerOffset(root, Math.Max(0, dy));
    }

    private async void SwipeReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (sender is not Control root) return;
        var start = _swipeStart;
        var active = _swipeActive;
        _swipeStart = null;
        _swipeActive = false;
        if (!active || start is null || _swipeAnimating) return;

        var dy = Math.Max(0, e.GetPosition(root).Y - start.Value.Y);
        var elapsed = Math.Max(1, (DateTimeOffset.UtcNow - _swipeStartedAt).TotalMilliseconds);
        var fling = dy / elapsed > 0.6 && dy > 60;
        var height = Math.Max(1, root.Bounds.Height);
        _swipeAnimating = true;
        try
        {
            if (dy > height * 0.22 || fling)
            {
                await AnimatePlayerOffsetAsync(root, dy, height, 180);
                _viewModel.CloseFullPlayer();
                SetPlayerOffset(root, 0);
            }
            else
            {
                await AnimatePlayerOffsetAsync(root, dy, 0, 160);
            }
        }
        finally { _swipeAnimating = false; }
    }

    private void SwipeCaptureLost(object? sender, Avalonia.Input.PointerCaptureLostEventArgs e)
    {
        if (_swipeActive || _swipeAnimating || sender is not Control root) return;
        _swipeStart = null;
    }

    private static void SetPlayerOffset(Control root, double y)
    {
        if (root.RenderTransform is Avalonia.Media.TranslateTransform t) t.Y = y;
        var height = Math.Max(1, root.Bounds.Height);
        root.Opacity = 1 - Math.Clamp(y / height, 0, 1) * 0.55;
    }

    private static async Task AnimatePlayerOffsetAsync(Control root, double from, double to, int milliseconds)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var t = Math.Min(1d, clock.ElapsedMilliseconds / (double)milliseconds);
            var eased = 1 - Math.Pow(1 - t, 3);
            SetPlayerOffset(root, from + (to - from) * eased);
            if (t >= 1) break;
            await Task.Delay(16);
        }
        if (to == 0) root.Opacity = 1;
    }

    private sealed class SeekPreviewObserver(MainView owner) : IObserver<double>
    {
        public void OnNext(double value) => owner.ShowSeekPreview(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    /// <summary>While the thumb is being dragged, keep the time labels in step with it.</summary>
    private void ShowSeekPreview(double value)
    {
        if (!_isSeekingPlaybackSlider || _isUpdatingPlaybackSlider) return;
        var slider = ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider");
        var positionLabel = ResolveControl(PlaybackPositionLabel, "PlaybackPositionLabel");
        var remainingLabel = ResolveControl(PlaybackRemainingLabel, "PlaybackRemainingLabel");
        if (slider is null || positionLabel is null || remainingLabel is null) return;
        positionLabel.Text = FormatPlaybackTime((long)Math.Max(0, value));
        remainingLabel.Text = "−" + FormatPlaybackTime((long)Math.Max(0, slider.Maximum - value));
    }

    private void PlaybackSeekSliderPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (_isUpdatingPlaybackSlider || _localAudioPlayer is null || _playingAudiobookId is null)
            return;

        _isSeekingPlaybackSlider = true;
    }

    private void PlaybackSeekSliderPointerCaptureLost(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!_isSeekingPlaybackSlider)
            return;

        // If the gesture is interrupted (for example, the app loses pointer capture),
        // abandon the preview value and let the next progress update restore playback time.
        _isSeekingPlaybackSlider = false;
        UpdatePlaybackProgressUi();
    }

    private async void PlaybackSeekSliderPointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        var seekSlider = ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider");
        if (!_isSeekingPlaybackSlider)
            return;

        _isSeekingPlaybackSlider = false;
        var player = _localAudioPlayer;
        var audiobookId = _playingAudiobookId;
        if (_isUpdatingPlaybackSlider || player is null || audiobookId is null || seekSlider is null)
        {
            UpdatePlaybackProgressUi();
            return;
        }

        try
        {
            var duration = player.DurationMilliseconds;
            var target = GetAudiobookSeekTarget(seekSlider.Value, player.PositionMilliseconds, duration);
            _pendingSeekTargetMs = target;
            _pendingSeekSetAt = DateTimeOffset.UtcNow;
            player.Seek(target);
            UpdateCurrentChapterUi(target, duration);
            UpdatePlaybackProgressUi();
            await _viewModel.SavePlaybackPositionForBookAsync(audiobookId, target);
        }
        catch (Exception)
        {
            // A seek gesture must never crash the UI thread. The player may have
            // moved successfully even if persisting its resume position failed.
            UpdatePlaybackProgressUi();
            _viewModel.ReportAudioStatus("Playback moved, but its new position could not be saved.");
        }
    }

    private async void SeekToSelectedPositionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var seekSlider = ResolveControl(PlaybackSeekSlider, "PlaybackSeekSlider");
        if (_isUpdatingPlaybackSlider || _localAudioPlayer is null || _playingAudiobookId is null || seekSlider is null)
            return;

        try
        {
            var duration = _localAudioPlayer.DurationMilliseconds;
            var target = GetAudiobookSeekTarget(
                seekSlider.Value, _localAudioPlayer.PositionMilliseconds, duration);
            _localAudioPlayer.Seek(target);
            await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, target);
            UpdatePlaybackProgressUi();
            _viewModel.ReportAudioStatus("Playback position updated.");
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not seek to that position.");
        }
    }

    private async void PreviousChapterClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await SeekChapterAsync(forward: false);

    private async void NextChapterClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await SeekChapterAsync(forward: true);

    private async Task SeekChapterAsync(bool forward)
    {
        if (_localAudioPlayer is null || _playingAudiobookId is null)
        {
            _viewModel.ReportAudioStatus("Start an audiobook before using chapter navigation.");
            return;
        }

        var book = _viewModel.LocalAudioBooks.FirstOrDefault(item => item.Id == _playingAudiobookId);
        var chapters = AudiobookChapterService.Normalize(book?.Chapters, _localAudioPlayer.DurationMilliseconds);
        if (chapters.Count == 0)
        {
            _viewModel.ReportAudioStatus("No chapter markers are available for this audiobook yet.");
            return;
        }

        var position = Math.Max(0, _localAudioPlayer.PositionMilliseconds);
        var currentIndex = AudiobookChapterService.FindCurrentChapterIndex(chapters, position);
        long target;
        if (forward)
        {
            var next = AudiobookChapterService.GetNextChapterPosition(chapters, position);
            if (next is null)
            {
                _viewModel.ReportAudioStatus("You are at the last chapter.");
                return;
            }
            target = next.Value;
        }
        else
        {
            // A second press near the beginning of a chapter returns to the previous chapter.
            var currentStart = currentIndex >= 0 ? chapters[currentIndex].StartPositionMilliseconds : 0;
            if (currentIndex >= 0 && position - currentStart > 5_000)
                target = currentStart;
            else if (currentIndex > 0)
                target = chapters[currentIndex - 1].StartPositionMilliseconds;
            else
                target = chapters[0].StartPositionMilliseconds;
        }

        try
        {
            _localAudioPlayer.Seek(target);
            await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, target);
            await _viewModel.RecordPlaybackLogAsync(_playingAudiobookId, forward ? "Moved to next chapter" : "Moved to previous chapter", target, _localAudioPlayer.DurationMilliseconds);
            var targetIndex = AudiobookChapterService.FindCurrentChapterIndex(chapters, target);
            var chapterTitle = targetIndex >= 0 ? chapters[targetIndex].Title : "chapter";
            UpdatePlaybackProgressUi();
            _viewModel.ReportAudioStatus($"Jumped to {chapterTitle}.");
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not navigate to that chapter.");
        }
    }

    private int _progressTickCount;

    private void PlaybackProgressTimerTick(object? sender, EventArgs e)
    {
        try
        {
            UpdatePlaybackProgressUi();
            if (++_progressTickCount % 80 == 0 && _localAudioPlayer is { } p)
                DiagnosticLog.Write($"clock pos={p.PositionMilliseconds}ms dur={p.DurationMilliseconds}ms playing={p.IsPlaying}");
        }
        catch (Exception ex) { DiagnosticLog.Write("progress tick failed: " + ex.Message); }
    }

    private async void PlaybackCheckpointTimerTick(object? sender, EventArgs e)
    {
        if (_isSavingPlaybackPosition || _localAudioPlayer is null || _playingAudiobookId is null) return;
        _isSavingPlaybackPosition = true;
        try
        {
            await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, _localAudioPlayer.PositionMilliseconds);
            await _viewModel.RecordPlaybackHistoryAsync(_playingAudiobookId, _localAudioPlayer.PositionMilliseconds, _localAudioPlayer.DurationMilliseconds);
        }
        catch (Exception) { /* Checkpoint failure must not interrupt playback. */ }
        finally { _isSavingPlaybackPosition = false; }
    }

    private async void ReloadClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.ReloadAsync();

    private async void SyncLibraryClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.IsTelegramSourceSelected) await _viewModel.ScanTelegramAsync();
        else if (_viewModel.IsTorrentSourceSelected) await _viewModel.SyncTorrentsAsync();
        else await SyncLibraryAndUpdateAccountAsync();
    }

    private async void ChooseTelegramChatsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.OpenTelegramChatPickerAsync();
    private void CloseTelegramChatsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseTelegramChatPicker();
    private async void ScanTelegramClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ScanTelegramAsync();
    private async void TelegramChatToggleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TelegramChatItem item }) await _viewModel.ToggleTelegramChatAsync(item);
    }

    internal async Task SyncLibraryAndUpdateAccountAsync()
    {
        await _viewModel.SyncLibraryAsync();
        await AuditWidevineOfflineLibraryAsync(CancellationToken.None);
        UpdateAudibleAccountSummary();
    }

    /// <summary>
    /// Reconciles local "offline available" labels with the saved Audible
    /// Widevine key-set and the title-scoped encrypted DASH cache. A missing
    /// account identity or transient audit failure never clears catalogue state.
    /// </summary>
    private async Task AuditWidevineOfflineLibraryAsync(CancellationToken cancellationToken)
    {
        if (PlatformWidevinePlaybackCoordinatorFactory is null)
            return;

        var candidates = _viewModel.AudibleBooks
            .Where(book => book.IsWidevineOfflineAvailable
                && AudiobookIds.IsAudible(book.Id))
            .ToArray();
        if (candidates.Length == 0)
            return;

        try
        {
            var coordinator = await PlatformWidevinePlaybackCoordinatorFactory(cancellationToken);
            if (coordinator is null)
                return;

            var unavailableCount = 0;
            foreach (var book in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var asin = book.Id[AudiobookIds.AudiblePrefix.Length..];
                var hasLicense = await coordinator.HasOfflineLicenseAsync(asin, cancellationToken);
                var hasCompleteMedia = hasLicense
                    && await coordinator.HasOfflineMediaAsync(asin, cancellationToken);

                if (hasCompleteMedia)
                    continue;

                await _viewModel.MarkWidevineOfflineRemovedAsync(book.Id, cancellationToken);
                unavailableCount++;
            }

            if (unavailableCount > 0)
            {
                _viewModel.ReportAudioStatus(
                    $"{unavailableCount} Audible offline title(s) need to be downloaded again. Open a title and tap Download offline to restore it.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The integrity check is best-effort; a transient storage/DRM failure
            // must not interrupt login, catalogue sync or ordinary playback.
            _viewModel.ReportAudioStatus(
                "Could not verify every Audible offline copy. Their status will be checked again when you open a title.");
        }
    }

    private void UpdateAudibleAccountSummary()
    {
        var accountViewModel = PlatformSignInViewModelFactory?.Invoke();
        if (accountViewModel is null) return;

        if (!accountViewModel.HasConnectedAccount)
        {
            accountViewModel.UpdateLibrarySummary(0, null, "Connect an Audible account to sync its library.");
            return;
        }

        if (_viewModel.LastSuccessfulSync is null)
        {
            accountViewModel.UpdateLibrarySummary(
                0, null, "Account connected. Sync your Audible library to load its titles.");
            return;
        }

        var status = string.IsNullOrWhiteSpace(_viewModel.SyncStatus)
            ? "Your previously synced library is saved. Sync to refresh it."
            : _viewModel.SyncStatus;
        accountViewModel.UpdateLibrarySummary(_viewModel.AudibleBooks.Count, _viewModel.LastSuccessfulSync, status);
    }

    private async void AudibleBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Audiobook book }) return;
        _viewModel.OpenBookDetails(book.Id);
        if (AudiobookIds.IsAudible(book.Id))
            await _viewModel.LoadProviderBookDetailsAsync(book.Id);
    }

    private void ToggleLibrarySearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.ToggleLibrarySearch();
        if (_viewModel.IsLibrarySearchOpen && this.FindControl<TextBox>("LibrarySearchBox") is { } box)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => box.Focus());
    }

    private void UniversalSearchOpenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.OpenUniversalSearchPage();
        UpdateUniversalSearchFilterButtons("All");
        Avalonia.Threading.Dispatcher.UIThread.Post(() => this.FindControl<TextBox>("UniversalSearchBox")?.Focus());
    }

    private void UniversalSearchClearClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.UniversalSearchQuery = string.Empty;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => this.FindControl<TextBox>("UniversalSearchBox")?.Focus());
    }

    private void UniversalSearchFilterClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string source }) return;
        _viewModel.SetUniversalSearchSourceFilter(source);
        UpdateUniversalSearchFilterButtons(source);
    }

    private void UpdateUniversalSearchFilterButtons(string selected)
    {
        var filters = new[]
        {
            ("UniversalFilterAllButton", "All"),
            ("UniversalFilterAudibleButton", "Audible"),
            ("UniversalFilterAudiobookBayButton", "Audiobook Bay"),
            ("UniversalFilterLibriVoxButton", "LibriVox"),
            ("UniversalFilterTelegramButton", "Telegram"),
            ("UniversalFilterArchiveOrgButton", "Archive.org")
        };
        foreach (var (name, value) in filters)
        {
            var button = this.FindControl<Button>(name);
            if (button is null) continue;
            var active = string.Equals(value, selected, StringComparison.OrdinalIgnoreCase);
            button.Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(active ? ThemeMap.Map("#6036A5") : ThemeMap.Map("#0F0E18")));
            button.BorderBrush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(active ? ThemeMap.Map("#A68CFF") : ThemeMap.Map("#51436F")));
            button.Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(active ? ThemeMap.Map("#FFFFFF") : ThemeMap.Map("#E4E6F0")));
        }
    }

    private async void UniversalSearchResultOpenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: UniversalSearchResult result }) return;
        await OpenUniversalSearchResultAsync(result);
    }

    private async void UniversalSearchResultCardTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual source &&
            Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Button>(source, true) is not null)
            return;
        if (sender is Border { DataContext: UniversalSearchResult result })
            await OpenUniversalSearchResultAsync(result);
    }

    private async Task OpenUniversalSearchResultAsync(UniversalSearchResult result)
    {
        try
        {
            switch (result.Source)
            {
                case "Audible" when result.ProviderPayload is AudibleSearchItem audible:
                    await _viewModel.AddAudibleResultAsync(audible);
                    break;
                case "Telegram" when result.ProviderPayload is TelegramSearchHit hit:
                    await _viewModel.OpenTelegramFileHitAsync(new TelegramFileHitRow(hit));
                    break;
                case "Archive.org":
                    await OpenUniversalArchiveOrgResultAsync(result);
                    break;
                case "Audiobook Bay" when result.ProviderPayload is AudiobookBayBook audiobookBay:
                    await _viewModel.OpenAudiobookBayDetailsAsync(audiobookBay);
                    break;
                case "LibriVox" when result.ProviderPayload is LibriVoxBook libriVox:
                    await _viewModel.OpenLibriVoxDetailsAsync(libriVox);
                    break;
                default:
                    _viewModel.ReportAudioStatus("This search result cannot be opened because its source details are unavailable.");
                    break;
            }
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Could not open this audiobook source: " + exception.Message);
        }
    }

    private void FreeLibraryAudibleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenAudibleAddPage();

    private void LibrarySourceAudibleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SelectLibrarySourceAtTop(0);
    private void LibrarySourceTelegramClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SelectLibrarySourceAtTop(1);
    private void LibrarySourceTorrentClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SelectLibrarySourceAtTop(2);
    private async void AudiobookBayConnectClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ConnectAudiobookBayAsync();
    private async void AudiobookBaySyncClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.SyncAudiobookBayAsync();
    private void AudiobookBayShowSignInClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ShowAudiobookBaySignInForm();
    private async void AudiobookBayDisconnectClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.DisconnectAudiobookBayAsync();
    private async void AudiobookBaySearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await _viewModel.SearchAudiobookBayAsync();
        ResetVisibleScrollToTop();
    }
    private async void AudiobookBaySearchBoxKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter) return;
        e.Handled = true;
        await _viewModel.SearchAudiobookBayAsync();
        ResetVisibleScrollToTop();
    }
    private async void AudiobookBaySearchClearClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.AudiobookBaySearchText = string.Empty;
        await _viewModel.OpenAudiobookBayLatestPageAsync();
        ResetVisibleScrollToTop();
    }
    private void HomeListViewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetHomeGridView(false);
    private void HomeGridViewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetHomeGridView(true);
    private void AudiobookBayListViewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetAudiobookBayGridView(false);
    private void AudiobookBayGridViewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetAudiobookBayGridView(true);
    private async void AudiobookBayLoadMoreClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.LoadMoreAudiobookBayAsync();
    private void AudiobookBayOpenSearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.OpenAudiobookBaySearchPage();
        ResetVisibleScrollToTop();
    }
    private async void AudiobookBayOpenLatestClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await _viewModel.OpenAudiobookBayLatestPageAsync();
        ResetVisibleScrollToTop();
    }
    private async void AudiobookBayResultDetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AudiobookBayBook result })
            await _viewModel.OpenAudiobookBayDetailsAsync(result);
    }

    private async void AudiobookBayResultAddClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AudiobookBayBook result } || result.IsAdding) return;
        if (!result.IsAdded)
        {
            await _viewModel.AddAudiobookBayResultAsync(result);
            return;
        }

        var book = await _viewModel.GetAudiobookBayAddedBookAsync(result);
        if (book is null)
        {
            book = await _viewModel.AddAudiobookBayResultAsync(result);
            if (book is null) return;
        }
        await DownloadAudiobookBayBookAsync(book);
    }

    private void AudiobookBayDetailEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.BeginAudiobookBayDetailsEdit();

    private void AudiobookBayDetailSaveEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SaveAudiobookBayDetailsEdit();

    private void AudiobookBayDetailCancelEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CancelAudiobookBayDetailsEdit();

    private async void AudiobookBayDetailActionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.SelectedAudiobookBayBook is not { } result || result.IsAdding) return;
        if (!result.IsAdded)
        {
            await _viewModel.AddAudiobookBayResultAsync(result);
            return;
        }

        var book = await _viewModel.GetAudiobookBayAddedBookAsync(result);
        if (book is null)
        {
            book = await _viewModel.AddAudiobookBayResultAsync(result);
            if (book is null) return;
        }
        await DownloadAudiobookBayBookAsync(book);
    }

    private async Task DownloadAudiobookBayBookAsync(Audiobook book)
    {
        if (_downloadQueue is null)
        {
            _viewModel.ReportAudioStatus("The download queue is not available in this build.");
            return;
        }
        if (!string.IsNullOrWhiteSpace(book.AudioFilePath))
        {
            _viewModel.ReportAudioStatus("This audiobook is already downloaded. Open it from the library to play.");
            return;
        }

        await _viewModel.EnqueueSourceDownloadAsync(book);
        await _viewModel.RefreshDownloadQueueAsync();
        await StartPendingDownloadsAsync(book.Id);
        var refreshed = await _viewModel.RefreshAudiobookStateAsync(book.Id) ?? book;
        var item = (await _downloadQueue.GetItemsAsync()).FirstOrDefault(x => x.AudiobookId == book.Id);
        _viewModel.ReportAudioStatus(item?.Status switch
        {
            DownloadStatus.Completed when !string.IsNullOrWhiteSpace(refreshed.AudioFilePath) => "Download finished. Tap Play to listen.",
            DownloadStatus.Failed => item.ErrorMessage ?? "The Audiobook Bay torrent download failed. Try again.",
            DownloadStatus.Downloading => "The download is running. See Settings → Downloads for progress.",
            DownloadStatus.Queued => "Audiobook Bay download queued.",
            _ => "Audiobook Bay download request submitted."
        });
    }

    private async void AddTorrentMagnetClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.AddTorrentMagnetAsync();

    private async void AddTorrentFileClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add .torrent files",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Torrent files") { Patterns = ["*.torrent"], MimeTypes = ["application/x-bittorrent"] }]
        });
        if (files.Count == 0) return;
        var added = 0;
        string? lastMessage = null;
        foreach (var file in files)
        {
            var temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".torrent");
            try
            {
                await using (var input = await file.OpenReadAsync())
                await using (var output = File.Create(temp))
                    await input.CopyToAsync(output);
                await _viewModel.AddTorrentFileAsync(temp);
                lastMessage = _viewModel.TorrentStatus;
                added++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastMessage = "Could not read " + file.Name + ": " + ex.Message;
            }
            finally { try { File.Delete(temp); } catch (IOException) { } }
        }
        if (files.Count > 1)
            _viewModel.ReportTorrentStatus($"Processed {files.Count} torrent files. {lastMessage}");
    }

    // ---- Library ⋮ pages ----
    private void OpenLibraryMenuClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenLibraryMenu();
    private void FreeLibraryTelegramClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenFreeLibraryTelegram();
    private void FreeLibraryAudiobookBayClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenFreeLibraryAudiobookBay();
    private void FreeLibraryLibriVoxClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenFreeLibraryLibriVox();
    private void FreeLibraryTorrentClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenFreeLibraryTorrent();
    private async void LibriVoxSearchBoxKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter) return;
        e.Handled = true;
        await _viewModel.SearchLibriVoxAsync();
        ResetVisibleScrollToTop();
    }

    private async void LibriVoxSearchClearClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await _viewModel.LoadLatestLibriVoxAsync();
        ResetVisibleScrollToTop();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => this.FindControl<TextBox>("LibriVoxSearchBox")?.Focus());
    }

    private void LibriVoxListViewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetLibriVoxGridView(false);

    private void LibriVoxGridViewClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetLibriVoxGridView(true);

    private async void LibriVoxResultOpenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LibriVoxBook book }) return;
        await _viewModel.OpenLibriVoxDetailsAsync(book);
    }

    private async void LibriVoxResultAddClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LibriVoxBook book }) return;
        await _viewModel.SaveLibriVoxBookToLibraryAsync(book);
    }

    private async void LibriVoxListenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var book = _viewModel.SelectedLibriVoxBook;
        if (book is null) return;
        var listenUrl = book.Sections.FirstOrDefault(section => IsSafeExternalUrl(section.ListenUrl))?.ListenUrl;
        await OpenLibriVoxExternalUrlAsync(listenUrl ?? book.CatalogueUrl);
    }

    private async void LibriVoxDownloadClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibriVoxBook is { } book)
            await _viewModel.AddLibriVoxBookAsync(book);
    }

    private async void LibriVoxSaveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.SelectedLibriVoxBook is { } book)
            await _viewModel.SaveLibriVoxBookToLibraryAsync(book);
    }

    private async void LibriVoxChapterListenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: LibriVoxSection section })
            await OpenLibriVoxExternalUrlAsync(section.ListenUrl);
    }

    private async void LibriVoxChapterMoreClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: LibriVoxSection section })
            await OpenLibriVoxExternalUrlAsync(section.ListenUrl);
    }

    private async void LibriVoxShareClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var url = _viewModel.SelectedLibriVoxBook?.CatalogueUrl;
        if (!IsSafeExternalUrl(url)) return;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.Clipboard is not null)
            {
                await topLevel.Clipboard.SetTextAsync(url!);
                _viewModel.ReportAudioStatus("LibriVox link copied.");
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("LibriVox share failed: " + exception.GetType().Name);
        }
    }

    private async void LibriVoxOpenArchiveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await OpenLibriVoxExternalUrlAsync(_viewModel.SelectedLibriVoxBook?.ArchiveUrl);

    private async void LibriVoxOpenTextClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await OpenLibriVoxExternalUrlAsync(_viewModel.SelectedLibriVoxBook?.TextSourceUrl);

    private async void LibriVoxOpenWikipediaClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await OpenLibriVoxExternalUrlAsync(_viewModel.SelectedLibriVoxBook?.WikipediaUrl);

    private async void LibriVoxOpenSourceClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await OpenLibriVoxExternalUrlAsync(_viewModel.SelectedLibriVoxBook?.CatalogueUrl);
    }

    private static bool IsSafeExternalUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private async Task OpenLibriVoxExternalUrlAsync(string? value)
    {
        if (!IsSafeExternalUrl(value)) return;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is not null && Uri.TryCreate(value, UriKind.Absolute, out var uri))
                await topLevel.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception exception)
        {
            _viewModel.ReportAudioStatus("Could not open the LibriVox chapter link: " + exception.Message);
        }
    }


    private void PodcastEpisodesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book }) _viewModel.OpenPodcastEpisodesPage(book);
    }

    private async void PodcastEpisodeDownloadClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PodcastEpisodeRow row }) return;
        var card = await _viewModel.EnsureEpisodeCardAsync(row);
        await DownloadOrPlayAudibleBookAsync(card);
    }

    private async void PodcastDownloadAllClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        foreach (var row in _viewModel.PodcastEpisodes.ToList())
        {
            var card = await _viewModel.EnsureEpisodeCardAsync(row);
            if (!string.IsNullOrWhiteSpace(card.AudioFilePath)
                || !string.IsNullOrWhiteSpace(card.ProtectedAudioFileName)
                || card.IsWidevineOfflineAvailable)
                continue;
            // Episode ASINs use the same authenticated Audible content-licence
            // request as other Audible titles. No entitlement or DRM check is bypassed.
            await DownloadOrPlayAudibleBookAsync(card);
        }
    }

    // ---- Telegram full screen: gestures and actions ----
    private Avalonia.Point _tgPressPoint;
    private object? _tgPressTarget;
    private Control? _tgPressTagged;
    private bool _tgLongFired;
    private DispatcherTimer? _tgLongTimer;
    private DateTime _tgIgnoreOlderUntil;

    private static T? DataOf<T>(object? source) where T : class
    {
        for (var v = source as Avalonia.Visual; v is not null; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
            if (v is Avalonia.StyledElement { DataContext: T t }) return t;
        return null;
    }
    private static Control? TaggedAncestor(object? source, string tag)
    {
        for (var v = source as Avalonia.Visual; v is not null; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
            if (v is Control { Tag: string s } c && s == tag) return c;
        return null;
    }

    private void TgChatListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // The list is navigational, not a selectable checklist. Clear the transient
        // ListBox selection immediately so the Telegram row styling remains unchanged.
        if (sender is ListBox list && list.SelectedIndex >= 0)
            list.SelectedIndex = -1;
    }

    private void AttachTelegramGestures()
    {
        _viewModel.SaveTelegramFileFunc = SaveTelegramFileToSelectedFolderAsync;
        if (this.FindControl<Grid>("TgListContent") is { } list)
        {
            list.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (_, e) =>
            {
                _tgPressPoint = e.GetPosition(null);
                _tgPressTarget = (object?)DataOf<TelegramChatItem>(e.Source) ?? TaggedAncestor(e.Source, "tg-archive");
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            list.AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, async (_, e) =>
            {
                var target = _tgPressTarget; _tgPressTarget = null;
                if (target is null) return;
                var d = e.GetPosition(null) - _tgPressPoint;
                if (target is TelegramChatItem chat)
                {
                    if (Math.Abs(d.X) > 80 && Math.Abs(d.Y) < 50) await _viewModel.ArchiveTgChatAsync(chat);
                    else if (Math.Abs(d.X) < 14 && Math.Abs(d.Y) < 14) await _viewModel.OpenTelegramChannelAsync(chat);
                }
                else if (Math.Abs(d.X) < 14 && Math.Abs(d.Y) < 14) _viewModel.OpenTgArchive();
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        }
        if (this.FindControl<ScrollViewer>("TgChatScroll") is { } chatScroll)
        {
            chatScroll.AddHandler(Avalonia.Input.InputElement.PointerPressedEvent, (_, e) =>
            {
                _tgPressPoint = e.GetPosition(null);
                _tgLongFired = false;
                _tgLongTimer?.Stop();
                var row = DataOf<TelegramMessageRow>(e.Source);
                _tgPressTarget = row;
                if (row is null) return;
                _tgLongTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
                _tgLongTimer.Tick += (_, _) =>
                {
                    _tgLongTimer?.Stop();
                    if (_tgPressTarget is TelegramMessageRow r && !r.IsSelected) { _tgLongFired = true; _viewModel.ToggleTgSelect(r); }
                    else if (_tgPressTarget is TelegramMessageRow) _tgLongFired = true;
                };
                _tgLongTimer.Start();
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            chatScroll.AddHandler(Avalonia.Input.InputElement.PointerMovedEvent, (_, e) =>
            {
                if (_tgLongTimer is { IsEnabled: true } && (e.GetPosition(null) - _tgPressPoint) is var d && (Math.Abs(d.X) > 10 || Math.Abs(d.Y) > 10))
                    _tgLongTimer.Stop();
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            chatScroll.AddHandler(Avalonia.Input.InputElement.PointerCaptureLostEvent, (_, _) => { _tgLongTimer?.Stop(); _tgPressTarget = null; },
                Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            chatScroll.AddHandler(Avalonia.Input.InputElement.PointerReleasedEvent, (_, e) =>
            {
                _tgLongTimer?.Stop();
                var row = _tgPressTarget as TelegramMessageRow; _tgPressTarget = null;
                if (row is null || _tgLongFired) return;
                var d = e.GetPosition(null) - _tgPressPoint;
                if (Math.Abs(d.X) < 12 && Math.Abs(d.Y) < 12 && _viewModel.IsTgSelecting) _viewModel.ToggleTgSelect(row);
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);

            var toBottom = this.FindControl<Button>("TgToBottomButton");
            var lastChatOffset = 0d;
            var wasNearBottom = true;
            chatScroll.ScrollChanged += async (_, _) =>
            {
                // Scrolling is never a tap or a long press: drop the pending press so a swipe cannot select or toggle messages.
                if (Math.Abs(chatScroll.Offset.Y - lastChatOffset) > 2)
                {
                    _tgLongTimer?.Stop();
                    _tgPressTarget = null;
                }
                lastChatOffset = chatScroll.Offset.Y;
                var fromBottom = chatScroll.Extent.Height - (chatScroll.Offset.Y + chatScroll.Viewport.Height);
                wasNearBottom = fromBottom <= 140;
                if (toBottom is not null) toBottom.IsVisible = fromBottom > 500;
                if (chatScroll.Offset.Y < 500 && DateTime.UtcNow > _tgIgnoreOlderUntil && _viewModel.HasMoreOlderMessages)
                {
                    var oldExtent = chatScroll.Extent.Height;
                    if (await _viewModel.LoadOlderTelegramAsync() > 0)
                    {
                        // Let Avalonia perform the pending measure/arrange pass naturally.
                        // Restore the anchor using the current offset so scrolling during
                        // the network request is not overwritten by a stale offset.
                        Dispatcher.UIThread.Post(() =>
                        {
                            var addedHeight = Math.Max(0, chatScroll.Extent.Height - oldExtent);
                            chatScroll.Offset = new Avalonia.Vector(0, chatScroll.Offset.Y + addedHeight);
                        }, DispatcherPriority.Background);
                    }
                }
            };
            _viewModel.TgScrollToBottomRequested += () =>
            {
                _tgIgnoreOlderUntil = DateTime.UtcNow.AddMilliseconds(900);
                Dispatcher.UIThread.Post(() => chatScroll.ScrollToEnd(), DispatcherPriority.Background);
                DispatcherTimer.RunOnce(() => chatScroll.ScrollToEnd(), TimeSpan.FromMilliseconds(150));
                DispatcherTimer.RunOnce(() => chatScroll.ScrollToEnd(), TimeSpan.FromMilliseconds(500));
            };
            _viewModel.TgIncomingMessageAppended += () =>
            {
                if (!wasNearBottom) return;
                _tgIgnoreOlderUntil = DateTime.UtcNow.AddMilliseconds(500);
                Dispatcher.UIThread.Post(() => chatScroll.ScrollToEnd(), DispatcherPriority.Background);
                DispatcherTimer.RunOnce(() => chatScroll.ScrollToEnd(), TimeSpan.FromMilliseconds(150));
            };
        }
    }

    private void TgSearchToggleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.IsTgSearchOpen = !_viewModel.IsTgSearchOpen;
    private void TgBackClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.TryNavigateBack();
    private void TgCancelSelectionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ClearTgSelection();
    private void TgReplyClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.StartTgReply();
    private void TgReplyCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ClearTgReply();
    private void TgForwardClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.StartTgForward();
    private async void TgDownloadPauseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { await Task.Yield(); if (sender is Button { DataContext: TelegramDownloadRow r }) _viewModel.PauseTelegramDownload(r); }
    private async void TgDownloadResumeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { await Task.Yield(); if (sender is Button { DataContext: TelegramDownloadRow r }) _viewModel.ResumeTelegramDownload(r); }
    private async void TgDownloadRemoveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { await Task.Yield(); if (sender is Button { DataContext: TelegramDownloadRow r }) _viewModel.AskRemoveTelegramDownload(r); }

    /// <summary>Copies a finished chat download into the folder chosen for audiobooks, inside a "Telegram" sub-folder.</summary>
    private async Task<string?> SaveTelegramFileToSelectedFolderAsync(string tempPath, string fileName, string mime)
    {
        var bookmark = _viewModel.CurrentDownloadSettings.DirectoryBookmark;
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (string.IsNullOrWhiteSpace(bookmark) || provider is null) return null;
        try
        {
            using var root = await provider.OpenFolderBookmarkAsync(bookmark);
            if (root is null) return null;
            using var folder = await root.GetFolderAsync("Telegram") ?? await root.CreateFolderAsync("Telegram");
            if (folder is null) return null;
            var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
            var ext = System.IO.Path.GetExtension(fileName);
            foreach (var c in System.IO.Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
            if (stem.Length == 0) stem = "telegram-file";
            var target = stem + ext;
            for (var n = 1; n < 200 && await folder.GetFileAsync(target) is { } existing; n++) { existing.Dispose(); target = $"{stem} ({n}){ext}"; }
            using var file = await folder.CreateFileAsync(target);
            if (file is null) return null;
            await using (var input = new System.IO.FileStream(tempPath, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, 1024 * 1024, true))
            await using (var output = await file.OpenWriteAsync())
            {
                await input.CopyToAsync(output, 1024 * 1024);
                await output.FlushAsync();
            }
            return file.Path.AbsoluteUri;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Saving Telegram file to the chosen folder failed: " + ex.GetType().Name);
            return null;
        }
    }

    private void TgDeleteClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.AskTgDelete();
    private void TgDeleteCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CancelTgDelete();
    private async void TgDeleteConfirmClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ConfirmTgDeleteAsync();
    private void TgUploadPauseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { DataContext: TelegramUploadRow r }) _viewModel.PauseTelegramUpload(r); }
    private void TgUploadResumeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { DataContext: TelegramUploadRow r }) _viewModel.ResumeTelegramUpload(r); }
    private void TgUploadRemoveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { DataContext: TelegramUploadRow r }) r.IsConfirmingRemove = true; }
    private void TgUpRemoveCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { DataContext: TelegramUploadRow r }) r.IsConfirmingRemove = false; }
    private async void TgUpRemoveConfirmClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { await Task.Yield(); if (sender is Button { DataContext: TelegramUploadRow r }) _viewModel.RemoveTelegramUpload(r); }
    private void TgDownloadSelectedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.DownloadSelectedTelegramFiles();
    private void TgDeletePopupCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CancelPendingTelegramDelete();
    private void TgDeletePopupConfirmClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ConfirmPendingTelegramDelete();
    private void TgDlRemoveCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { DataContext: TelegramDownloadRow r }) _viewModel.CancelRemoveTelegramDownload(r); }
    private void TgDlRemoveConfirmClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (sender is Button { DataContext: TelegramDownloadRow r }) _viewModel.ConfirmRemoveTelegramDownload(r); }
    private void TgDownloadRowTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual v && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Button>(v, true) is not null) return;
        if (sender is Border { DataContext: TelegramDownloadRow { IsDone: true, SavedUri: { } uri } r })
            PlatformOpenFileAction?.Invoke(uri, string.IsNullOrWhiteSpace(r.File.MimeType) ? "*/*" : r.File.MimeType);
    }
    private void FocusTelegramComposer(string controlName)
    {
        if (this.FindControl<TextBox>(controlName) is not { } editor) return;
        editor.Focus();
        editor.CaretIndex = editor.Text?.Length ?? 0;
    }

    private void TgComposeExpandClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.IsTgComposeExpanded = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => FocusTelegramComposer("TgComposeFullBox"));
    }
    private void TgComposeCollapseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.IsTgComposeExpanded = false;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => FocusTelegramComposer("TgComposeBox"));
    }
    private async void TgComposeExpandedSendClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.IsTgComposeExpanded = false;
        await _viewModel.SendTelegramTextAsync();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => FocusTelegramComposer("TgComposeBox"));
    }
    private async void TgAttachClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Send files", AllowMultiple = true });
        if (files.Count == 0) return;
        var temps = new List<string>();
        foreach (var file in files)
        {
            var dir = Path.Combine(Path.GetTempPath(), "vorath-send-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, string.IsNullOrWhiteSpace(file.Name) ? "file" : file.Name);
            await using (var input = await file.OpenReadAsync())
            await using (var output = File.Create(temp))
                await input.CopyToAsync(output);
            temps.Add(temp);
        }
        await _viewModel.SendTelegramFilesAsync(temps, deleteAfter: true);
    }
    private async void TgCopyClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var text = _viewModel.TgSelectedText();
        if (text.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        _viewModel.ClearTgSelection();
    }
    private async void TgForwardTargetClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TelegramChatItem chat }) await _viewModel.ForwardTgToAsync(chat);
    }
    private void TgToBottomClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => this.FindControl<ScrollViewer>("TgChatScroll")?.ScrollToEnd();
    private void LibraryPageBackClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseLibraryPage();
    private async void TelegramChannelOpenClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TelegramChatItem chat }) await _viewModel.OpenTelegramChannelAsync(chat);
    }
    private async void TelegramFileHitClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TelegramFileHitRow hit }) await _viewModel.OpenTelegramFileHitAsync(hit);
    }
    private async void TelegramSendTextClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.SendTelegramTextAsync();
    private void TelegramSelectAllClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.SelectAllTgMessages();
    private async void TelegramAddAsOneClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.AddTelegramFilesAsync(true);
    private async void TelegramAddEachClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.AddTelegramFilesAsync(false);
    private async void AudibleSearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.SearchAudibleAsync();
    private void AudibleSearchRowTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual source && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Button>(source, true) is not null) return;
        if (sender is Control { DataContext: AudibleSearchItem item }) item.IsExpanded = !item.IsExpanded;
    }
    private async void AudibleSearchAddClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AudibleSearchItem item }) await _viewModel.AddAudibleResultAsync(item);
    }
    private async void TelegramUploadFromMenuClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.BeginTelegramUploadAsync();
    private void TelegramUploadBackClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseTelegramUpload();
    private async void TelegramUploadTargetClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TelegramChatItem chat }) await _viewModel.UploadToTelegramAsync(chat);
    }

    private void ToggleTelegramLoginClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (this.FindControl<StackPanel>("TelegramLoginPanel") is { } panel)
            panel.IsVisible = !panel.IsVisible;
    }

    private void TelegramAccountDetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => OpenTelegramAccountDetailsPage();

    private void OpenTelegramAccountDetailsPage()
    {
        ShowAccountDetailPage(audible: false);
        _ = _viewModel.LoadTelegramAccountDetailsAsync();
    }

    private void OpenAudibleAccountDetailsPage()
        => ShowAccountDetailPage(audible: true);

    private void ShowAccountDetailPage(bool audible)
    {
        if (this.FindControl<StackPanel>("AccountContentPanel") is not { } overview
            || this.FindControl<StackPanel>("AccountDetailHost") is not { } detailHost)
            return;

        _isAccountDetailPageOpen = true;
        overview.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        detailHost.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, true);

        if (this.FindControl<StackPanel>("TelegramAccountDetailPage") is { } telegramPage)
            telegramPage.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, !audible);
        if (this.FindControl<ContentControl>("AudibleAccountDetailContent") is { } audiblePage)
            audiblePage.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, audible);
        if (this.FindControl<Border>("MiniPlayerBar") is { } miniPlayer)
            miniPlayer.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        if (this.FindControl<Border>("MainNavigationBar") is { } navigation)
            navigation.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        if (this.FindControl<ScrollViewer>("MainScrollViewer") is { } scrollViewer)
            scrollViewer.Offset = new Vector(0, 0);
    }

    private void CloseAccountDetailPage()
    {
        if (!_isAccountDetailPageOpen) return;
        _isAccountDetailPageOpen = false;

        if (this.FindControl<StackPanel>("AccountContentPanel") is { } overview)
            overview.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, true);
        if (this.FindControl<StackPanel>("AccountDetailHost") is { } detailHost)
            detailHost.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        if (this.FindControl<StackPanel>("TelegramAccountDetailPage") is { } telegramPage)
            telegramPage.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        if (this.FindControl<ContentControl>("AudibleAccountDetailContent") is { } audiblePage)
            audiblePage.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        if (this.FindControl<Border>("MiniPlayerBar") is { } miniPlayer)
            miniPlayer.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, _viewModel.HasMiniPlayer);
        if (this.FindControl<Border>("MainNavigationBar") is { } navigation)
            navigation.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, true);
        if (this.FindControl<ScrollViewer>("MainScrollViewer") is { } scrollViewer)
            scrollViewer.Offset = new Vector(0, 0);
    }

    private void CloseAccountDetailPageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => CloseAccountDetailPage();

    private async Task<bool> LaunchTelegramUriAsync(string uriText)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null || !Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
                return false;
            return await topLevel.Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Telegram external launch failed: " + ex.GetType().Name);
            return false;
        }
    }

    private async void OpenTelegramAppClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (await LaunchTelegramUriAsync("tg://")) return;
        if (await LaunchTelegramUriAsync("https://telegram.org/apps")) return;
        _viewModel.ReportAudioStatus("Could not open Telegram. Check that Telegram is installed.");
    }

    private async void OpenTelegramSavedMessagesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await _viewModel.LoadTelegramAccountDetailsAsync();
        var userId = _viewModel.TelegramAccountUserId;
        if (userId <= 0)
        {
            _viewModel.ReportAudioStatus("Telegram did not provide the signed-in account ID. Reopen this page and try again.");
            return;
        }

        // Telegram defines Saved Messages as the private chat with the current user (inputPeerSelf).
        // The deep link uses TDLib's own user ID; no account identifier is guessed or hard-coded.
        if (await LaunchTelegramUriAsync($"tg://openmessage?user_id={userId}")) return;
        if (await LaunchTelegramUriAsync("tg://")) return;
        _viewModel.ReportAudioStatus("Could not open Telegram Saved Messages. Check that Telegram is installed.");
    }

    private async Task CompleteTelegramLoginStepAsync(Task loginStep)
    {
        await loginStep;
        if (!_viewModel.IsTelegramSignedIn) return;
        if (this.FindControl<StackPanel>("TelegramLoginPanel") is { } panel)
            panel.SetCurrentValue(Avalonia.Visual.IsVisibleProperty, false);
        _ = _viewModel.LoadTelegramAccountDetailsAsync();
    }

    private async void TelegramSendCodeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await CompleteTelegramLoginStepAsync(_viewModel.TelegramStartLoginAsync());
    private async void TelegramVerifyCodeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await CompleteTelegramLoginStepAsync(_viewModel.TelegramSubmitCodeAsync());
    private async void TelegramResendCodeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.TelegramResendCodeAsync();
    private async void TelegramVerifyPasswordClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await CompleteTelegramLoginStepAsync(_viewModel.TelegramSubmitPasswordAsync());
    private async void TelegramDisconnectClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await _viewModel.TelegramSignOutAsync();
        if (!_viewModel.IsTelegramSignedIn) CloseAccountDetailPage();
    }
    private void TelegramCancelLoginClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.TelegramCancelLogin();
    private void ConnectTelegramClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.SelectTab(2);

    private async void DownloadAudibleBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book })
            await DownloadOrPlayAudibleBookAsync(book);
    }

    private async void DownloadAudibleBookFromDetailClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.DetailBook is { } book)
            await DownloadOrPlayAudibleBookAsync(book);
    }

    private async Task DownloadOrPlayAudibleBookAsync(Audiobook book)
    {
        if (book.Source is AudiobookSource.Telegram or AudiobookSource.Torrent or AudiobookSource.ArchiveOrg)
        {
            if (book.Source == AudiobookSource.ArchiveOrg && string.IsNullOrWhiteSpace(book.AudioFilePath) &&
                !string.IsNullOrWhiteSpace(book.StreamingAudioUri))
            {
                await PlayArchiveOrgAudiobookAsync(book);
                return;
            }
            await DownloadOrPlayTelegramBookAsync(book);
            return;
        }
        if (!AudiobookIds.IsAudible(book.Id))
            return;

        // Only genuinely unprotected local audio may enter the ordinary player.
        if (!string.IsNullOrWhiteSpace(book.AudioFilePath))
        {
            await PlayAudiobookAsync(book);
            return;
        }

        if (!string.IsNullOrWhiteSpace(book.ProtectedAudioFileName))
        {
            _viewModel.ReportAudioStatus(
                $"The protected Audible backup is already saved as {book.ProtectedAudioFileName}. It remains encrypted and will not be opened in VØRATH.");
            return;
        }

        // Use the authenticated Audible ADRM download queue. The result remains
        // protected (AAX/AAXC) when Audible grants protected media; this action
        // does not start Widevine playback or attempt to remove protection.
        await DownloadProtectedAudibleBackupAsync(book);
    }

    private async Task MarkWidevineOfflineDownloadCompletedAsync(string asin)
    {
        try
        {
            var audiobookId = AudiobookIds.AudiblePrefix + asin;
            await _viewModel.MarkWidevineOfflineAvailableAsync(audiobookId);
            await _viewModel.RefreshDownloadQueueAsync();
            await _viewModel.RefreshAudiobookStateAsync(audiobookId);
            _viewModel.ReportAudioStatus(
                "Audible's protected offline copy is cached. Protected Audible playback is currently disabled in VØRATH.");
        }
        catch (Exception ex)
        {
            var message = string.IsNullOrWhiteSpace(ex.Message)
                ? "the protected offline state could not be refreshed"
                : ex.Message;
            if (message.Length > 300) message = message[..300];
            _viewModel.ReportAudioStatus(
                "The protected offline copy was reported complete, but its status could not be refreshed: " + message);
        }
    }

    private async Task DownloadOrPlayTelegramBookAsync(Audiobook book)
    {
        if (!string.IsNullOrWhiteSpace(book.AudioFilePath))
        {
            await PlayAudiobookAsync(book);
            return;
        }
        if (_downloadQueue is null)
        {
            _viewModel.ReportAudioStatus("The download queue is not available in this build.");
            return;
        }
        _viewModel.ReportAudioStatus(book.Source switch
        {
            AudiobookSource.Torrent => "Downloading the torrent…",
            AudiobookSource.ArchiveOrg => "Downloading from Archive.org…",
            _ => "Downloading from Telegram…"
        });
        await _viewModel.EnqueueSourceDownloadAsync(book);
        await _viewModel.RefreshDownloadQueueAsync();
        await StartPendingDownloadsAsync(book.Id);
        var refreshed = await _viewModel.RefreshAudiobookStateAsync(book.Id) ?? book;
        var item = (await _downloadQueue.GetItemsAsync()).FirstOrDefault(x => x.AudiobookId == book.Id);
        _viewModel.ReportAudioStatus(item?.Status switch
        {
            DownloadStatus.Completed when !string.IsNullOrWhiteSpace(refreshed.AudioFilePath) => "Download finished. Tap ▶ to play.",
            DownloadStatus.Failed => item.ErrorMessage ?? (book.Source == AudiobookSource.Torrent ? "The torrent download failed. Try again." : "The Telegram download failed. Try again."),
            DownloadStatus.Downloading => "The download is running. See Settings → Downloads for progress.",
            _ => "Download queued."
        });
    }

    private async Task DownloadProtectedAudibleBackupAsync(Audiobook book)
    {
        var asin = AudiobookIds.IsAudible(book.Id)
            ? book.Id[AudiobookIds.AudiblePrefix.Length..]
            : string.Empty;
        if (string.IsNullOrWhiteSpace(asin) || _downloadQueue is null)
        {
            _viewModel.ReportAudioStatus("The Audible protected download queue is not available in this build.");
            return;
        }

        _viewModel.ReportAudioStatus("Requesting an authorized Audible protected download and preparing the transfer…");

        // This is the authenticated Audible ADRM content-licence route. It saves
        // the provider-granted protected AAX/AAXC file; it never starts playback.
        await _viewModel.EnqueueAudibleDownloadAsync(book.Id, book.Title);
        await _viewModel.RefreshDownloadQueueAsync();
        if (!(await _downloadQueue.GetItemsAsync()).Any(item => item.AudiobookId == book.Id))
        {
            _viewModel.ReportAudioStatus("The Audible protected download could not be added to the persistent queue.");
            return;
        }

        await StartPendingDownloadsAsync();
        var refreshedBook = await _viewModel.RefreshAudiobookStateAsync(book.Id) ?? book;
        var completedItem = (await _downloadQueue.GetItemsAsync())
            .FirstOrDefault(item => item.AudiobookId == book.Id);
        switch (completedItem?.Status)
        {
            case DownloadStatus.Protected:
                _viewModel.ReportAudioStatus(
                    $"Download finished: protected backup {refreshedBook.ProtectedAudioFileName ?? "(.aax/.aaxc)"} was copied to {refreshedBook.ProtectedAudioFolderName ?? "the selected folder"}. It remains encrypted and is not playable in VØRATH.");
                _viewModel.ReportDownloadSettingsStatus(
                    "Protected backup saved. It remains encrypted and is not playable in VØRATH.");
                break;

            case DownloadStatus.Completed:
                _viewModel.ReportAudioStatus(
                    "Download finished: the audiobook was unlocked and saved as an ordinary M4B file you can play in VØRATH.");
                _viewModel.ReportDownloadSettingsStatus(
                    "Audiobook downloaded and ready to play.");
                break;

            case DownloadStatus.Failed:
                if (!string.IsNullOrWhiteSpace(refreshedBook.ProtectedAudioFileName))
                {
                    _viewModel.ReportAudioStatus(
                        $"This download attempt failed: {completedItem.ErrorMessage ?? "check the connection and retry"}. Your previously saved protected backup ({refreshedBook.ProtectedAudioFileName}) was not removed.");
                }
                else
                {
                    _viewModel.ReportAudioStatus(
                        completedItem.ErrorMessage ?? "Audible did not authorize this protected download. No completed file was published.");
                }
                _viewModel.ReportDownloadSettingsStatus("Protected download failed. No new completed file was reported.");
                break;

            case DownloadStatus.Downloading:
                _viewModel.ReportAudioStatus(
                    "Protected download is still running. Check Settings → Downloads for progress and Pause/Resume.");
                break;

            case DownloadStatus.Queued:
            case DownloadStatus.Paused:
                _viewModel.ReportAudioStatus(
                    "Protected download is queued or paused. Open Settings → Downloads to start or resume it.");
                break;

            default:
                _viewModel.ReportAudioStatus(
                    "No completed protected download was confirmed. Check Settings → Downloads for the current queue state.");
                break;
        }
    }




    private void ProbeWidevineClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.ProbeWidevine();

    private void ShowDetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book })
            _viewModel.SelectBook(book.Id);
    }

    private async void AddChapterClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.AddChapterAsync();

    private async void RemoveChapterClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: long startPositionMilliseconds })
            await _viewModel.RemoveChapterAsync(startPositionMilliseconds);
    }

    private void CloseDetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SelectBook(string.Empty);

    private void SortClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleSort();
    private void FilterClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CycleCatalogueFilter();

    private async void AddBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.AddBookAsync();

    private void EditBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book } && book.CanDelete)
            _viewModel.BeginEdit(book.Id);
    }

    private void CancelEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CancelEdit();

    private async void DeleteBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book } && book.CanDelete)
            await _viewModel.RemoveBookAsync(book.Id);
    }

    private void AddAccountClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.OpenAddAccountSheet();

    private void TelegramAddAccountClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.CloseAddAccountSheet();
        if (this.FindControl<StackPanel>("TelegramLoginPanel") is { } panel)
            panel.IsVisible = true;
    }

    private void CloseAddAccountSheetClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CloseAddAccountSheet();

    private void AudibleAddAccountClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.CloseAddAccountSheet();
        AudibleSignInClicked(sender, e);
    }

    private async void AudibleSignInClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await BeginAudibleSignInAsync();

    private async Task BeginAudibleSignInAsync()
    {
        try
        {
            if (PlatformSignInViewModelFactory is null)
            {
                _viewModel.ReportAudioStatus("Audible sign-in is unavailable in this build.");
                return;
            }
            var vm = PlatformSignInViewModelFactory();
            await vm.BeginSignInAsync();
            if (!vm.HasConnectedAccount)
                UpdateAudibleAccountSummary();
            else
            {
                // A fresh sign-in loads the library straight away; nothing else to tap.
                _viewModel.ReportSyncStatus("Signed in. Loading your Audible library…");
                await SyncLibraryAndUpdateAccountAsync();
                return;
            }
            // BeginSignInAsync owns the final status (including the provider error).
            // Reloading here would overwrite a useful failure message with generic
            // "sign-in required" state when the account is not yet connected.
            _viewModel.ReportSyncStatus(vm.ConnectionStatusLabel + ". " + vm.Status);
        }
        catch (Exception ex)
        {
            _viewModel.ReportSyncStatus($"Audible sign-in failed: {ex.Message}");
        }
    }

    private async Task DisconnectAudibleAccountAsync(AudibleSignInViewModel vm)
    {
        try
        {
            await vm.DisconnectAsync();
            if (!vm.HasConnectedAccount)
                await _viewModel.ClearAllWidevineOfflineFlagsAsync();
            await vm.LoadStatusAsync();
            UpdateAudibleAccountSummary();
            _viewModel.ReportAudioStatus(vm.Status);
        }
        catch (Exception ex)
        {
            _viewModel.ReportAudioStatus($"Audible disconnect failed ({ex.GetType().Name}).");
        }
    }

    private async void AudibleDisconnectClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (PlatformSignInViewModelFactory is null) return;
        await DisconnectAudibleAccountAsync(PlatformSignInViewModelFactory());
    }

    private void TogglePlaybackClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_localAudioPlayer?.IsPlaying == true)
            PauseAudioClicked(sender, e);
        else if (_playingAudiobookId is not null)
            ResumeAudioClicked(sender, e);
        else
            _viewModel.ReportAudioStatus("Choose an audiobook in Library and tap Play first.");
    }

    private async Task ValidateSavedDownloadFolderBookmarkAsync()
    {
        var bookmark = _viewModel.CurrentDownloadSettings.DirectoryBookmark;
        if (string.IsNullOrWhiteSpace(bookmark))
            return;

        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider is null)
        {
            _viewModel.ReportDownloadSettingsStatus("Folder access is unavailable in this environment. Choose a folder again on Android.");
            return;
        }

        try
        {
            using var folder = await storageProvider.OpenFolderBookmarkAsync(bookmark);
            _viewModel.ReportDownloadSettingsStatus(folder is null
                ? "The saved folder permission is no longer available. Choose the download folder again."
                : $"Download folder ready: {folder.Name}");
        }
        catch (Exception)
        {
            _viewModel.ReportDownloadSettingsStatus("The saved folder permission could not be restored. Choose the download folder again.");
        }
    }

    /// <summary>First launch only: ask once for the book folder, opening the picker in Downloads.</summary>
    private async Task OfferFirstRunDownloadFolderAsync()
    {
        try
        {
            if (_viewModel.HasSelectedDownloadDirectory) return;
            var marker = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "first_run_folder_prompted");
            if (System.IO.File.Exists(marker)) return;
            System.IO.File.WriteAllText(marker, "1");
            _viewModel.ReportDownloadSettingsStatus("Choose where VØRATH keeps your audiobooks (Downloads is suggested).");
            ChooseDownloadFolderClicked(null, new Avalonia.Interactivity.RoutedEventArgs());
        }
        catch (Exception) { /* optional convenience; Settings still has the folder button */ }
    }

    private async void ChooseDownloadFolderClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider is null || !storageProvider.CanPickFolder)
        {
            _viewModel.ReportDownloadSettingsStatus("Folder selection is not supported on this device.");
            return;
        }

        try
        {
            IStorageFolder? start = null;
            try { start = await storageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads); }
            catch (Exception) { /* picker simply opens at its default location */ }
            var folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose VØRATH download folder",
                AllowMultiple = false,
                SuggestedStartLocation = start
            });
            if (folders.Count == 0)
                return;

            var folder = folders[0];
            try
            {
                var bookmark = await folder.SaveBookmarkAsync();
                if (string.IsNullOrWhiteSpace(bookmark))
                {
                    _viewModel.ReportDownloadSettingsStatus("Android did not grant persistent access to that folder. Please choose another folder.");
                    return;
                }

                await _viewModel.SetDownloadDirectoryAsync(bookmark, folder.Name);
                _viewModel.ReportDownloadSettingsStatus($"Download folder saved: {folder.Name}");
                // Pick up the audiobooks that are already in this folder (known ones are skipped).
                try
                {
                    _viewModel.SetImportingAudio(true);
                    _viewModel.ReportAudioStatus("Checking the folder for audiobooks…");
                    var found = new List<IStorageItem>();
                    await CollectAudioFilesAsync(folder, found, 0);
                    await ImportStorageFilesAsync(found);
                }
                catch (Exception scanEx)
                {
                    _viewModel.SetImportingAudio(false);
                    DiagnosticLog.Write("folder auto-scan failed: " + scanEx.Message);
                }
            }
            finally
            {
                folder.Dispose();
            }

            await ValidateSavedDownloadFolderBookmarkAsync();
        }
        catch (OperationCanceledException)
        {
            // User cancelled the picker; keep the previously selected folder.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Download folder selection failed: {ex}");
            _viewModel.ReportDownloadSettingsStatus("Could not save that folder. Please choose it again.");
        }
    }

    private async void CycleDownloadFolderOrganizationClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            await _viewModel.CycleDownloadFolderOrganizationAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Download organization preference save failed: {ex}");
            _viewModel.ReportDownloadSettingsStatus("Could not save the file organization preference.");
        }
    }

    private async void ToggleSaveCoverImageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try { await _viewModel.ToggleSaveCoverImageAsync(); }
        catch (Exception)
        {
            _viewModel.ReportDownloadSettingsStatus("Could not save the cover picture preference.");
        }
    }

    private async void ToggleDeleteArchivesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try { await _viewModel.ToggleDeleteArchivesAfterImportAsync(); }
        catch (Exception)
        {
            _viewModel.ReportDownloadSettingsStatus("Could not save the archive preference.");
        }
    }

    private void DownloadedRowTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        // The Play button handles its own tap; anywhere else on the row opens the book's details.
        if (e.Source is Avalonia.Visual source && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Button>(source, true) is not null) return;
        if (sender is Control { DataContext: Audiobook book }) _viewModel.OpenBookDetails(book.Id);
    }

    private async void PlayDownloadedBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book })
            await PlayAudiobookAsync(book);
    }

    private async void CycleParallelDownloadsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try { await _viewModel.CycleParallelDownloadsAsync(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Parallel downloads preference save failed: {ex}");
            _viewModel.ReportDownloadSettingsStatus("Could not save the parallel downloads preference.");
        }
    }

    private async void CycleAudibleDownloadQualityClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            await _viewModel.CycleAudibleDownloadQualityAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Audible download quality preference save failed: {ex}");
            _viewModel.ReportDownloadSettingsStatus("Could not save the Audible download quality preference.");
        }
    }

    private async void ImportAudiobookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import audiobooks",
            AllowMultiple = true,
            FileTypeFilter = [AudioFileType]
        });
        await ImportStorageFilesAsync(files.Cast<IStorageItem>().ToList());
    }

    private async void ImportFolderClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a folder of audiobooks",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;
        _viewModel.SetImportingAudio(true);
        _viewModel.ReportAudioStatus("Looking for audiobooks in the folder…");
        try { await folders[0].SaveBookmarkAsync(); } catch (Exception) { /* access still works for this session */ }
        var found = new List<IStorageItem>();
        try { await CollectAudioFilesAsync(folders[0], found, 0); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Folder scan failed: {ex}");
        }
        await ImportStorageFilesAsync(found);
    }

    private async void ImportAsOneFilesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose the files of one audiobook",
            AllowMultiple = true,
            FileTypeFilter = [AudioFileType]
        });
        await ImportAsOneAsync(files.Cast<IStorageItem>().ToList(), null);
    }

    private async void ImportAsOneFolderClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the folder of one audiobook", AllowMultiple = false });
        if (folders.Count == 0) return;
        try { await folders[0].SaveBookmarkAsync(); } catch (Exception) { }
        var found = new List<IStorageItem>();
        try { await CollectAudioFilesAsync(folders[0], found, 0); } catch (Exception) { }
        await ImportAsOneAsync(found, folders[0].Name);
    }

    private async Task ImportAsOneAsync(List<IStorageItem> items, string? title)
    {
        var files = items.OfType<IStorageFile>().ToList();
        if (files.Count == 0) { _viewModel.ReportAudioStatus("No audio files were found."); return; }
        _viewModel.SetImportingAudio(true);
        try
        {
            var list = new List<(string, string, Func<Task<Stream>>)>();
            foreach (var f in files)
            {
                string? reference = null;
                try { var bookmark = await f.SaveBookmarkAsync(); if (AudioPath.IsReference(bookmark)) reference = bookmark; } catch (Exception) { }
                if (reference is null && f.Path is { IsAbsoluteUri: true } uri && string.Equals(uri.Scheme, "content", StringComparison.OrdinalIgnoreCase))
                    reference = uri.ToString();
                if (reference is null) { _viewModel.ReportAudioStatus($"Android gave no lasting reference for {f.Name}. Pick the parent folder instead."); return; }
                var file = f;
                list.Add((f.Name, reference, () => file.OpenReadAsync()));
            }
            await _viewModel.ImportFilesAsOneAudiobookAsync(list, title);
        }
        finally
        {
            try { await _viewModel.CleanUpLibraryAsync(); } catch (Exception) { }
            _viewModel.SetImportingAudio(false);
        }
    }

    private static async Task CollectAudioFilesAsync(IStorageFolder folder, List<IStorageItem> found, int depth)
    {
        await foreach (var item in folder.GetItemsAsync())
        {
            if (item is IStorageFolder sub)
            {
                if (depth < 4) await CollectAudioFilesAsync(sub, found, depth + 1);
            }
            else if (item is IStorageFile file && IsAudioFileName(file.Name))
                found.Add(file);
        }
    }

    private static bool IsAudioFileName(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".mp3" or ".m4a" or ".m4b" or ".aac" or ".flac" or ".ogg" or ".opus" or ".wav";
    }

    private async Task ImportStorageFilesAsync(List<IStorageItem> items)
    {
        var files = items.OfType<IStorageFile>().ToList();
        if (files.Count == 0)
        {
            _viewModel.SetImportingAudio(false);
            _viewModel.ReportAudioStatus("No audiobook files were found.");
            return;
        }

        _viewModel.SetImportingAudio(true);
        int added = 0, already = 0, failed = 0;
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                _viewModel.ReportAudioStatus(files.Count == 1
                    ? $"Importing {files[0].Name}…"
                    : $"Importing audiobook {i + 1} of {files.Count}: {files[i].Name}");
                // Keep access to the file where it is instead of copying it into the app.
                string? reference = null;
                try
                {
                    var bookmark = await files[i].SaveBookmarkAsync();
                    if (AudioPath.IsReference(bookmark)) reference = bookmark;
                }
                catch (Exception ex)
                {
                    // Files inside a chosen folder are covered by the folder's permission and
                    // cannot always be bookmarked one by one. That is fine.
                    DiagnosticLog.Write("file bookmark not taken: " + ex.Message);
                }
                // Metadata-only import must never fall back to copying the audiobook into app storage.
                // When a per-file bookmark is unavailable (for example, a child of a bookmarked
                // folder), use the provider's content:// URI. The folder permission remains the
                // durable grant for files selected from that folder.
                if (reference is null && files[i].Path is { IsAbsoluteUri: true } itemUri
                    && string.Equals(itemUri.Scheme, "content", StringComparison.OrdinalIgnoreCase))
                    reference = itemUri.ToString();

                if (reference is null)
                {
                    DiagnosticLog.Write("metadata-only import skipped: no durable content reference for " + files[i].Name);
                    failed++;
                    _viewModel.ReportAudioStatus($"Cannot import metadata for {files[i].Name}: Android did not provide a persistent file reference. Re-select the file or its parent folder.");
                    continue;
                }

                DiagnosticLog.Write("metadata-only import " + files[i].Name + " reference=" + reference);
                await using var stream = await files[i].OpenReadAsync();
                switch (await _viewModel.ImportAudiobookAsync(files[i].Name, stream, default, reference))
                {
                    case MainViewModel.ImportOutcome.Imported: added++; break;
                    case MainViewModel.ImportOutcome.Duplicate: already++; break;
                    default: failed++; break;
                }
            }
            if (files.Count > 1)
                _viewModel.ReportAudioStatus($"{added} new, {already} already in your library" + (failed > 0 ? $", {failed} failed." : "."));
        }
        finally
        {
            try { await _viewModel.CleanUpLibraryAsync(); } catch (Exception) { }
            _viewModel.SetImportingAudio(false);
        }
    }

    private async void ImportAudioClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Audiobook book }) return;
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose audiobook audio",
            AllowMultiple = false,
            FileTypeFilter = [AudioFileType]
        });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        await _viewModel.ImportAudioAsync(book.Id, files[0].Name, stream);
    }
    private async void ImportCoverArtClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Audiobook book }) return;
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose audiobook cover artwork",
            AllowMultiple = false,
            FileTypeFilter = [CoverImageFileType]
        });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        await _viewModel.ImportCoverArtAsync(book.Id, files[0].Name, stream);
    }


    public async void DownloadQueueActionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_downloadRunCts is not null)
        {
            await PauseDownloadQueueAsync();
            return;
        }

        await ResumeOrStartAsync();
    }

    private async Task ResumeOrStartAsync()
    {
        if (_downloadQueue is not null)
        {
            var items = await _downloadQueue.GetItemsAsync();
            if (!items.Any(x => x.Status == DownloadStatus.Queued) &&
                items.Where(x => x.Status == DownloadStatus.Paused).OrderByDescending(x => x.UpdatedAtUtc).FirstOrDefault() is { } paused)
            {
                await ResumeItemAsync(paused.AudiobookId);
                return;
            }
        }
        await StartPendingDownloadsAsync();
    }

    private async Task ResumeItemAsync(string id)
    {
        if (_downloadQueue is null) return;
        var item = (await _downloadQueue.GetItemsAsync()).FirstOrDefault(x => x.AudiobookId == id);
        if (item?.Status == DownloadStatus.Paused)
            await _downloadQueue.UpdateStatusAsync(id, DownloadStatus.Queued);
        await _viewModel.RefreshDownloadQueueAsync();
        await StartPendingDownloadsAsync(id);
    }

    public async void ActiveDownloadToggleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.ActiveDownloadAudiobookId is { } id)
        {
            if (_downloadRunCts is not null) await PauseOneDownloadAsync(id);
            else await ResumeItemAsync(id);
        }
    }

    private void ActiveDownloadRemoveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.ActiveDownloadAudiobookId is { } id)
            _viewModel.RequestQueueRemoval(id, _viewModel.ActiveDownloadProgressTitle);
    }

    /// <summary>Pauses just one running book; the others keep downloading.</summary>
    private async Task PauseOneDownloadAsync(string audiobookId, bool quiet = false)
    {
        if (_downloadWorker is null || !_downloadWorker.PauseItem(audiobookId))
            return;
        // Wait (briefly) until the book has really stopped and been marked Paused, off the UI thread.
        var queue = _downloadQueue;
        if (queue is not null)
            await Task.Run(async () =>
            {
                for (var i = 0; i < 100; i++)
                {
                    var item = (await queue.GetItemsAsync()).FirstOrDefault(x => x.AudiobookId == audiobookId);
                    if (item is null || item.Status != DownloadStatus.Downloading) break;
                    await Task.Delay(100);
                }
            });
        await _viewModel.RefreshDownloadQueueAsync();
        if (!quiet)
            _viewModel.ReportDownloadSettingsStatus("Download paused. Partial bytes are saved and will be used when you resume.");
    }

    private async Task PauseDownloadQueueAsync()
    {
        Task? completionTask;
        var requestedPause = false;

        await _downloadRunGate.WaitAsync();
        try
        {
            completionTask = _downloadRunCompletion?.Task;
            if (_downloadRunCts is { } running && !running.IsCancellationRequested)
            {
                // Cancel while holding the same gate used to reserve/clear a run.
                // Start can no longer race with a stale or replaced CTS.
                _downloadQueueRestartRequested = false;
                // Cancel callbacks (stopping the unlock, the transfer) run on the calling thread,
                // which here is the UI thread. Keep them off it.
                await Task.Run(() => running.Cancel());
                requestedPause = true;
            }
        }
        finally
        {
            _downloadRunGate.Release();
        }

        if (completionTask is not null)
            await completionTask;

        await _viewModel.RefreshDownloadQueueAsync();
        if (requestedPause || _viewModel.QueueItems.Any(item => item.Status == DownloadStatus.Paused))
        {
            _viewModel.ReportDownloadSettingsStatus(
                "Downloads paused. Partial bytes are saved and will be used when you resume.");
        }
    }

    private void OpenDownloadsPageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => OpenDownloadsPageAtTop();

    private void CloseDownloadsPageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CloseDownloadsPage();

    private void CancelQueueRemovalClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CancelQueueRemoval();

    private async void ConfirmQueueRemovalClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var id = _viewModel.TakePendingQueueRemoval();
        if (string.IsNullOrWhiteSpace(id) || _downloadQueue is null) return;
        var queue = _downloadQueue;
        var worker = _downloadWorker;
        Exception? cleanupFailure = null;
        // Pause active work, remove its persistent partial cache, then remove its queue row.
        var removed = await Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var item = (await queue.GetItemsAsync()).FirstOrDefault(x => x.AudiobookId == id);
                if (item is null) return true;
                if (item.Status == DownloadStatus.Downloading)
                {
                    worker?.PauseItem(id);
                }
                else
                {
                    try
                    {
                        if (worker is not null)
                            await worker.RemovePartialCacheAsync(item).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        cleanupFailure = ex;
                        return false;
                    }

                    if (await queue.RemoveAsync(id)) return true;
                }
                await Task.Delay(100);
            }
            return false;
        });
        await _viewModel.RefreshDownloadQueueAsync();
        if (cleanupFailure is not null)
            _viewModel.ReportDownloadSettingsStatus("The partial download cache could not be fully removed. The queue item was kept so you can retry.");
        else if (!removed)
            _viewModel.ReportDownloadSettingsStatus("The download is still stopping. Tap Remove again in a moment.");
    }

    private static string? _preferredNextDownloadId;
    private static Action? _spawnExtraDownloadSlot;
    private static bool _pauseForRemoval;

    private async Task StartPendingDownloadsAsync(string? preferredId = null)
    {
        if (preferredId is not null)
            _preferredNextDownloadId = preferredId;
        if (_downloadWorker is null || _downloadQueue is null)
        {
            _viewModel.ReportDownloadSettingsStatus("The download worker is unavailable in this build.");
            return;
        }
        if (!_viewModel.HasSelectedDownloadDirectory)
        {
            _viewModel.ReportDownloadSettingsStatus("Choose a download folder in Settings before starting downloads.");
            return;
        }

        CancellationTokenSource? cancellation = null;
        TaskCompletionSource? completion = null;
        Task? previousCompletion = null;
        Action? spawnExtraSlot = null;

        // Reserve the runner before the first queue I/O. A second Start tap now
        // sees the active runner immediately; a Pause tap can cancel it even
        // while queue state is being refreshed.
        await _downloadRunGate.WaitAsync();
        try
        {
            if (_downloadRunCts is { } existingRun)
            {
                if (!existingRun.IsCancellationRequested)
                {
                    // A caller may have enqueued an item just as the current loop
                    // observed an empty queue. The current loop will process it if
                    // possible; request one safe follow-up check after it exits.
                    _downloadQueueRestartRequested = true;
                    spawnExtraSlot = _spawnExtraDownloadSlot;
                }
                else
                {
                    previousCompletion = _downloadRunCompletion?.Task;
                }
            }
            else
            {
                cancellation = new CancellationTokenSource();
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _downloadRunCts = cancellation;
                _downloadRunCompletion = completion;
                _viewModel.SetDownloadQueueRunning(true);
            }
        }
        finally
        {
            _downloadRunGate.Release();
        }

        // A run is already going: if a download slot is free, start the new book in it now.
        if (spawnExtraSlot is not null)
        {
            spawnExtraSlot();
            return;
        }
        if (cancellation is null && previousCompletion is null)
            return; // an active run exists but cannot take another slot; it will restart-check on exit

        // A previous paused run is still unwinding. Wait outside the gate so its
        // finally block can clear the old run, then compete safely for a new one.
        if (previousCompletion is not null)
        {
            await previousCompletion;
            await StartPendingDownloadsAsync(preferredId);
            return;
        }

        if (cancellation is null || completion is null)
            return;

        var completedBefore = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var queuedItems = await _downloadQueue.GetItemsAsync(cancellation.Token);
            foreach (var done in queuedItems.Where(entry => entry.Status == DownloadStatus.Completed))
                completedBefore.Add(done.AudiobookId);
            // Paused books stay paused. Only the user's Resume turns one back into Queued.
            await _viewModel.RefreshDownloadQueueAsync(cancellation.Token);
            queuedItems = await _downloadQueue.GetItemsAsync(cancellation.Token);
            if (!queuedItems.Any(item => item.Status == DownloadStatus.Queued))
            {
                _viewModel.ReportDownloadSettingsStatus("There are no pending downloads.");
                return;
            }

            _viewModel.ReportDownloadSettingsStatus("Download queue started.");
            _viewModel.SnapshotForAutoConvert();
            PlatformDownloadNotificationStartAction?.Invoke("VØRATH · Audiobook downloads");
            var perBook = new Dictionary<string, (long Bytes, DateTimeOffset At, double Speed, int? Percent, string Stage)>();
            var lastNotifiedAt = new Dictionary<string, DateTimeOffset>();
            var notifiedBooks = new HashSet<string>();
            string? lastStage = null;
            var progress = new Progress<DownloadQueueProgress>(value =>
            {
                if (!_viewModel.IsDownloadQueueRunning)
                    return;
                _viewModel.ReportDownloadProgress(value);
                var now = DateTimeOffset.UtcNow;
                var percent = value.Percentage is { } p ? (int)Math.Clamp(Math.Round(p), 0, 100) : (int?)null;
                var stageText = value.Stage ?? "Downloading";

                // Track every running book separately so one notification can describe them all.
                var isNew = !perBook.TryGetValue(value.AudiobookId, out var previous);
                var speed = previous.Speed;
                if (!isNew && stageText == "Downloading")
                {
                    var elapsed = Math.Max(0.1, (now - previous.At).TotalSeconds);
                    var instant = Math.Max(0, value.BytesReceived - previous.Bytes) / elapsed;
                    speed = speed <= 0 ? instant : speed * 0.6 + instant * 0.4;
                }
                var stageChanged = isNew || previous.Stage != stageText;
                perBook[value.AudiobookId] = (value.BytesReceived, now, speed, percent, stageText);

                if (value.Stage is not null && value.Stage != lastStage)
                {
                    lastStage = value.Stage;
                    _viewModel.ReportDownloadSettingsStatus(value.Stage + "…");
                }
                if (!stageChanged && lastNotifiedAt.TryGetValue(value.AudiobookId, out var lastAt) &&
                    now - lastAt < TimeSpan.FromSeconds(1))
                    return;
                lastNotifiedAt[value.AudiobookId] = now;

                var runningIds = _viewModel.QueueItems
                    .Where(item => item.Status == DownloadStatus.Downloading)
                    .Select(item => item.AudiobookId)
                    .Where(perBook.ContainsKey)
                    .ToList();
                if (!runningIds.Contains(value.AudiobookId))
                    runningIds.Add(value.AudiobookId);

                // Books that stopped get their separate notification removed.
                foreach (var gone in notifiedBooks.Where(id => !runningIds.Contains(id)).ToList())
                {
                    notifiedBooks.Remove(gone);
                    PlatformDownloadNotificationBookDoneAction?.Invoke(gone);
                }

                var title = _viewModel.QueueItems.FirstOrDefault(item => item.AudiobookId == value.AudiobookId)?.DisplayTitle
                    ?? "Downloading audiobook";
                string sizeText = string.Empty, speedText = string.Empty, etaText = string.Empty;
                if (stageText == "Downloading")
                {
                    sizeText = value.TotalBytes is > 0
                        ? $"{FormatTransferBytes(value.BytesReceived)} of {FormatTransferBytes(value.TotalBytes.Value)}"
                        : $"{FormatTransferBytes(value.BytesReceived)} downloaded";
                    speedText = speed >= 1 ? $"{FormatTransferBytes((long)speed)}/s" : string.Empty;
                    if (speed >= 1 && value.TotalBytes is > 0 && value.TotalBytes.Value > value.BytesReceived)
                        etaText = FormatTransferEta(TimeSpan.FromSeconds((value.TotalBytes.Value - value.BytesReceived) / speed)) + " left";
                }
                if (runningIds.Count > 1) notifiedBooks.Add(value.AudiobookId);
                PlatformDownloadNotificationUpdateAction?.Invoke(new DownloadNotificationInfo(
                    title, stageText, percent, sizeText, speedText, etaText,
                    value.AudiobookId, runningIds.Count));
            });

            // Several loops share one cancellation token: each takes the next queued book as
            // soon as its own book finishes, so a free slot is refilled automatically. A book
            // added or resumed while the run is active gets its own loop if a slot is free.
            var maxSlots = Math.Clamp(_viewModel.CurrentDownloadSettings.MaxParallelDownloads, 1, 5);
            var worker = _downloadWorker;
            var slotTasks = new List<Task>();
            var activeSlots = 0;
            async Task SlotLoopAsync()
            {
                try
                {
                    while (await worker.ProcessNextAsync(
                        progress, cancellation.Token, Interlocked.Exchange(ref _preferredNextDownloadId, null)))
                    {
                        await _viewModel.RefreshDownloadQueueAsync(cancellation.Token);
                        await _viewModel.RefreshLibraryAfterDownloadAsync(cancellation.Token);
                        _ = _viewModel.AutoConvertNewAsync();
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activeSlots);
                }
            }
            void StartSlot()
            {
                Interlocked.Increment(ref activeSlots);
                lock (slotTasks) slotTasks.Add(SlotLoopAsync());
            }
            _spawnExtraDownloadSlot = () =>
            {
                if (cancellation.IsCancellationRequested || Volatile.Read(ref activeSlots) >= maxSlots)
                    return;
                StartSlot();
            };
            for (var slot = 0; slot < maxSlots; slot++) StartSlot();
            while (true)
            {
                Task[] snapshot;
                lock (slotTasks) snapshot = slotTasks.Where(t => !t.IsCompleted).ToArray();
                if (snapshot.Length == 0) break;
                await Task.WhenAny(snapshot);
            }
            Task[] all;
            lock (slotTasks) all = slotTasks.ToArray();
            await Task.WhenAll(all);

            await _viewModel.RefreshDownloadQueueAsync(CancellationToken.None);
            await _viewModel.RefreshLibraryAfterDownloadAsync(CancellationToken.None);
            var finalItems = await _downloadQueue.GetItemsAsync(CancellationToken.None);
            var failed = finalItems.Count(item => item.Status == DownloadStatus.Failed);
            var protectedCount = finalItems.Count(item => item.Status == DownloadStatus.Protected);
            _viewModel.ReportDownloadSettingsStatus(failed > 0
                ? $"{failed} download(s) failed. Check the queue for details and retry options."
                : protectedCount > 0
                    ? $"{protectedCount} protected file(s) downloaded. They remain DRM-protected and are not playable in VØRATH."
                    : "All queued downloads finished successfully.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await _viewModel.RefreshDownloadQueueAsync(CancellationToken.None);
            _viewModel.ReportDownloadSettingsStatus(
                "Downloads paused. The active item retains its partial bytes and can be resumed.");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Download queue processing failed: {ex}");
            _viewModel.ReportDownloadSettingsStatus("The download queue stopped unexpectedly. Pending items are preserved.");
        }
        finally
        {
            _viewModel.ReportDownloadProgress(null);
            if (cancellation.IsCancellationRequested && _pauseForRemoval)
            {
                // The book was removed on purpose; do not leave a "paused" notification behind.
                _pauseForRemoval = false;
                PlatformDownloadNotificationFinishAction?.Invoke();
            }
            else if (cancellation.IsCancellationRequested)
                PlatformDownloadNotificationPausedAction?.Invoke();
            else
            {
                string? doneTitle = null, doneText = null;
                try
                {
                    var after = await _downloadQueue.GetItemsAsync(CancellationToken.None);
                    var newlyDone = after
                        .Where(entry => entry.Status == DownloadStatus.Completed && !completedBefore.Contains(entry.AudiobookId))
                        .ToArray();
                    var failedNow = after.Count(entry => entry.Status == DownloadStatus.Failed);
                    if (newlyDone.Length == 1)
                    {
                        doneTitle = "Download finished";
                        doneText = $"{newlyDone[0].DisplayTitle ?? "Your audiobook"} is ready to play";
                    }
                    else if (newlyDone.Length > 1)
                    {
                        doneTitle = "Downloads finished";
                        doneText = $"{newlyDone.Length} audiobooks are ready to play";
                    }
                    else if (failedNow > 0)
                    {
                        doneTitle = "Download failed";
                        doneText = "Open VØRATH to see why and retry";
                    }
                }
                catch (Exception) { /* Fall back to the plain finish below. */ }

                if (doneTitle is not null && PlatformDownloadNotificationCompletedAction is not null)
                    PlatformDownloadNotificationCompletedAction(doneTitle, doneText ?? string.Empty);
                else
                    PlatformDownloadNotificationFinishAction?.Invoke();
            }

            var restartRequested = false;
            await _downloadRunGate.WaitAsync();
            try
            {
                if (ReferenceEquals(_downloadRunCts, cancellation))
                {
                    _downloadRunCts = null;
                    _downloadRunCompletion = null;
                    _spawnExtraDownloadSlot = null;
                    _viewModel.SetDownloadQueueRunning(false);
                    restartRequested = _downloadQueueRestartRequested && !cancellation.IsCancellationRequested;
                    _downloadQueueRestartRequested = false;
                }
                cancellation.Dispose();
                completion.TrySetResult();
            }
            finally
            {
                _downloadRunGate.Release();
            }

            // Close the narrow race where an item is enqueued after the worker's
            // final empty-queue check but before this runner clears its state.
            if (restartRequested && _downloadQueue is not null &&
                (await _downloadQueue.GetItemsAsync()).Any(item => item.Status == DownloadStatus.Queued))
            {
                await StartPendingDownloadsAsync();
            }
        }
    }

    private static string FormatTransferBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.0} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.00} GB";
    }

    private static string FormatTransferEta(TimeSpan remaining)
    {
        if (remaining.TotalHours >= 1) return $"~{(int)remaining.TotalHours}h {remaining.Minutes}m";
        if (remaining.TotalMinutes >= 1) return $"~{(int)remaining.TotalMinutes}m {remaining.Seconds}s";
        return $"~{Math.Max(1, remaining.Seconds)}s";
    }

    private async void QueueClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Audiobook book })
            await _viewModel.EnqueueAsync(book.Id);
    }

    private async void RetryQueueClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadQueueItem item } && item.Status == DownloadStatus.Failed)
        {
            if (AudiobookIds.IsAudible(item.AudiobookId))
            {
                await _viewModel.EnqueueAudibleDownloadAsync(
                    item.AudiobookId, item.DisplayTitle ?? "Audible audiobook");
                await _viewModel.RefreshDownloadQueueAsync();
                await StartPendingDownloadsAsync();
                return;
            }

            await _viewModel.RetryFailedAsync(item.AudiobookId);
            await _viewModel.RefreshDownloadQueueAsync();
            await StartPendingDownloadsAsync(item.AudiobookId);
        }
    }

    private void RemoveQueueClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadQueueItem item })
            _viewModel.RequestQueueRemoval(item.AudiobookId, item.DisplayTitle ?? "this audiobook");
    }

    private async void QueueAudibleDownloadActionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadQueueItem item } ||
            _downloadQueue is null)
            return;

        // Read the persisted status rather than the possibly stale item template.
        // The worker marks an item Downloading before its first provider/network call.
        var currentItem = (await _downloadQueue.GetItemsAsync())
            .FirstOrDefault(entry => entry.AudiobookId == item.AudiobookId);
        if (currentItem is null)
            return;

        if (currentItem.Status == DownloadStatus.Downloading)
        {
            await PauseOneDownloadAsync(currentItem.AudiobookId);
            return;
        }

        // Resume a paused book, or start a queued one, exactly the one that was tapped.
        // Other paused books are left alone.
        await ResumeItemAsync(currentItem.AudiobookId);
    }

    private void ShowMoreSearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.LoadMoreSearchBooks();

    private void ShowMoreFreeLibraryClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.LoadMoreFreeLibraryBooks();

    private void ShowMoreDownloadedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.LoadMoreDownloadedBooks();

    private void HomeTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => NavigateToTabAtTop(0);
    private void AudibleLibraryTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => NavigateToTabAtTop(1);
    private void AudibleAccountTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.SelectTab(2);
    private void SettingsTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.SelectTab(3);

    private void OpenFullPlayerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _viewModel.OpenFullPlayer();
        UpdatePlaybackProgressUi();
    }

    private async void CloseFullPlayerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var root = ResolveControl(FullPlayerRoot, "FullPlayerRoot");
        if (root is null || _swipeAnimating)
        {
            _viewModel.CloseFullPlayer();
            return;
        }
        _swipeAnimating = true;
        try
        {
            await AnimatePlayerOffsetAsync(root, 0, Math.Max(1, root.Bounds.Height), 200);
            _viewModel.CloseFullPlayer();
            SetPlayerOffset(root, 0);
        }
        finally { _swipeAnimating = false; }
    }

    private void OpenChaptersClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.OpenChapters();

    // ---- Chapter notes ----
    private void ChaptersTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ShowChaptersTab();
    private void NotesTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ShowNotesTab();

    private void SaveNoteFromPlayer()
    {
        // The position is read from the playback engine at this instant, not from the slider.
        if (_localAudioPlayer is null || _viewModel.NowPlayingBook is null || _playingAudiobookId is null)
        {
            _viewModel.ShowNoteToast("Start an audiobook to save a note.");
            return;
        }
        _viewModel.SaveNoteAt(Math.Max(0, _localAudioPlayer.PositionMilliseconds));
    }

    private void CoverHeldForNote(object? sender, Avalonia.Input.HoldingRoutedEventArgs e)
    {
        if (e.HoldingState == Avalonia.Input.HoldingState.Started)
            SaveNoteFromPlayer();
    }

    private void NoteMenuButtonClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string noteId }) _viewModel.OpenNoteMenu(noteId);
    }
    private void NoteRenameClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.BeginRenameNote();
    private void NoteDeleteClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.BeginDeleteNote();
    private void NoteRenameSaveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ConfirmRenameNote();
    private void NoteDeleteConfirmClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ConfirmDeleteNote();
    private void NoteDialogCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseNoteDialogs();
    private void NoteDialogBackdropTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        // Only a tap on the dim area closes the menu, not a tap on its buttons.
        if (ReferenceEquals(e.Source, sender)) _viewModel.CloseNoteDialogs();
    }

    /// <summary>Returns to the saved moment. Play or pause stays exactly as the listener left it.</summary>
    private void NoteRowClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string noteId } || _localAudioPlayer is null) return;
        var item = _viewModel.NowPlayingNoteItems.FirstOrDefault(i => i.NoteId == noteId);
        var book = _viewModel.NowPlayingBook;
        if (item?.Note is not { } note || book is null || _playingAudiobookId != book.Id || note.AudiobookId != book.Id)
        {
            _viewModel.ShowNoteToast("Open this audiobook to use its notes.");
            return;
        }
        try
        {
            var target = ChapterNoteLocator.ResolveBookPosition(
                note, book.IsMultiTrack ? book.Tracks : null, _localAudioPlayer.DurationMilliseconds);
            if (target is not { } position)
            {
                _viewModel.ShowNoteToast("This note's position is no longer available in the audiobook.");
                return;
            }
            _localAudioPlayer.Seek(position);
            _pendingSeekTargetMs = position;
            _pendingSeekSetAt = DateTimeOffset.UtcNow;
            UpdatePlaybackProgressUi();
            _viewModel.ShowNoteToast("Jumped to " + NoteListItem.FormatTime(position));
        }
        catch (Exception)
        {
            _viewModel.ShowNoteToast("Could not jump to that note.");
        }
    }

    private void CloseChaptersClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CloseChapters();

    private async void ChapterSelectedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long startPositionMilliseconds } || _localAudioPlayer is null || _playingAudiobookId is null)
            return;
        try
        {
            _localAudioPlayer.Seek(startPositionMilliseconds);
            await _viewModel.SavePlaybackPositionForBookAsync(_playingAudiobookId, startPositionMilliseconds);
            await _viewModel.RecordPlaybackLogAsync(_playingAudiobookId, "Moved to chapter", startPositionMilliseconds, _localAudioPlayer.DurationMilliseconds);
            _viewModel.CloseChapters();
            UpdatePlaybackProgressUi();
            _viewModel.ReportAudioStatus("Jumped to selected chapter.");
        }
        catch (Exception)
        {
            _viewModel.ReportAudioStatus("Could not open that chapter.");
        }
    }

    private void OpenHomeSearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.OpenHomeSearch();

    private void CloseHomeSearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CloseHomeSearch();

    private async void OpenBookDetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string audiobookId }) return;
        SetSleepSheetVisible(false);
        SetSpeedSheetVisible(false);
        _viewModel.OpenBookDetails(audiobookId);
        await _viewModel.LoadProviderBookDetailsAsync(audiobookId);
    }
    private void DetailMenuToggleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ToggleDetailMenu();
    private void CloseDetailMenuTapped(object? sender, Avalonia.Input.TappedEventArgs e) => _viewModel.CloseDetailMenu();
    private void DetailMenuEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) { _viewModel.CloseDetailMenu(); _viewModel.BeginDetailBookEdit(); }
    private void DetailMenuShareClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ShareDetailBook();
    private void DetailMenuLocationClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenDetailFileLocation();
    private void DetailMenuPropertiesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ShowDetailProperties();
    private void DetailMenuDeleteClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.DeleteDetailBook();
    private void ClosePropertiesTapped(object? sender, Avalonia.Input.TappedEventArgs e) => _viewModel.CloseProperties();
    private void ClosePropertiesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseProperties();
    private async void EditChangeCoverClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.DetailBook is { } book) await ChooseCoverForBookAsync(book);
    }
    private async void EditRemoveCoverClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.RemoveDetailCoverAsync();
    private async void EditDownloadCoverClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.OpenCoverSearchAsync();
    private async void EditScanClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.OpenPlayScanAsync();
    private async void EditImportAudibleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.OpenAudibleImportAsync();
    private void CloseOnlinePageClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseOnlinePage();
    private async void OnlineSearchClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await _viewModel.SearchOnlineAsync();
    }
    private async void OnlineQueryKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter) return;
        await _viewModel.SearchOnlineAsync();
    }
    private async void OnlineResultClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineBookResult r }) await _viewModel.ApplyOnlineResultAsync(r);
    }
    private async void OnlineChaptersClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OnlineBookResult r }) await _viewModel.ImportChaptersOnlyAsync(r);
    }
    private async void ImageResultClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ImageHit hit }) await _viewModel.UseCoverImageAsync(hit);
    }
    private async void EditAutoDetectClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ScanChaptersFromFilesAsync();
    private void EditDetailBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.BeginDetailBookEdit();
    private void CancelDetailEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CancelDetailBookEdit();
    private async void SaveDetailEditClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.SaveDetailBookEditAsync();
    private async void ChooseCoverFromDetailClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.DetailBook is not { } book) return;
        await ChooseCoverForBookAsync(book);
    }
    private void ShowAllClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetListeningStatusFilter("All");

    private void ShowNotStartedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetListeningStatusFilter("Not started");
    private void ShowInProgressClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetListeningStatusFilter("In progress");
    private void ShowFinishedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.SetListeningStatusFilter("Finished");

    private async void CopyDiagnosticLogClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var text = $"{_viewModel.AppVersionLabel}\n{DiagnosticLog.ReadTail(160)}";
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) { _viewModel.ReportDownloadSettingsStatus("The clipboard is not available."); return; }
            await clipboard.SetTextAsync(text);
            _viewModel.ReportDownloadSettingsStatus("Log copied. Paste it into the chat.");
        }
        catch (Exception exception)
        {
            _viewModel.ReportDownloadSettingsStatus("Could not copy the log: " + exception.Message);
        }
    }

    private void ClearDiagnosticLogClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        DiagnosticLog.Clear();
        _viewModel.ReportDownloadSettingsStatus("Log cleared.");
    }

    private void DetailBookMenuClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.SelectedBook is { } book) _viewModel.OpenBookMenu(book.Id);
    }

    private async void ScanDetailBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.DetailBook is { } book) await _viewModel.ScanBookInfoAsync(book.Id);
    }

    private async void ScanChaptersClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ScanChaptersFromFilesAsync();
    private async void ImportChaptersClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ImportChaptersForDetailBookAsync();

    private async void ScanMenuBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookMenu();
        await _viewModel.ScanBookInfoAsync(book.Id);
    }

    private void BookOverflowClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Audiobook book }) return;
        if (_viewModel.IsSelectionMode) { _viewModel.ToggleAudiobookSelection(book.Id); return; }
        _viewModel.OpenBookMenu(book.Id);
    }
    private void CloseBookMenuClicked2(object? sender, Avalonia.Input.TappedEventArgs e) => _viewModel.CloseBookMenu();
    private void MenuPanelTapped(object? sender, Avalonia.Input.TappedEventArgs e) => e.Handled = true;
    private void MarkMenuBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.MarkMenuBookAs();
    private void CloseBookMenuClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseBookMenu();
    private void BookInfoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenBookInfo();
    private void CloseBookInfoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseBookInfo();
    private void BeginSelectionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.BeginSelectionMode();
    private void ToggleSelectionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: Audiobook book })
            _viewModel.ToggleAudiobookSelection(book.Id);
    }
    private void SelectAllClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.SelectAllLocalAudiobooks();
    private void ExitSelectionClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.ExitSelectionMode();
    private void OpenStatusPickerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.OpenStatusPicker();
    private void CloseStatusPickerClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CloseStatusPicker();
    private async void MarkFinishedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ApplyListeningStatusAsync("Finished");
    private async void MarkInProgressClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ApplyListeningStatusAsync("In progress");
    private async void MarkNotStartedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ApplyListeningStatusAsync("Not started");

    private void RemoveImportedBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookMenu();
        _viewModel.RequestRemoveBook(book.Id);
    }

    private void EditImportedBookClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookMenu();
        _viewModel.OpenBookDetails(book.Id);
        _viewModel.BeginDetailBookEdit();
    }

    private async void ChooseCoverFromMenuClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookMenu();
        await ChooseCoverForBookAsync(book);
    }

    private async void ChooseCoverFromInfoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel.MenuBook is not { } book) return;
        _viewModel.CloseBookInfo();
        await ChooseCoverForBookAsync(book);
    }

    // "Change cover" now opens the cover page; nothing is stored until Save.
    private Task ChooseCoverForBookAsync(Audiobook book)
    {
        _viewModel.OpenCoverEditor(book);
        return Task.CompletedTask;
    }

    private async void CoverEditorAddClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose cover artwork",
            AllowMultiple = false,
            FileTypeFilter = [CoverImageFileType]
        });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        await _viewModel.SetCoverDraftAsync(files[0].Name, stream);
    }

    private void CoverEditorRemoveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.RemoveCoverInEditor();

    private async void CoverEditorSaveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.SaveCoverEditorAsync();

    private void CoverEditorCancelClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CloseCoverEditor();

    private void RemoveSelectedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.RequestRemoveSelectedAudiobooks();

    private async void ConfirmRemovalClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await _viewModel.ConfirmPendingRemovalAsync();

    private void BeginPermanentDeleteClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.BeginPermanentDelete();
    private void CancelPermanentDeleteClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _viewModel.CancelPermanentDelete();
    private async void ConfirmPermanentDeleteClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await _viewModel.ConfirmPermanentDeleteAsync();

    private void CancelRemovalClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.CancelPendingRemoval();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    // ---- Telegram X add-on (separate, optional app) ----
    private void RefreshTelegramXAddon()
    {
        var addon = PlatformTelegramXAddon;
        var card = this.FindControl<Avalonia.Controls.Border>("TelegramXAddonCard");
        if (card is null) return;
        card.IsVisible = addon is not null;
        if (addon is null) return;
        var status = this.FindControl<Avalonia.Controls.TextBlock>("TelegramXAddonStatus");
        var button = this.FindControl<Avalonia.Controls.Button>("TelegramXAddonButton");
        var installed = addon.IsInstalled;
        if (status is not null) status.Text = installed
            ? "Installed. Select files in Telegram X, tap the 3 dots, and choose Add as audiobook."
            : "Optional add-on. Download it once to use the full Telegram X app.";
        if (button is not null) button.Content = installed ? "Open Telegram X" : "Get Telegram X add-on";
    }

    private void TelegramXAddonClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var addon = PlatformTelegramXAddon;
        if (addon is null) return;
        var ok = addon.IsInstalled ? addon.TryOpen() : addon.TryOpenDownloadPage();
        var status = this.FindControl<Avalonia.Controls.TextBlock>("TelegramXAddonStatus");
        if (!ok && status is not null) status.Text = "Could not open it. Try again or install the add-on manually.";
        else RefreshTelegramXAddon();
    }
}
