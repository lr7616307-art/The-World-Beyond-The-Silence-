using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>Displays a locally persisted catalogue and metadata-only download queue.</summary>
public sealed partial class MainViewModel : INotifyPropertyChanged
{
    private readonly ILibraryRepository _repository;
    private readonly IDownloadQueue _downloadQueue;
    private readonly LocalAudioImportService? _audioImportService;
    private readonly CoverArtImportService? _coverArtImportService;
    private readonly AudiobookFileImportService? _audiobookFileImportService;
    private readonly IAudiobookDetailsProvider? _audiobookDetailsProvider;
    private readonly SemaphoreSlim _providerDetailsGate = new(1, 1);
    private string _detailMetadataStatus = string.Empty;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly LibrarySyncService? _syncService;
    private readonly ISyncStateStore? _syncStateStore;
    private readonly IDownloadSettingsStore? _downloadSettingsStore;
    private DownloadSettings _downloadSettings = new();
    private string _downloadSettingsStatus = string.Empty;
    private DownloadQueueProgress? _activeDownloadProgress;
    private bool _isDownloadQueueRunning;
    private bool _isProtectedAudibleOperationInProgress;
    private readonly Func<string>? _widevineDiagnosticFactory;
    private string _widevineDiagnostic = "Widevine check is available only in the Android app.";
    private bool _isSyncing;
    private string _syncStatus = string.Empty;
    private DateTimeOffset? _lastSuccessfulSync;
    private string _searchText = string.Empty;
    private bool _isHomeSearchVisible;
    private string _newTitle = string.Empty;
    private string _newAuthor = string.Empty;
    private string _newNarrator = string.Empty;
    private string _newLength = string.Empty;
    private string _newSeries = string.Empty;
    private string _newGenre = string.Empty;
    private string _newDescription = string.Empty;
    private string _newChapterTitle = string.Empty;
    private string _newChapterStart = string.Empty;
    private string? _editingBookId;
    private bool _isLoading;
    private string _errorMessage = string.Empty;
    private string _audioImportStatus = string.Empty;
    private bool _sortAscending = true;
    private int _catalogueFilterIndex;
    private Audiobook? _selectedBook;
    private Audiobook? _nowPlayingBook;
    private string _audibleSearchText = string.Empty;
    private CancellationTokenSource? _audibleSearchDebounceCancellation;
    private int _selectedTabIndex;
    private bool _isDownloadsPageVisible;
    private string _settingsSubPage = string.Empty;
    private bool _isQueuePickerVisible;
    private string? _pendingQueueRemovalId;
    private string _queueRemovalConfirmationMessage = string.Empty;
    private bool _isQueueRemovalConfirmationVisible;
    private bool _isFullPlayerVisible;
    private bool _isChaptersVisible;
    private Audiobook? _menuBook;
    private Audiobook? _detailBook;
    private bool _isBookDetailsVisible;
    private string _listeningStatusFilter = "All";
    private bool _isBookMenuVisible;
    private bool _isInfoVisible;
    private bool _isSelectionMode;
    private bool _isStatusPickerVisible;
    private string[] _pendingRemovalIds = [];
    private string _removalConfirmationMessage = string.Empty;
    private bool _isRemovalConfirmationVisible;
    private bool _isAddAccountSheetVisible;
    private readonly HashSet<string> _selectedAudiobookIds = new(StringComparer.Ordinal);

    private static readonly Audiobook[] InitialSamples = [];

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<Audiobook> Books { get; } = new RangeObservableCollection<Audiobook>();
    // Keep the full search model, but attach only a bounded page to the visual tree.
    public ObservableCollection<Audiobook> VisibleSearchBooks { get; } = new RangeObservableCollection<Audiobook>();
    private const int SearchResultsPageSize = 32;
    private const int SearchResultsPageIncrement = 24;
    public bool HasMoreSearchBooks => Books.Count > VisibleSearchBooks.Count;
    public string ShowMoreSearchLabel => $"Show more ({Math.Max(0, Books.Count - VisibleSearchBooks.Count)} left)";
    public ObservableCollection<Audiobook> LocalAudioBooks { get; } = new RangeObservableCollection<Audiobook>();
    public ObservableCollection<Audiobook> FilteredLocalAudioBooks { get; } = new RangeObservableCollection<Audiobook>();
    // Only a small batch is attached to the Home visual tree; more rows are added as the user scrolls.
    public ObservableCollection<Audiobook> VisibleLocalAudioBooks { get; } = new RangeObservableCollection<Audiobook>();
    public ObservableCollection<Audiobook> AudibleBooks { get; } = new RangeObservableCollection<Audiobook>();
    public ObservableCollection<Audiobook> VisibleAudibleBooks { get; } = new RangeObservableCollection<Audiobook>();
    private const int AudiblePageSize = 30;
    private const int AudiblePageIncrement = 24;
    private int _audibleShown = AudiblePageSize;
    public ObservableCollection<Audiobook> RecentlyPlayedBooks { get; } = new RangeObservableCollection<Audiobook>();
    public bool HasAudibleBooks => AudibleBooks.Count > 0;
    public bool HasNoAudibleBooks => !HasAudibleBooks;
    public bool HasRecentlyPlayedBooks => RecentlyPlayedBooks.Count > 0;
    public bool HasNoRecentlyPlayedBooks => !HasRecentlyPlayedBooks;
    public string AudibleLibraryEmptyMessage => HasAudibleBooks ? string.Empty : "Your Audible library will appear here after you sign in and sync.";
    public bool HasLocalAudioBooks => LocalAudioBooks.Count > 0;
    public bool HasNoLocalAudioBooks => ShowEmptyLibraryState;
    public string LocalAudioEmptyMessage => HasLocalAudioBooks ? string.Empty : "Your library is empty. Import an audiobook file to get started.";
    public ObservableCollection<DownloadQueueItem> QueueItems { get; } = [];
    public ObservableCollection<Audiobook> DownloadedBooks { get; } = new RangeObservableCollection<Audiobook>();
    // Finished downloads are paged independently from the full backing catalogue.
    public ObservableCollection<Audiobook> VisibleDownloadedBooks { get; } = new RangeObservableCollection<Audiobook>();
    private const int DownloadedBooksPageSize = 24;
    private const int DownloadedBooksPageIncrement = 24;
    private int _downloadedBooksShown = DownloadedBooksPageSize;
    public bool HasMoreDownloadedBooks => DownloadedBooks.Count > VisibleDownloadedBooks.Count;
    public string ShowMoreDownloadedLabel => $"Show more ({Math.Max(0, DownloadedBooks.Count - VisibleDownloadedBooks.Count)} left)";
    public bool HasDownloadedBooks => DownloadedBooks.Count > 0;
    public bool HasNoDownloadedBooks => DownloadedBooks.Count == 0;
    public string DownloadedCountLabel => $"Downloaded audiobooks ({DownloadedBooks.Count})";
    public string SaveCoverImageLabel => _downloadSettings.SaveCoverImage ? "On" : "Off";
    public string AppVersionLabel => "Version " + (typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0") + " · build 29-Dec-a";


    public bool IsProtectedAudibleOperationInProgress => _isProtectedAudibleOperationInProgress;
    public void SetProtectedAudibleOperationInProgress(bool isRunning)
    {
        if (_isProtectedAudibleOperationInProgress == isRunning) return;
        _isProtectedAudibleOperationInProgress = isRunning;
        OnPropertyChanged(nameof(IsProtectedAudibleOperationInProgress));
    }

    public DownloadSettings CurrentDownloadSettings => _downloadSettings;
    public string DownloadDirectoryLabel => _downloadSettings.DirectoryLabel;
    public string DownloadFolderOrganizationLabel => _downloadSettings.FolderOrganizationLabel;
    public string AudibleDownloadQualityLabel => _downloadSettings.AudibleQuality == AudibleDownloadQuality.High
        ? "High quality"
        : "Normal quality";
    public string DeleteArchivesLabel => _downloadSettings.DeleteArchivesAfterImport ? "On" : "Off";
    public int MaxParallelDownloads => _downloadSettings.MaxParallelDownloads;
    public string ParallelDownloadsLabel => MaxParallelDownloads == 1
        ? "1 at a time"
        : $"{MaxParallelDownloads} at a time";
    public string DownloadFolderOrganizationExample => _downloadSettings.FolderOrganizationExample;
    public bool HasSelectedDownloadDirectory => _downloadSettings.HasSelectedDirectory;
    public string DownloadSettingsStatus
    {
        get => _downloadSettingsStatus;
        private set
        {
            if (_downloadSettingsStatus == value) return;
            _downloadSettingsStatus = value;
            OnPropertyChanged();
        }
    }

    public async Task SetDownloadDirectoryAsync(string bookmark, string directoryName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bookmark);
        _downloadSettings = (_downloadSettings with
        {
            DirectoryBookmark = bookmark,
            DirectoryName = directoryName
        }).Normalize();
        if (_downloadSettingsStore is not null)
            await _downloadSettingsStore.SaveAsync(_downloadSettings, cancellationToken);
        RaiseDownloadSettingsChanged();
        DownloadSettingsStatus = "Download folder saved. Android storage access will be reused for future downloads.";
    }

    public async Task CycleDownloadFolderOrganizationAsync(CancellationToken cancellationToken = default)
    {
        var next = _downloadSettings.FolderOrganization switch
        {
            DownloadFolderOrganization.Flat => DownloadFolderOrganization.AuthorBook,
            DownloadFolderOrganization.AuthorBook => DownloadFolderOrganization.AuthorSeriesBook,
            DownloadFolderOrganization.AuthorSeriesBook => DownloadFolderOrganization.BookOnly,
            _ => DownloadFolderOrganization.Flat
        };
        _downloadSettings = (_downloadSettings with { FolderOrganization = next }).Normalize();
        if (_downloadSettingsStore is not null)
            await _downloadSettingsStore.SaveAsync(_downloadSettings, cancellationToken);
        RaiseDownloadSettingsChanged();
        DownloadSettingsStatus = "File organization preference saved.";
    }

    public async Task CycleAudibleDownloadQualityAsync(CancellationToken cancellationToken = default)
    {
        var next = _downloadSettings.AudibleQuality == AudibleDownloadQuality.High
            ? AudibleDownloadQuality.Normal
            : AudibleDownloadQuality.High;
        _downloadSettings = (_downloadSettings with { AudibleQuality = next }).Normalize();
        if (_downloadSettingsStore is not null)
            await _downloadSettingsStore.SaveAsync(_downloadSettings, cancellationToken);
        RaiseDownloadSettingsChanged();
        DownloadSettingsStatus = $"Audible download quality set to {AudibleDownloadQualityLabel.ToLowerInvariant()}. Applies to all new Audible downloads.";
    }

    public async Task CycleParallelDownloadsAsync(CancellationToken cancellationToken = default)
    {
        var next = _downloadSettings.MaxParallelDownloads >= 5 ? 1 : _downloadSettings.MaxParallelDownloads + 1;
        _downloadSettings = (_downloadSettings with { MaxParallelDownloads = next }).Normalize();
        if (_downloadSettingsStore is not null)
            await _downloadSettingsStore.SaveAsync(_downloadSettings, cancellationToken);
        RaiseDownloadSettingsChanged();
        DownloadSettingsStatus = next == 1
            ? "Downloads will run one at a time."
            : $"Up to {next} downloads will run at once. Others wait in the queue.";
    }

    public async Task ToggleSaveCoverImageAsync(CancellationToken cancellationToken = default)
    {
        _downloadSettings = (_downloadSettings with { SaveCoverImage = !_downloadSettings.SaveCoverImage }).Normalize();
        if (_downloadSettingsStore is not null)
            await _downloadSettingsStore.SaveAsync(_downloadSettings, cancellationToken);
        RaiseDownloadSettingsChanged();
        DownloadSettingsStatus = _downloadSettings.SaveCoverImage
            ? "A cover.jpg will be saved beside each new audiobook so file managers show its cover."
            : "Cover pictures will no longer be saved beside new audiobooks. The cover stays inside the audio file.";
    }

    public async Task ToggleDeleteArchivesAfterImportAsync(CancellationToken cancellationToken = default)
    {
        _downloadSettings = (_downloadSettings with { DeleteArchivesAfterImport = !_downloadSettings.DeleteArchivesAfterImport }).Normalize();
        if (_downloadSettingsStore is not null)
            await _downloadSettingsStore.SaveAsync(_downloadSettings, cancellationToken);
        RaiseDownloadSettingsChanged();
        DownloadSettingsStatus = _downloadSettings.DeleteArchivesAfterImport
            ? "Downloaded ZIP/RAR/7z files will be deleted after their audiobook is imported."
            : "Downloaded ZIP/RAR/7z files will be kept after import.";
    }

    public void ReportDownloadSettingsStatus(string message) => DownloadSettingsStatus = message;

    private async Task LoadDownloadSettingsAsync(CancellationToken cancellationToken)
    {
        if (_downloadSettingsStore is null) return;
        try
        {
            _downloadSettings = (await _downloadSettingsStore.GetAsync(cancellationToken)).Normalize();
            RaiseDownloadSettingsChanged();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            DownloadSettingsStatus = "Download settings could not be loaded. The library is still available.";
        }
    }

    private void RaiseDownloadSettingsChanged()
    {
        OnPropertyChanged(nameof(CurrentDownloadSettings));
        OnPropertyChanged(nameof(DownloadDirectoryLabel));
        OnPropertyChanged(nameof(DownloadFolderOrganizationLabel));
        OnPropertyChanged(nameof(AudibleDownloadQualityLabel));
        OnPropertyChanged(nameof(ParallelDownloadsLabel));
        OnPropertyChanged(nameof(SaveCoverImageLabel));
        OnPropertyChanged(nameof(DeleteArchivesLabel));
        OnPropertyChanged(nameof(DownloadFolderOrganizationExample));
        OnPropertyChanged(nameof(HasSelectedDownloadDirectory));
    }

    public Audiobook? SelectedBook
    {
        get => _selectedBook;
        private set
        {
            if (_selectedBook == value) return;
            _selectedBook = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedBook));
            OnPropertyChanged(nameof(SelectedBookAudioLabel));
            OnPropertyChanged(nameof(SelectedBookResumeLabel));
            OnPropertyChanged(nameof(SelectedBookChapterCountLabel));
        }
    }
    public Audiobook? NowPlayingBook
    {
        get => _nowPlayingBook;
        private set
        {
            if (_nowPlayingBook == value) return;
            _nowPlayingBook = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasNowPlayingBook));
            OnPropertyChanged(nameof(HasMiniPlayer));
            OnPropertyChanged(nameof(NowPlayingChapterCountLabel));
            OnPropertyChanged(nameof(HasNowPlayingChapters));
            OnPropertyChanged(nameof(HasNoNowPlayingChapters));
        }
    }
    public bool HasNowPlayingChapters => NowPlayingBook?.Chapters.Count > 0;
    public bool HasNoNowPlayingChapters => !HasNowPlayingChapters;
    public string NowPlayingChapterCountLabel => NowPlayingBook is null
        ? "Import an audiobook to begin listening"
        : $"{NowPlayingBook.Chapters.Count} chapters";
    public void SetNowPlayingBook(string audiobookId)
    {
        NowPlayingBook = _allBooks.FirstOrDefault(book => book.Id == audiobookId);
        if (NowPlayingBook is { } playing && !string.IsNullOrWhiteSpace(playing.AudioFilePath))
            ChapterNoteStore.SetActive(playing.Id, playing.AudioFilePath); // lets the notification save notes for this book
        HookNoteStoreIfNeeded();
        RefreshNotes();
        RefreshRecentlyPlayedBooks();
        RefreshPlaybackLog(NowPlayingBook?.Id);
    }

    /// <summary>
    /// Clears the mini-player and any expanded player page when the matching
    /// audiobook session has naturally completed. A different active title is
    /// never cleared by a delayed completion event from an earlier session.
    /// </summary>
    public bool ClearNowPlayingBook(string audiobookId)
    {
        if (string.IsNullOrWhiteSpace(audiobookId) ||
            !string.Equals(NowPlayingBook?.Id, audiobookId, StringComparison.Ordinal))
            return false;

        NowPlayingBook = null;
        _isFullPlayerVisible = false;
        _isChaptersVisible = false;
        RaiseNavigationState();
        return true;
    }

    public async Task<bool> LoadChapterMetadataAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is null || string.IsNullOrWhiteSpace(book.AudioFilePath))
            return false;
        if (AudiobookChapterService.Normalize(book.Chapters).Count > 0)
            return true;
        if (AudioPath.IsReference(book.AudioFilePath))
            return false; // the audio stays in the user's folder; chapters were read when it was added
        if (_audiobookFileImportService is null)
        {
            AudioImportStatus = "Chapter metadata reading is unavailable on this platform.";
            return false;
        }

        try
        {
            AudioImportStatus = "Checking the imported audio file for embedded chapter markers…";
            var metadata = await _audiobookFileImportService.ReadExistingAsync(
                book.Id, book.AudioFilePath, book.Title, cancellationToken);
            var chapters = AudiobookChapterService.Normalize(metadata.Chapters);
            if (chapters.Count == 0)
            {
                AudioImportStatus = "No embedded chapter markers were found. You can add chapter markers manually in audiobook details.";
                return false;
            }

            await _repository.UpsertAsync(book with { Chapters = chapters }, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            if (SelectedBook?.Id == audiobookId)
                SelectedBook = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
            if (_detailBook?.Id == audiobookId)
            {
                _detailBook = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
                OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanPlay));
        OnPropertyChanged(nameof(DetailAudioFileMissing)); OnPropertyChanged(nameof(DetailCanScan));
                OnPropertyChanged(nameof(DetailChapterLabel));
                OnPropertyChanged(nameof(HasDetailBookChapters));
                OnPropertyChanged(nameof(HasNoDetailBookChapters)); OnPropertyChanged(nameof(DetailCanImportChapters));
            }
            SetNowPlayingBook(audiobookId);
            AudioImportStatus = $"Loaded {chapters.Count} embedded chapter markers for {book.Title}.";
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chapter metadata read failed: {ex}");
            AudioImportStatus = "Could not read embedded chapter markers. Playback can continue; add markers manually if needed.";
            return false;
        }
    }

    public string AudibleSearchText
    {
        get => _audibleSearchText;
        set
        {
            if (_audibleSearchText == value) return;
            _audibleSearchText = value;
            OnPropertyChanged();
            if (IsAudibleSourceSelected) OnPropertyChanged(nameof(ActiveLibrarySearchText));
            if (_allBooks.Count < 256)
                RefreshAudibleCatalogueBooks(_allBooks);
            else
                _ = ApplyDebouncedAudibleSearchAsync(_audibleSearchText);
        }
    }

    private async Task ApplyDebouncedAudibleSearchAsync(string query)
    {
        var owner = new CancellationTokenSource();
        var token = owner.Token;
        var previous = Interlocked.Exchange(ref _audibleSearchDebounceCancellation, owner);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(160), token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested
                    || !string.Equals(query, _audibleSearchText, StringComparison.Ordinal)) return;
                Interlocked.CompareExchange(ref _audibleSearchDebounceCancellation, null, owner);
                RefreshAudibleCatalogueBooks(_allBooks);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("debounced Audible search failed: " + ex.GetType().Name);
        }
        finally
        {
            Interlocked.CompareExchange(ref _audibleSearchDebounceCancellation, null, owner);
            owner.Dispose();
        }
    }
    // ---- Library source tabs (Audible | Telegram) ----
    private int _librarySourceIndex;
    private bool _isLibrarySearchOpen;
    private string _telegramSearchText = string.Empty;
    public ObservableCollection<Audiobook> TelegramBooks { get; } = [];
    public bool IsAudibleSourceSelected => _librarySourceIndex == 0;
    public bool IsFreeLibrarySourceSelected => _librarySourceIndex == 1;
    public bool IsTelegramSourceSelected => IsFreeLibrarySourceSelected;
    public bool IsAudiobookBaySourceSelected => IsFreeLibrarySourceSelected;
    // Compatibility alias: existing torrent lists, queues and transfer engine keep working.
    public bool IsTorrentSourceSelected => IsAudiobookBaySourceSelected;

    // ---- Torrent tab (magnet link / .torrent file) ----
    private readonly ITorrentLibrary? _torrentLibrary;
    private readonly IAudiobookBayAccountService? _audiobookBayAccountService;
    private readonly IAudiobookBayCatalogue? _audiobookBayCatalogue;
    private static readonly HttpClient AudiobookBayCoverHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private string _torrentSearchText = string.Empty;
    private string _audiobookBaySearchText = string.Empty;
    private bool _audiobookBayGridView;
    private readonly Queue<AudiobookBayBook> _audiobookBayPendingListings = new();
    private string _audiobookBayUsername = string.Empty;
    private string _audiobookBayPassword = string.Empty;
    private bool _audiobookBayConnected;
    private bool _audiobookBayBusy;
    private string _audiobookBayAccountStatus = "Not connected";
    private string _audiobookBaySearchStatus = string.Empty;
    private string _audiobookBayActiveQuery = string.Empty;
    private int? _audiobookBayNextPageNumber;
    private CancellationTokenSource? _audiobookBayBrowseCts;
    private int _audiobookBayResultsGeneration;
    private static readonly SemaphoreSlim AudiobookBayMetadataGate = new(2);
    private AudiobookBayBook? _selectedAudiobookBayBook;
    private readonly HashSet<string> _audiobookBayAddsInProgress = new(StringComparer.OrdinalIgnoreCase);
    private bool _isAudiobookBayEditMode;
    private string _audiobookBayEditedTitle = string.Empty;
    private string _audiobookBayEditedAuthor = string.Empty;
    private string _audiobookBayEditedDescription = string.Empty;
    public bool IsAudiobookBayEditMode { get => _isAudiobookBayEditMode; private set { if (_isAudiobookBayEditMode == value) return; _isAudiobookBayEditMode = value; OnPropertyChanged(); } }
    public string AudiobookBayEditedTitle { get => _audiobookBayEditedTitle; set { if (_audiobookBayEditedTitle == value) return; _audiobookBayEditedTitle = value ?? string.Empty; OnPropertyChanged(); } }
    public string AudiobookBayEditedAuthor { get => _audiobookBayEditedAuthor; set { if (_audiobookBayEditedAuthor == value) return; _audiobookBayEditedAuthor = value ?? string.Empty; OnPropertyChanged(); } }
    public string AudiobookBayEditedDescription { get => _audiobookBayEditedDescription; set { if (_audiobookBayEditedDescription == value) return; _audiobookBayEditedDescription = value ?? string.Empty; OnPropertyChanged(); } }
    public ObservableCollection<AudiobookBayBook> AudiobookBaySearchResults { get; } = [];
    public AudiobookBayBook? SelectedAudiobookBayBook { get => _selectedAudiobookBayBook; private set { if (_selectedAudiobookBayBook == value) return; _selectedAudiobookBayBook = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSelectedAudiobookBayBook)); } }
    public bool HasSelectedAudiobookBayBook => SelectedAudiobookBayBook is not null;
    private string _torrentMagnetInput = string.Empty;
    private string _torrentStatus = string.Empty;
    private bool _torrentBusy;
    public ObservableCollection<Audiobook> TorrentBooks { get; } = [];
    public bool CanUseTorrents => _torrentLibrary is not null;
    public string AudiobookBayUsername { get => _audiobookBayUsername; set { if (_audiobookBayUsername == value) return; _audiobookBayUsername = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(CanConnectAudiobookBay)); } }
    public string AudiobookBayPassword { get => _audiobookBayPassword; set { if (_audiobookBayPassword == value) return; _audiobookBayPassword = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(CanConnectAudiobookBay)); } }
    public bool IsAudiobookBayConnected => _audiobookBayConnected;
    public bool IsAudiobookBayNotConnected => !_audiobookBayConnected;
    private bool _audiobookBaySignInShown;
    public bool ShowAudiobookBaySignIn => !_audiobookBayConnected && _audiobookBaySignInShown;
    public bool CanOfferAudiobookBaySignIn => !_audiobookBayConnected && !_audiobookBaySignInShown && !_audiobookBayBusy;
    public void ShowAudiobookBaySignInForm()
    {
        _audiobookBaySignInShown = true;
        OnPropertyChanged(nameof(ShowAudiobookBaySignIn));
        OnPropertyChanged(nameof(CanOfferAudiobookBaySignIn));
    }

    /// <summary>The sync icon: renews the saved Audiobook Bay login (using the securely stored sign-in when needed).</summary>
    public async Task SyncAudiobookBayAsync(CancellationToken cancellationToken = default)
    {
        if (_audiobookBayAccountService is null || _audiobookBayBusy) return;
        _audiobookBayBusy = true;
        _audiobookBayAccountStatus = "Syncing…";
        RaiseAudiobookBayAccountState();
        OnPropertyChanged(nameof(IsAudiobookBayBusy)); OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
        try { ApplyAudiobookBayAccountState(await _audiobookBayAccountService.RefreshAsync(true, cancellationToken)); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _audiobookBayConnected = false;
            _audiobookBayAccountStatus = "Audiobook Bay sign-in failed: " + ex.Message;
        }
        finally
        {
            _audiobookBayBusy = false;
            RaiseAudiobookBayAccountState();
            OnPropertyChanged(nameof(IsAudiobookBayBusy)); OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
        }
    }
    public bool CanConnectAudiobookBay => !_audiobookBayBusy && !string.IsNullOrWhiteSpace(_audiobookBayUsername) && !string.IsNullOrWhiteSpace(_audiobookBayPassword);
    public bool AudiobookBayControlsEnabled => !_audiobookBayBusy;
    public bool IsAudiobookBayBusy => _audiobookBayBusy;
    public string AudiobookBayConnectButtonText => _audiobookBayBusy ? "Connecting…" : "Connect Audiobook Bay";
    public string AudiobookBayAccountStatus => _audiobookBayAccountStatus;
    public string AudiobookBaySearchStatus => _audiobookBaySearchStatus;
    public bool HasAudiobookBaySearchStatus => !string.IsNullOrWhiteSpace(_audiobookBaySearchStatus);
    /// <summary>Audiobook Bay is browsed in numbered pages; results no longer load as an endless list.</summary>
    public bool CanLoadMoreAudiobookBay => !_audiobookBayBusy && (_audiobookBayNextPageNumber is not null || _audiobookBayPendingListings.Count > 0);
    public bool IsAudiobookBayGridView => _audiobookBayGridView;
    public bool IsAudiobookBayListView => !_audiobookBayGridView;
    public Avalonia.Media.IBrush AudiobookBayListButtonBackground => _audiobookBayGridView ? Avalonia.Media.Brushes.Transparent : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(ThemeMap.Map("#7045B8")));
    public Avalonia.Media.IBrush AudiobookBayGridButtonBackground => _audiobookBayGridView ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(ThemeMap.Map("#7045B8"))) : Avalonia.Media.Brushes.Transparent;
    public string AudiobookBayResultsHeading => string.IsNullOrWhiteSpace(_audiobookBayActiveQuery) ? "Latest Audiobooks" : "Search Results";
    public string AudiobookBayResultsSubtitle => $"{AudiobookBaySearchResults.Count} audiobook(s) loaded";
    public void SetAudiobookBayGridView(bool grid)
    {
        if (_audiobookBayGridView == grid) return;
        _audiobookBayGridView = grid;
        OnPropertyChanged(nameof(IsAudiobookBayGridView));
        OnPropertyChanged(nameof(IsAudiobookBayListView));
        OnPropertyChanged(nameof(AudiobookBayListButtonBackground));
        OnPropertyChanged(nameof(AudiobookBayGridButtonBackground));
    }
    private int _audiobookBayCurrentPage = 1;
    private int _audiobookBayEnrichFailures;
    private int _audiobookBayLastPage = 1;
    public ObservableCollection<AudiobookBayPageButton> AudiobookBayPageButtons { get; } = [];
    public bool ShowAudiobookBayPagination => AudiobookBaySearchResults.Count > 0 && AudiobookBayPageButtons.Count > 1;
    public event Action? AudiobookBayPageLoaded;

    public int AudiobookBayCurrentPage => _audiobookBayCurrentPage;
    public bool ShowAudiobookBayAccountCard => !AudiobookBayAccountService.HasBuiltInLogin;

    /// <summary>Every page as a button in one horizontally scrollable row, so any page is one tap away.</summary>
    private void RebuildAudiobookBayPageButtons(int current, int last)
    {
        AudiobookBayPageButtons.Clear();
        if (last > 1)
            for (var n = 1; n <= Math.Min(last, 100); n++)
                AudiobookBayPageButtons.Add(new AudiobookBayPageButton(n == current ? $"• {n} •" : n.ToString(), n, n == current));
        OnPropertyChanged(nameof(ShowAudiobookBayPagination));
        OnPropertyChanged(nameof(AudiobookBayCurrentPage));
    }

    /// <summary>Signs in with the built-in or saved login when Audiobook Bay is not connected yet.</summary>
    public async Task<bool> EnsureAudiobookBayConnectedAsync(bool force = false)
    {
        if (_audiobookBayConnected && !force) return true;
        if (_audiobookBayAccountService is null) return false;
        try
        {
            ApplyAudiobookBayAccountState(await _audiobookBayAccountService.RefreshAsync(force, CancellationToken.None));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _audiobookBayAccountStatus = "Audiobook Bay sign-in failed: " + ex.Message;
            RaiseAudiobookBayAccountState();
        }
        return _audiobookBayConnected;
    }

    public async Task GoToAudiobookBayPageAsync(int number, CancellationToken cancellationToken = default)
    {
        if (number < 1 || number == _audiobookBayCurrentPage) return;
        // Cancel metadata still loading for the old page so the new page is never queued behind it.
        _audiobookBayBrowseCts?.Cancel();
        _audiobookBayBrowseCts?.Dispose();
        _audiobookBayBrowseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Interlocked.Increment(ref _audiobookBayResultsGeneration);
        _audiobookBayBusy = false; // a newer click always wins over a slow earlier page
        await LoadAudiobookBayPageAsync(number, append: false, _audiobookBayBrowseCts.Token);
    }
    public string AudiobookBaySearchText { get => _audiobookBaySearchText; set { if (_audiobookBaySearchText == value) return; _audiobookBaySearchText = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(CanSearchAudiobookBay)); } }
    public bool CanSearchAudiobookBay => _audiobookBayConnected && !_audiobookBayBusy && _audiobookBaySearchText.Trim().Length >= 2;
    public bool HasNoTorrentBooks => TorrentBooks.Count == 0;
    public bool CanAddTorrentMagnet => _torrentLibrary is not null && !_torrentBusy && !string.IsNullOrWhiteSpace(_torrentMagnetInput);
    public bool CanAddTorrentFile => _torrentLibrary is not null && !_torrentBusy;
    public bool IsTorrentBusy => _torrentBusy;
    public bool HasTorrentStatus => !string.IsNullOrWhiteSpace(_torrentStatus);
    public string TorrentStatus { get => _torrentStatus; private set { if (_torrentStatus == value) return; _torrentStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTorrentStatus)); } }
    public string TorrentMagnetInput
    {
        get => _torrentMagnetInput;
        set { if (_torrentMagnetInput == value) return; _torrentMagnetInput = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanAddTorrentMagnet)); }
    }
    public string TorrentLibraryEmptyMessage => !string.IsNullOrWhiteSpace(_torrentSearchText)
        ? "No torrents match your search."
        : _torrentLibrary is null
            ? "Torrents are not available in this build."
            : "Paste a magnet link or add a .torrent file for audiobooks you have the right to download (public domain, your own files).";

    private void RaiseTorrentBusy()
    {
        OnPropertyChanged(nameof(CanAddTorrentMagnet));
        OnPropertyChanged(nameof(CanAddTorrentFile));
        OnPropertyChanged(nameof(IsTorrentBusy));
    }

    /// <summary>Restores the encrypted Audiobook Bay web session without storing the password.</summary>
    public async Task InitializeAudiobookBayAccountAsync(CancellationToken cancellationToken = default)
    {
        if (_audiobookBayAccountService is null) return;
        try
        {
            var state = await _audiobookBayAccountService.RefreshAsync(false, cancellationToken);
            ApplyAudiobookBayAccountState(state);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _audiobookBayConnected = false;
            _audiobookBayAccountStatus = "Could not restore Audiobook Bay session: " + ex.Message;
            RaiseAudiobookBayAccountState();
        }
    }

    /// <summary>Audiobook Bay sign-in is independent from Audible and Telegram.</summary>
    public async Task ConnectAudiobookBayAsync(CancellationToken cancellationToken = default)
    {
        if (!CanConnectAudiobookBay) return;
        if (_audiobookBayAccountService is null)
        {
            _audiobookBayAccountStatus = "Audiobook Bay sign-in is unavailable on this platform.";
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
            return;
        }
        _audiobookBayBusy = true;
        _audiobookBayAccountStatus = "Connecting to Audiobook Bay…";
        OnPropertyChanged(nameof(AudiobookBayAccountStatus));
        OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
        OnPropertyChanged(nameof(IsAudiobookBayBusy));
        OnPropertyChanged(nameof(AudiobookBayConnectButtonText));
        OnPropertyChanged(nameof(CanConnectAudiobookBay));
        try
        {
            var state = await _audiobookBayAccountService.SignInAsync(
                _audiobookBayUsername, _audiobookBayPassword, cancellationToken);
            ApplyAudiobookBayAccountState(state);
            if (state.IsConnected) _audiobookBayPassword = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { _audiobookBayAccountStatus = "Sign-in failed: " + ex.Message; }
        finally
        {
            _audiobookBayBusy = false;
            OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
            OnPropertyChanged(nameof(IsAudiobookBayBusy));
            OnPropertyChanged(nameof(AudiobookBayConnectButtonText));
            OnPropertyChanged(nameof(CanConnectAudiobookBay));
            OnPropertyChanged(nameof(AudiobookBayPassword));
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
        }
    }

    public async Task DisconnectAudiobookBayAsync(CancellationToken cancellationToken = default)
    {
        _audiobookBayBusy = true;
        OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
        OnPropertyChanged(nameof(IsAudiobookBayBusy));
        OnPropertyChanged(nameof(AudiobookBayConnectButtonText));
        try
        {
            if (_audiobookBayAccountService is not null)
                ApplyAudiobookBayAccountState(await _audiobookBayAccountService.SignOutAsync(cancellationToken));
            else
                ApplyAudiobookBayAccountState(new AudiobookBayAccountState(false, Message: "Not connected"));
            _audiobookBayPassword = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { _audiobookBayAccountStatus = "Could not disconnect: " + ex.Message; }
        finally
        {
            _audiobookBayBusy = false;
            OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
            OnPropertyChanged(nameof(IsAudiobookBayBusy));
            OnPropertyChanged(nameof(AudiobookBayConnectButtonText));
            OnPropertyChanged(nameof(AudiobookBayPassword));
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
        }
    }

    private void ApplyAudiobookBayAccountState(AudiobookBayAccountState state)
    {
        _audiobookBayConnected = state.IsConnected;
        if (state.IsConnected) _audiobookBaySignInShown = false;
        if (!string.IsNullOrWhiteSpace(state.Username)) _audiobookBayUsername = state.Username;
        _audiobookBayAccountStatus = state.IsConnected ? "Connected" : state.Message ?? "Not connected";
        RaiseAudiobookBayAccountState();
    }

    private void RaiseAudiobookBayAccountState()
    {
        OnPropertyChanged(nameof(AudiobookBayUsername));
        OnPropertyChanged(nameof(IsAudiobookBayConnected));
        OnPropertyChanged(nameof(IsAudiobookBayNotConnected));
        OnPropertyChanged(nameof(ShowAudiobookBaySignIn));
        OnPropertyChanged(nameof(CanOfferAudiobookBaySignIn));
        OnPropertyChanged(nameof(AudiobookBayAccountStatus));
        OnPropertyChanged(nameof(CanSearchAudiobookBay));
    }

    public async Task SearchAudiobookBayAsync(CancellationToken cancellationToken = default)
    {
        if (!_audiobookBayConnected) await EnsureAudiobookBayConnectedAsync();
        if (!CanSearchAudiobookBay) return;
        await LoadAudiobookBayResultsAsync(_audiobookBaySearchText.Trim(), cancellationToken);
    }

    /// <summary>Stops whatever Latest/Search is loading and empties both the cards and the page bar, so the two tabs never share leftovers.</summary>
    public void ResetAudiobookBayBrowse()
    {
        _audiobookBayBrowseCts?.Cancel();
        _audiobookBayBrowseCts?.Dispose();
        _audiobookBayBrowseCts = null;
        Interlocked.Increment(ref _audiobookBayResultsGeneration);
        _audiobookBayBusy = false;
        _audiobookBayActiveQuery = string.Empty;
        _audiobookBayNextPageNumber = null;
        _audiobookBayPendingListings.Clear();
        _audiobookBayCurrentPage = 1;
        _audiobookBayLastPage = 1;
        AudiobookBaySearchResults.Clear();
        AudiobookBayPageButtons.Clear();
        _audiobookBaySearchStatus = string.Empty;
        OnPropertyChanged(nameof(AudiobookBaySearchStatus));
        OnPropertyChanged(nameof(HasAudiobookBaySearchStatus));
        OnPropertyChanged(nameof(ShowAudiobookBayPagination));
        OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
        OnPropertyChanged(nameof(IsAudiobookBayBusy));
        OnPropertyChanged(nameof(CanSearchAudiobookBay));
        OnPropertyChanged(nameof(CanLoadMoreAudiobookBay));
        OnPropertyChanged(nameof(AudiobookBayResultsHeading));
        OnPropertyChanged(nameof(AudiobookBayResultsSubtitle));
    }

    private async Task LoadAudiobookBayResultsAsync(string query, CancellationToken cancellationToken)
    {
        ResetAudiobookBayBrowse();
        _audiobookBayBrowseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Interlocked.Increment(ref _audiobookBayResultsGeneration);
        Interlocked.Exchange(ref _audiobookBayEnrichFailures, 0);

        _audiobookBayActiveQuery = query;
        _audiobookBayNextPageNumber = null;
        _audiobookBayCurrentPage = 1;
        _audiobookBayLastPage = 1;
        AudiobookBaySearchResults.Clear();
        AudiobookBayPageButtons.Clear();
        OnPropertyChanged(nameof(ShowAudiobookBayPagination));
        await LoadAudiobookBayPageAsync(1, append: false, _audiobookBayBrowseCts.Token);
    }

    public async Task LoadMoreAudiobookBayAsync(CancellationToken cancellationToken = default)
    {
        if (!CanLoadMoreAudiobookBay) return;
        // A batch can end with unconsumed listings from the final source page.
        // Use page zero as a sentinel in that case: the loader drains its pending
        // queue first and will not issue a request for source page zero.
        var nextPage = _audiobookBayNextPageNumber ?? 0;
        var token = _audiobookBayBrowseCts?.Token ?? cancellationToken;
        await LoadAudiobookBayPageAsync(nextPage, append: true, token);
    }

    /// <summary>A slow or dropped connection (including Android's connect timeout) must never crash the app; it only ends this load.</summary>
    private async Task LoadAudiobookBayPageAsync(int pageNumber, bool append, CancellationToken cancellationToken)
    {
        try { await LoadAudiobookBayPageCoreAsync(pageNumber, append, cancellationToken); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Audiobook Bay load failed: " + ex.GetType().Name + ": " + ex.Message);
            _audiobookBaySearchStatus = "Could not load. Check your connection and try again.";
            OnPropertyChanged(nameof(AudiobookBaySearchStatus));
            OnPropertyChanged(nameof(HasAudiobookBaySearchStatus));
        }
    }

    private async Task LoadAudiobookBayPageCoreAsync(int pageNumber, bool append, CancellationToken cancellationToken)
    {
        if (_audiobookBayBusy || cancellationToken.IsCancellationRequested) return;
        var generation = Volatile.Read(ref _audiobookBayResultsGeneration);
        _audiobookBayBusy = true;
        _audiobookBaySearchStatus = pageNumber == 1
            ? (_audiobookBayActiveQuery.Length == 0 ? "Loading latest Audiobook Bay releases…" : "Searching Audiobook Bay…")
            : "Loading more audiobooks…";
        OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
        OnPropertyChanged(nameof(IsAudiobookBayBusy));
        OnPropertyChanged(nameof(AudiobookBayConnectButtonText));
        OnPropertyChanged(nameof(CanSearchAudiobookBay));
        OnPropertyChanged(nameof(CanLoadMoreAudiobookBay));
        OnPropertyChanged(nameof(AudiobookBaySearchStatus));

        try
        {
            if (_audiobookBayCatalogue is null)
                throw new InvalidOperationException("Audiobook Bay search is unavailable on this platform.");

            if (!append)
            {
                AudiobookBaySearchResults.Clear();
                _audiobookBayPendingListings.Clear();
            }

            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            RefreshTorrentBooks(_allBooks);

            const int CardsPerBatch = 20;
            const int MaximumSourcePagesPerBatch = 5;
            var seen = new HashSet<string>(AudiobookBaySearchResults.Select(x => x.DetailsUrl), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var nextSourcePage = pageNumber;
            var sourcePagesLoaded = 0;

            while (added < CardsPerBatch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != Volatile.Read(ref _audiobookBayResultsGeneration)) return;

                if (_audiobookBayPendingListings.Count == 0)
                {
                    if (nextSourcePage < 1 || sourcePagesLoaded >= MaximumSourcePagesPerBatch) break;
                    AudiobookBaySearchPage page;
                    try
                    {
                        page = await _audiobookBayCatalogue.SearchPageAsync(_audiobookBayActiveQuery, nextSourcePage, cancellationToken);
                    }
                    catch (Exception ex) when ((ex is HttpRequestException or InvalidOperationException) && _audiobookBayAccountService is not null)
                    {
                        await EnsureAudiobookBayConnectedAsync(force: true);
                        page = await _audiobookBayCatalogue.SearchPageAsync(_audiobookBayActiveQuery, nextSourcePage, cancellationToken);
                    }
                    if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _audiobookBayResultsGeneration)) return;
                    sourcePagesLoaded++;
                    foreach (var listing in page.Books)
                        if (!string.IsNullOrWhiteSpace(listing.DetailsUrl) && seen.Add(listing.DetailsUrl))
                            _audiobookBayPendingListings.Enqueue(listing);
                    nextSourcePage = page.NextPageNumber is int next && next > nextSourcePage ? next : 0;
                    if (_audiobookBayPendingListings.Count == 0 && nextSourcePage == 0) break;
                    continue;
                }

                var item = _audiobookBayPendingListings.Dequeue();
                _audiobookBaySearchStatus = $"Loading audiobook {added + 1} of {CardsPerBatch}…";
                OnPropertyChanged(nameof(AudiobookBaySearchStatus));
                var ready = await LoadAudiobookBayCardAsync(item, cancellationToken);
                if (ready is null) continue;
                if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _audiobookBayResultsGeneration)) return;
                AudiobookBaySearchResults.Add(ready with { IsAdded = FindAudiobookBayEntry(_allBooks, ready) is not null });
                added++;
            }

            _audiobookBayNextPageNumber = nextSourcePage > 0 ? nextSourcePage : null;
            _audiobookBayCurrentPage = pageNumber;
            _audiobookBayLastPage = Math.Max(pageNumber, _audiobookBayNextPageNumber ?? pageNumber);
            _audiobookBaySearchStatus = AudiobookBaySearchResults.Count == 0
                ? (_audiobookBayActiveQuery.Length == 0 ? "No recent releases were found." : "No matching audiobooks found. Try another title or author.")
                : CanLoadMoreAudiobookBay || _audiobookBayPendingListings.Count > 0
                    ? $"{AudiobookBaySearchResults.Count} audiobooks loaded · scroll for more"
                    : $"Showing all {AudiobookBaySearchResults.Count} available audiobook(s).";
            OnPropertyChanged(nameof(AudiobookBayResultsHeading));
            OnPropertyChanged(nameof(AudiobookBayResultsSubtitle));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _audiobookBaySearchStatus = "Could not load Audiobook Bay results: " + ex.Message;
            _audiobookBayNextPageNumber = null;
            _audiobookBayPendingListings.Clear();
        }
        finally
        {
            if (generation == Volatile.Read(ref _audiobookBayResultsGeneration))
            {
                _audiobookBayBusy = false;
                OnPropertyChanged(nameof(AudiobookBayControlsEnabled));
                OnPropertyChanged(nameof(IsAudiobookBayBusy));
                OnPropertyChanged(nameof(AudiobookBayConnectButtonText));
                OnPropertyChanged(nameof(CanSearchAudiobookBay));
                OnPropertyChanged(nameof(CanLoadMoreAudiobookBay));
                OnPropertyChanged(nameof(AudiobookBaySearchStatus));
                OnPropertyChanged(nameof(HasAudiobookBaySearchStatus));
                OnPropertyChanged(nameof(AudiobookBayResultsHeading));
                OnPropertyChanged(nameof(AudiobookBayResultsSubtitle));
                AudiobookBayPageLoaded?.Invoke();
            }
        }
    }

    /// <summary>When true (the app default) a search card only appears once its cover is ready.</summary>
    public bool RequireAudiobookBayCovers { get; set; } = true;

    /// <summary>Full details and a validated cover for one listing; null when the cover cannot be had (the card is then skipped).</summary>
    private async Task<AudiobookBayBook?> LoadAudiobookBayCardAsync(AudiobookBayBook listing, CancellationToken cancellationToken)
    {
        if (_audiobookBayCatalogue is null) return null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var details = await _audiobookBayCatalogue.GetDetailsAsync(listing, limit.Token);
                if (RequireAudiobookBayCovers && (string.IsNullOrWhiteSpace(details.CoverPath) || !File.Exists(details.CoverPath)))
                    details = await CacheAudiobookBayCoverAsync(details, limit.Token);
                if (!RequireAudiobookBayCovers || (!string.IsNullOrWhiteSpace(details.CoverPath) && File.Exists(details.CoverPath))) return details;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (attempt == 1) DiagnosticLog.Write("Audiobook Bay card skipped: " + ex.GetType().Name);
            }
        }
        return null;
    }

    /// <summary>
    /// Loads the full listing fields into a visible search card without making the user
    /// open each result. The two-request gate keeps metadata scraping from flooding ABB.
    /// </summary>
    private async Task EnrichAudiobookBayResultAsync(
        AudiobookBayBook listing, int generation, CancellationToken cancellationToken)
    {
        if (_audiobookBayCatalogue is null || Volatile.Read(ref _audiobookBayEnrichFailures) >= 6) return;
        var entered = false;
        try
        {
            await AudiobookBayMetadataGate.WaitAsync(cancellationToken);
            entered = true;
            if (generation != Volatile.Read(ref _audiobookBayResultsGeneration)) return;

            var details = await _audiobookBayCatalogue.GetDetailsAsync(listing, cancellationToken);
            if (string.IsNullOrWhiteSpace(details.CoverPath))
                details = await CacheAudiobookBayCoverAsync(details, cancellationToken);

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (generation != Volatile.Read(ref _audiobookBayResultsGeneration)) return;
                var index = -1;
                for (var i = 0; i < AudiobookBaySearchResults.Count; i++)
                {
                    if (string.Equals(AudiobookBaySearchResults[i].DetailsUrl, listing.DetailsUrl,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }
                if (index < 0) return;

                // Keep the live Added/Adding state if the user tapped the card while
                // the metadata request was still in flight.
                var current = AudiobookBaySearchResults[index];
                AudiobookBaySearchResults[index] = details with
                {
                    IsAdded = current.IsAdded,
                    IsAdding = current.IsAdding
                };
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _audiobookBayEnrichFailures) <= 3)
                DiagnosticLog.Write("Audiobook Bay metadata enrichment failed: " + ex.GetType().Name);
        }
        finally
        {
            if (entered) AudiobookBayMetadataGate.Release();
        }
    }

    private async Task<AudiobookBayBook> CacheAudiobookBayCoverAsync(AudiobookBayBook result, CancellationToken cancellationToken)
    {
        if (_coverArtImportService is null || string.IsNullOrWhiteSpace(result.CoverImageUrl)
            || !Uri.TryCreate(result.CoverImageUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !AudiobookBayAccountService.IsDirectCoverImageUrl(result.CoverImageUrl))
            return result;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 10; Mobile) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Mobile Safari/537.36");
            request.Headers.TryAddWithoutValidation("Referer", "https://audiobookbay.lu/");
            request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/jpeg,image/*;q=0.8");
            using var response = await AudiobookBayCoverHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > CoverArtImportService.DefaultMaximumFileBytes)
                return result;

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var extension = AudiobookBayCoverCheck.ExtensionFor(bytes);
            // Not a real picture (an HTML error page, a one-pixel placeholder or a tiny blurred stand-in): keep the neutral tile.
            if (extension is null || bytes.Length > CoverArtImportService.DefaultMaximumFileBytes
                || !CoverArtImportService.IsSupportedFileName("cover" + extension))
                return result;

            await using var stream = new MemoryStream(bytes);
            var path = await _coverArtImportService.ImportAsync(
                "audiobookbay-search:" + result.Id, "cover" + extension, stream, cancellationToken);
            return result with { CoverPath = path };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return result; }
    }

    public async Task OpenAudiobookBayDetailsAsync(AudiobookBayBook result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        // Open the page straight away with what the card already knows; the fuller details fill in as they arrive.
        _audiobookBayReturnPage = _libraryPage is LibraryPage.UniversalSearch or LibraryPage.AudiobookBaySearch or LibraryPage.AudiobookBayLatest
            ? _libraryPage : LibraryPage.AudiobookBayHome;
        var shown = result with { IsAdded = FindAudiobookBayEntry(_allBooks, result) is not null };
        SelectedAudiobookBayBook = shown;
        AudiobookBayEditedTitle = shown.Title;
        AudiobookBayEditedAuthor = shown.Author;
        AudiobookBayEditedDescription = shown.Description;
        IsAudiobookBayEditMode = false;
        _libraryPage = LibraryPage.AudiobookBayDetails;
        RaiseNavigationState();
        var alreadyFull = !string.IsNullOrWhiteSpace(result.Description) && !string.IsNullOrWhiteSpace(result.MagnetLink + result.InfoHash);
        _ = alreadyFull; // details are always fetched again so the page is complete
        if (_audiobookBayCatalogue is null) return;

        _audiobookBaySearchStatus = "Loading audiobook details…";
        OnPropertyChanged(nameof(AudiobookBaySearchStatus));
        try
        {
            var details = await _audiobookBayCatalogue.GetDetailsAsync(result, cancellationToken);
            if (string.IsNullOrWhiteSpace(details.CoverPath))
                details = await CacheAudiobookBayCoverAsync(details, cancellationToken);
            if (!string.Equals(SelectedAudiobookBayBook?.DetailsUrl, result.DetailsUrl, StringComparison.OrdinalIgnoreCase)) return;
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            RefreshTorrentBooks(_allBooks);
            details = details with { IsAdded = FindAudiobookBayEntry(_allBooks, details) is not null };
            SelectedAudiobookBayBook = details;
            UpdateAudiobookBayResultState(details, false, details.IsAdded);
            AudiobookBayEditedTitle = details.Title;
            AudiobookBayEditedAuthor = details.Author;
            AudiobookBayEditedDescription = details.Description;
            _audiobookBaySearchStatus = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { _audiobookBaySearchStatus = "Could not load audiobook details: " + ex.Message; }
        finally { OnPropertyChanged(nameof(AudiobookBaySearchStatus)); }
    }

    public void BeginAudiobookBayDetailsEdit()
    {
        if (SelectedAudiobookBayBook is null) return;
        AudiobookBayEditedTitle = SelectedAudiobookBayBook.Title;
        AudiobookBayEditedAuthor = SelectedAudiobookBayBook.Author;
        AudiobookBayEditedDescription = SelectedAudiobookBayBook.Description;
        IsAudiobookBayEditMode = true;
    }

    public void SaveAudiobookBayDetailsEdit()
    {
        if (SelectedAudiobookBayBook is null) return;
        SelectedAudiobookBayBook = SelectedAudiobookBayBook with
        {
            Title = string.IsNullOrWhiteSpace(AudiobookBayEditedTitle) ? SelectedAudiobookBayBook.Title : AudiobookBayEditedTitle.Trim(),
            Author = AudiobookBayEditedAuthor.Trim(),
            Description = AudiobookBayEditedDescription.Trim()
        };
        IsAudiobookBayEditMode = false;
    }

    public void CancelAudiobookBayDetailsEdit() => IsAudiobookBayEditMode = false;

    public async Task<Audiobook?> AddAudiobookBayResultAsync(AudiobookBayBook result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_torrentLibrary is null || _audiobookBayCatalogue is null) return null;

        var listingKey = AudiobookBayListingKey(result);
        if (!_audiobookBayAddsInProgress.Add(listingKey))
            return FindAudiobookBayEntry(_allBooks, result);

        UpdateAudiobookBayResultState(result, true, false);
        try
        {
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            var existing = FindAudiobookBayEntry(_allBooks, result);
            if (existing is not null)
            {
                if (!string.Equals(existing.SourceReferenceId, listingKey, StringComparison.OrdinalIgnoreCase))
                {
                    existing = existing with { SourceReferenceId = listingKey };
                    await _repository.UpsertAsync(existing, cancellationToken);
                }
                await RefreshAudiobookBayLibraryStateAsync(cancellationToken);
                UpdateAudiobookBayResultState(result, false, true);
                TorrentStatus = $"“{existing.Title}” is already in your Audiobook Bay library. Tap Download to fetch it.";
                return existing;
            }

            var details = string.IsNullOrWhiteSpace(result.InfoHash)
                ? await _audiobookBayCatalogue.GetDetailsAsync(result, cancellationToken)
                : result;
            if (string.IsNullOrWhiteSpace(details.CoverPath))
                details = await CacheAudiobookBayCoverAsync(details, cancellationToken);
            if (details.InfoHash.Length != 40 || !details.InfoHash.All(Uri.IsHexDigit))
                throw new InvalidDataException("Audiobook Bay did not provide a valid torrent information hash for this title.");

            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            existing = FindAudiobookBayEntry(_allBooks, details);
            if (existing is not null)
            {
                existing = existing with { SourceReferenceId = listingKey };
                await _repository.UpsertAsync(existing, cancellationToken);
                await RefreshAudiobookBayLibraryStateAsync(cancellationToken);
                UpdateAudiobookBayResultState(result, false, true);
                TorrentStatus = $"“{existing.Title}” is already in your Audiobook Bay library. Tap Download to fetch it.";
                return existing;
            }

            var magnet = string.IsNullOrWhiteSpace(details.MagnetLink)
                ? "magnet:?xt=urn:btih:" + details.InfoHash + "&dn=" + Uri.EscapeDataString(details.Title)
                : details.MagnetLink;
            var added = await _torrentLibrary.AddMagnetAsync(magnet, cancellationToken);
            if (!added.Success || string.IsNullOrWhiteSpace(added.AudiobookId))
                throw new InvalidOperationException(added.Message);

            existing = (await _repository.GetBooksAsync(cancellationToken)).FirstOrDefault(b => b.Id == added.AudiobookId);
            var book = new Audiobook(added.AudiobookId, details.Title, details.Author, details.Narrator, string.Empty, "Audiobook Bay")
            {
                SourceReferenceId = listingKey,
                FileSizeBytes = details.FileSizeBytes,
                Description = BuildAudiobookBayDescription(details),
                CoverImageUrl = details.CoverImageUrl,
                CoverImagePath = details.CoverPath
            };
            if (existing is not null)
                book = existing with
                {
                    SourceReferenceId = listingKey,
                    Title = details.Title,
                    Author = details.Author,
                    Narrator = string.IsNullOrWhiteSpace(details.Narrator) ? existing.Narrator : details.Narrator,
                    Description = BuildAudiobookBayDescription(details),
                    CoverImageUrl = details.CoverImageUrl,
                    CoverImagePath = details.CoverPath ?? existing.CoverImagePath,
                    FileSizeBytes = Math.Max(existing.FileSizeBytes, details.FileSizeBytes)
                };

            await _repository.UpsertAsync(book, cancellationToken);
            await RefreshAudiobookBayLibraryStateAsync(cancellationToken);
            UpdateAudiobookBayResultState(details, false, true);
            TorrentStatus = $"Added “{book.Title}” to your Audiobook Bay library. Tap Download to fetch it.";
            return book;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            UpdateAudiobookBayResultState(result, false, IsAudiobookBayResultAdded(result));
            throw;
        }
        catch (Exception ex)
        {
            UpdateAudiobookBayResultState(result, false, IsAudiobookBayResultAdded(result));
            TorrentStatus = "Could not add this audiobook: " + ex.Message;
            return null;
        }
        finally
        {
            _audiobookBayAddsInProgress.Remove(listingKey);
        }
    }

    public async Task<Audiobook?> GetAudiobookBayAddedBookAsync(AudiobookBayBook result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        await RefreshAudiobookBayLibraryStateAsync(cancellationToken);
        var book = FindAudiobookBayEntry(_allBooks, result);
        UpdateAudiobookBayResultState(result, false, book is not null);
        return book;
    }

    private async Task RefreshAudiobookBayLibraryStateAsync(CancellationToken cancellationToken)
    {
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshTorrentBooks(_allBooks);
    }

    private static string AudiobookBayListingKey(AudiobookBayBook result)
        => !string.IsNullOrWhiteSpace(result.Id) ? result.Id.Trim() : result.DetailsUrl.Trim();

    private static Audiobook? FindAudiobookBayEntry(IEnumerable<Audiobook> books, AudiobookBayBook result)
    {
        var key = AudiobookBayListingKey(result);
        var linked = books.FirstOrDefault(book => book.Source == AudiobookSource.Torrent
            && !string.IsNullOrWhiteSpace(book.SourceReferenceId)
            && string.Equals(book.SourceReferenceId, key, StringComparison.OrdinalIgnoreCase));
        if (linked is not null) return linked;
        if (result.InfoHash.Length == 40 && result.InfoHash.All(Uri.IsHexDigit))
        {
            var id = AudiobookIds.ForTorrent(result.InfoHash);
            return books.FirstOrDefault(book => book.Id == id);
        }
        return null;
    }

    private bool IsAudiobookBayResultAdded(AudiobookBayBook result)
        => FindAudiobookBayEntry(_allBooks, result) is not null;

    private void UpdateAudiobookBayResultState(AudiobookBayBook result, bool isAdding, bool isAdded)
    {
        for (var i = 0; i < AudiobookBaySearchResults.Count; i++)
        {
            var item = AudiobookBaySearchResults[i];
            if (!string.Equals(item.Id, result.Id, StringComparison.OrdinalIgnoreCase)) continue;
            var updated = item with { IsAdding = isAdding, IsAdded = isAdded };
            if (item != updated) AudiobookBaySearchResults[i] = updated;
        }

        if (SelectedAudiobookBayBook is { } selected
            && string.Equals(selected.Id, result.Id, StringComparison.OrdinalIgnoreCase))
        {
            SelectedAudiobookBayBook = selected with { IsAdding = isAdding, IsAdded = isAdded };
        }
    }

    private static string BuildAudiobookBayDescription(AudiobookBayBook book)
    {
        // Keep only the publisher's audiobook summary. Language, format, uploader,
        // hashes, trackers and torrent diagnostics belong to metadata/transfer layers.
        return book.Description?.Trim() ?? string.Empty;
    }

    public async Task AddTorrentMagnetAsync(CancellationToken cancellationToken = default)
    {
        if (_torrentLibrary is null || !CanAddTorrentMagnet) return;
        await RunTorrentAddAsync(() => _torrentLibrary.AddMagnetAsync(_torrentMagnetInput, cancellationToken), clearInput: true);
    }

    public async Task AddTorrentFileAsync(string localTorrentFilePath, CancellationToken cancellationToken = default)
    {
        if (_torrentLibrary is null || !CanAddTorrentFile) return;
        await RunTorrentAddAsync(() => _torrentLibrary.AddTorrentFileAsync(localTorrentFilePath, cancellationToken), clearInput: false);
    }

    public void ReportTorrentStatus(string message) => TorrentStatus = message;

    private async Task RunTorrentAddAsync(Func<Task<TorrentAddResult>> add, bool clearInput)
    {
        _torrentBusy = true;
        RaiseTorrentBusy();
        try
        {
            var result = await add();
            TorrentStatus = result.Message;
            if (result.Success)
            {
                if (clearInput) TorrentMagnetInput = string.Empty;
                _allBooks = await _repository.GetBooksAsync();
                ApplyFilter(_allBooks);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TorrentStatus = "Could not add the torrent: " + ex.Message;
        }
        finally
        {
            _torrentBusy = false;
            RaiseTorrentBusy();
        }
    }

    private void RefreshTorrentBooks(IReadOnlyList<Audiobook> source)
    {
        var query = _torrentSearchText.Trim();
        var wanted = source
            .Where(book => book.Source == AudiobookSource.Torrent)
            .Where(book => string.IsNullOrWhiteSpace(query) || book.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(book => book.LastSyncedOrUpdatedUtcTicks)
            .ThenBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Refreshes can arrive from worker threads at the same time; one at a time, and never the same book twice.
        wanted = wanted.DistinctBy(b => b.Id).ToArray();
        // Lists bound to the screen change only on the UI thread; refreshes from worker threads could otherwise show a book twice.
        OnUi(() =>
        {
            ReconcileAudiobookCollection(TorrentBooks, wanted);
        });
        OnPropertyChanged(nameof(HasNoTorrentBooks));
        OnPropertyChanged(nameof(TorrentLibraryEmptyMessage));
        OnPropertyChanged(nameof(CanSyncActiveSource));
        RefreshFreeLibraryBooks(source);
    }
    // ---- Telegram account ----
    private readonly ITelegramAccountService? _telegramAccount;
    private TelegramAccountState _telegramState = new(TelegramLoginStep.NotConfigured);
    private bool _telegramBusy;
    private bool? _telegramConnectionOnline;
    private string _telegramConnectionStatus = "Not checked";
    private string _telegramPhoneInput = string.Empty;
    private string _telegramCodeInput = string.Empty;
    private string _telegramPasswordInput = string.Empty;

    public TelegramLoginStep TelegramStep => _telegramState.Step;
    public bool IsTelegramNotConfigured => TelegramStep == TelegramLoginStep.NotConfigured;
    public bool IsTelegramSignedOut => TelegramStep == TelegramLoginStep.SignedOut;
    public bool IsTelegramAwaitingCode => TelegramStep == TelegramLoginStep.AwaitingCode;
    public bool IsTelegramAwaitingPassword => TelegramStep == TelegramLoginStep.AwaitingPassword;
    public bool IsTelegramSignedIn => TelegramStep == TelegramLoginStep.SignedIn;
    public bool ShowConnectTelegramButton => !IsTelegramSignedIn;
    public bool TelegramControlsEnabled => !_telegramBusy;
    public bool IsTelegramConnectionOnline => _telegramConnectionOnline == true;
    public string TelegramConnectionStatus => _telegramConnectionStatus;
    public bool HasTelegramMessage => !string.IsNullOrWhiteSpace(_telegramState.Message);
    public string TelegramMessage => _telegramState.Message ?? string.Empty;
    public string TelegramPhoneInput { get => _telegramPhoneInput; set { if (_telegramPhoneInput == value) return; _telegramPhoneInput = value; OnPropertyChanged(); } }
    public string TelegramCodeInput { get => _telegramCodeInput; set { if (_telegramCodeInput == value) return; _telegramCodeInput = value; OnPropertyChanged(); } }
    public string TelegramPasswordInput { get => _telegramPasswordInput; set { if (_telegramPasswordInput == value) return; _telegramPasswordInput = value; OnPropertyChanged(); } }

    public string TelegramProfileName => _telegramState.DisplayName ?? "Telegram account";
    public bool HasTelegramUsername => !string.IsNullOrWhiteSpace(_telegramState.Username);
    public string TelegramUsernameLabel => HasTelegramUsername ? "@" + _telegramState.Username : string.Empty;
    public string TelegramInitial => TelegramProfileName.Trim().Length > 0 ? TelegramProfileName.Trim()[..1].ToUpperInvariant() : "T";
    private string? _telegramPhotoPath;
    public string? TelegramPhotoPath { get => _telegramPhotoPath; private set { if (_telegramPhotoPath == value) return; _telegramPhotoPath = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTelegramPhoto)); OnPropertyChanged(nameof(NoTelegramPhoto)); } }
    public bool HasTelegramPhoto => !string.IsNullOrEmpty(_telegramPhotoPath);
    public bool NoTelegramPhoto => !HasTelegramPhoto;
    public string TelegramConnectedSummary => HasTelegramUsername ? $"{TelegramProfileName} · {TelegramUsernameLabel}" : TelegramProfileName;

    private TelegramAccountDetails? _telegramAccountDetails;
    private bool _telegramAccountDetailsLoaded;
    private readonly SemaphoreSlim _telegramAccountDetailsLoadGate = new(1, 1);
    public long TelegramAccountUserId => _telegramAccountDetails?.UserId ?? 0;
    public string TelegramPhoneLabel => string.IsNullOrWhiteSpace(_telegramAccountDetails?.PhoneNumber) ? "Not provided by Telegram" : _telegramAccountDetails.PhoneNumber!;
    public string TelegramBioLabel => string.IsNullOrWhiteSpace(_telegramAccountDetails?.Bio) ? "No bio set" : _telegramAccountDetails.Bio!;
    public string TelegramBirthdayLabel => string.IsNullOrWhiteSpace(_telegramAccountDetails?.Birthday) ? "Not provided" : _telegramAccountDetails.Birthday!;
    public string TelegramServerLabel => string.IsNullOrWhiteSpace(_telegramAccountDetails?.ServerIpAddress)
        ? "Telegram-managed session"
        : MaskTelegramIpAddress(_telegramAccountDetails.ServerIpAddress!);
    public string TelegramServerSummary => string.IsNullOrWhiteSpace(_telegramAccountDetails?.ServerIpAddress)
        ? "Server: Telegram network"
        : "Server: " + MaskTelegramIpAddress(_telegramAccountDetails.ServerIpAddress!);
    public string TelegramLoginLocationLabel => string.IsNullOrWhiteSpace(_telegramAccountDetails?.LoginLocation)
        ? "Location unavailable"
        : _telegramAccountDetails.LoginLocation!;
    public string TelegramLoginLocationSummary => string.IsNullOrWhiteSpace(_telegramAccountDetails?.LoginLocation)
        ? "Location unavailable"
        : _telegramAccountDetails.LoginLocation!;
    public string TelegramLoggedInLabel => _telegramAccountDetails?.LoggedInAt is { } loggedIn && loggedIn.Year > 1970
        ? loggedIn.ToLocalTime().ToString("dd MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)
        : "Login time unavailable";
    public string TelegramSessionDeviceLabel
    {
        get
        {
            var details = _telegramAccountDetails;
            var operatingSystem = string.Join(" ", new[] { details?.Platform, details?.SystemVersion }
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
            var device = string.Join(" · ", new[] { operatingSystem, details?.DeviceModel }
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
            return string.IsNullOrWhiteSpace(device) ? "Device information unavailable" : device;
        }
    }
    public string TelegramOnlineLabel => IsTelegramConnectionOnline ? "online" : IsTelegramSignedIn ? "connected" : "offline";

    private static string MaskTelegramIpAddress(string ip)
    {
        var parts = ip.Split('.');
        if (parts.Length == 4) return string.Join('.', parts.Take(3)) + ".xxx";
        var colon = ip.IndexOf(':');
        return colon >= 0 ? ip[..Math.Min(ip.Length, Math.Max(4, colon + 5))] + "…" : "Server information available";
    }

    public async Task LoadTelegramAccountDetailsAsync(CancellationToken cancellationToken = default)
    {
        if (_telegramAccount is null || !IsTelegramSignedIn) return;
        await _telegramAccountDetailsLoadGate.WaitAsync(cancellationToken);
        try
        {
            if (_telegramAccountDetailsLoaded || !IsTelegramSignedIn) return;
            var details = await _telegramAccount.GetAccountDetailsAsync(cancellationToken);
            if (!IsTelegramSignedIn) return;
            _telegramAccountDetails = details;
            _telegramAccountDetailsLoaded = true;
            OnUi(() =>
            {
                foreach (var property in new[]
                {
                    nameof(TelegramAccountUserId), nameof(TelegramPhoneLabel), nameof(TelegramBioLabel),
                    nameof(TelegramBirthdayLabel), nameof(TelegramServerLabel), nameof(TelegramServerSummary),
                    nameof(TelegramLoginLocationLabel), nameof(TelegramLoginLocationSummary), nameof(TelegramLoggedInLabel),
                    nameof(TelegramSessionDeviceLabel), nameof(TelegramOnlineLabel)
                }) OnPropertyChanged(property);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("telegram account details load failed: " + ex.GetType().Name);
        }
        finally
        {
            _telegramAccountDetailsLoadGate.Release();
        }
    }

    private async Task LoadTelegramPhotoAsync()
    {
        if (_telegramAccount is null) return;
        try
        {
            var path = await Task.Run(() => _telegramAccount.GetProfilePhotoPathAsync());
            TelegramPhotoPath = path;
        }
        catch (Exception) { }
    }

    public string TelegramAccountStatus => TelegramStep switch
    {
        TelegramLoginStep.NotConfigured => "Telegram is not configured in this build.",
        TelegramLoginStep.SignedIn => _telegramConnectionOnline == false ? "Signed in, but not reachable right now. Tap Sync to reconnect." : "Connected",
        TelegramLoginStep.AwaitingCode => "Enter the code Telegram sent you.",
        TelegramLoginStep.AwaitingPassword => "Enter your Telegram two-step verification password.",
        _ => "Not connected. Sign in with your phone number."
    };

    private void ApplyTelegramState(TelegramAccountState state)
    {
        _telegramState = state;
        if (state.Step != TelegramLoginStep.SignedIn)
        {
            _telegramConnectionOnline = false;
            _telegramConnectionStatus = state.Step == TelegramLoginStep.NotConfigured ? "Not configured" : "Disconnected";
        }
        if (state.AccountChanged)
        {
            _telegramAccountDetails = null;
            _telegramAccountDetailsLoaded = false;
            _ = ForgetPreviousTelegramAccountAsync();
        }
        if (state.Step == TelegramLoginStep.SignedIn)
        {
            if (_telegramConnectionOnline == false && state.Message is null) _telegramConnectionOnline = null;
            StartTelegramKeepAlive();
        }
        if (state.Step != TelegramLoginStep.AwaitingCode) TelegramCodeInput = string.Empty;
        if (state.Step != TelegramLoginStep.AwaitingPassword) TelegramPasswordInput = string.Empty;
        if (state.Step == TelegramLoginStep.SignedIn) TelegramPhoneInput = string.Empty;
        foreach (var name in new[]
        {
            nameof(TelegramStep), nameof(ShowAddAccountButton), nameof(IsTelegramNotConfigured), nameof(IsTelegramSignedOut), nameof(IsTelegramAwaitingCode),
            nameof(IsTelegramConnectionOnline), nameof(TelegramConnectionStatus),
            nameof(IsTelegramAwaitingPassword), nameof(IsTelegramSignedIn), nameof(ShowConnectTelegramButton),
            nameof(HasTelegramMessage), nameof(TelegramMessage), nameof(TelegramAccountStatus), nameof(TelegramLibraryEmptyMessage),
            nameof(CanChooseTelegramChats), nameof(CanScanTelegram), nameof(CanSyncActiveSource),
            nameof(TelegramProfileName), nameof(HasTelegramUsername), nameof(TelegramUsernameLabel), nameof(TelegramInitial),
            nameof(TelegramConnectedSummary), nameof(TelegramAccountUserId), nameof(TelegramPhoneLabel),
            nameof(TelegramBioLabel), nameof(TelegramBirthdayLabel), nameof(TelegramServerLabel),
            nameof(TelegramServerSummary), nameof(TelegramLoginLocationLabel), nameof(TelegramLoginLocationSummary),
            nameof(TelegramLoggedInLabel), nameof(TelegramSessionDeviceLabel), nameof(TelegramOnlineLabel)
        }) OnPropertyChanged(name);
        if (state.Step == TelegramLoginStep.SignedIn) _ = LoadTelegramPhotoAsync();
        else
        {
            _telegramAccountDetails = null;
            _telegramAccountDetailsLoaded = false;
            TelegramPhotoPath = null;
        }
    }

    private async Task RunTelegramAsync(Func<ITelegramAccountService, Task<TelegramAccountState>> action)
    {
        if (_telegramAccount is null || _telegramBusy) return;
        _telegramBusy = true;
        OnPropertyChanged(nameof(TelegramControlsEnabled));
        try { ApplyTelegramState(await action(_telegramAccount)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ApplyTelegramState(_telegramState with { Message = TelegramErrorMessages.Describe(ex) });
        }
        finally
        {
            _telegramBusy = false;
            OnPropertyChanged(nameof(TelegramControlsEnabled));
        }
    }

    public Task TelegramStartLoginAsync() => RunTelegramAsync(s => s.StartLoginAsync(TelegramPhoneInput));
    public Task TelegramSubmitCodeAsync() => RunTelegramAsync(s => s.SubmitCodeAsync(TelegramCodeInput));
    public Task TelegramResendCodeAsync() => RunTelegramAsync(s => s.ResendCodeAsync());
    public Task TelegramSubmitPasswordAsync() => RunTelegramAsync(s => s.SubmitPasswordAsync(TelegramPasswordInput));
    public Task TelegramSignOutAsync() => RunTelegramAsync(s => s.SignOutAsync());

    /// <summary>Abandons a half-finished login (wrong number, no code) and returns to the phone step.</summary>
    public void TelegramCancelLogin() => _ = RunTelegramAsync(s => s.SignOutAsync());

    private async Task LoadTelegramStateAsync(CancellationToken cancellationToken)
    {
        if (_telegramAccount is null) return;
        try
        {
            var state = await Task.Run(() => _telegramAccount.GetStateAsync(cancellationToken), cancellationToken);
            ApplyTelegramState(state);
            if (state.Step == TelegramLoginStep.SignedIn)
                await LoadTelegramAccountDetailsAsync(cancellationToken);
            if (_telegramCatalogue is not null)
            {
                _telegramSelectedCount = await _telegramCatalogue.SelectedCountAsync(cancellationToken);
                RaiseTelegramScanState();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ApplyTelegramState(new TelegramAccountState(TelegramLoginStep.SignedOut)); }
    }

    // ---- Telegram chats and scan ----
    private readonly TelegramCatalogueService? _telegramCatalogue;
    private bool _isTelegramScanning;
    private bool _isTelegramChatPickerOpen;
    private int _telegramSelectedCount;
    private string _telegramScanStatus = string.Empty;
    public ObservableCollection<TelegramChatItem> TelegramChats { get; } = [];

    public bool CanChooseTelegramChats => IsTelegramSignedIn && _telegramCatalogue is not null;
    public bool CanScanTelegram => CanChooseTelegramChats && !_isTelegramScanning && _telegramSelectedCount > 0;
    public bool IsTelegramScanning => _isTelegramScanning;
    public bool IsTelegramChatPickerOpen { get => _isTelegramChatPickerOpen; private set { if (_isTelegramChatPickerOpen == value) return; _isTelegramChatPickerOpen = value; OnPropertyChanged(); } }
    public bool HasTelegramScanStatus => !string.IsNullOrWhiteSpace(_telegramScanStatus);
    public string TelegramScanStatus { get => _telegramScanStatus; private set { if (_telegramScanStatus == value) return; _telegramScanStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTelegramScanStatus)); } }
    public string TelegramSelectedLabel => _telegramSelectedCount == 0 ? "No channels or groups chosen yet" : _telegramSelectedCount == 1 ? "1 channel or group chosen" : $"{_telegramSelectedCount} channels and groups chosen";

    private void RaiseTelegramScanState()
    {
        OnPropertyChanged(nameof(CanChooseTelegramChats));
        OnPropertyChanged(nameof(CanScanTelegram));
        OnPropertyChanged(nameof(CanSyncActiveSource));
        OnPropertyChanged(nameof(IsTelegramScanning));
        OnPropertyChanged(nameof(TelegramSelectedLabel));
        OnPropertyChanged(nameof(TelegramLibraryEmptyMessage));
    }

    public async Task OpenTelegramChatPickerAsync()
    {
        if (_telegramCatalogue is null) return;
        try
        {
            TelegramScanStatus = "Loading your channels and groups…";
            var chats = await _telegramCatalogue.RefreshChatsAsync();
            TelegramChats.Clear();
            foreach (var (chat, selected) in chats)
                TelegramChats.Add(new TelegramChatItem(chat.Id, chat.Title, chat.Kind) { IsSelected = selected, HasAudio = chat.HasAudio, CanPost = chat.CanPost });
            RefreshVisibleTelegramChats();
            _telegramSelectedCount = TelegramChats.Count(c => c.IsSelected);
            TelegramScanStatus = chats.Count == 0 ? "No channels or groups found in this Telegram account." : string.Empty;
            IsTelegramChatPickerOpen = true;
            RaiseTelegramScanState();
            _ = LoadTelegramAvatarsAsync(TelegramChats.ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramScanStatus = TelegramErrorMessages.Describe(ex.Message);
        }
    }

    private static string TelegramAvatarDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "telegram", "avatars");

    /// <summary>Fills in the picture of each channel or group one at a time; pictures are kept on the device.</summary>
    private async Task LoadTelegramAvatarsAsync(IReadOnlyList<TelegramChatItem> items)
    {
        if (_telegramCatalogue is null) return;
        try
        {
            foreach (var item in items)
            {
                if (!IsTelegramChatPickerOpen && !TelegramChats.Contains(item)) break;
                var path = await Task.Run(() => _telegramCatalogue.GetChatAvatarAsync(item.Id, TelegramAvatarDirectory));
                if (path is not null) item.AvatarPath = path;
            }
        }
        catch (Exception) { }
    }

    public void CloseTelegramChatPicker() => IsTelegramChatPickerOpen = false;

    public async Task ToggleTelegramChatAsync(TelegramChatItem item)
    {
        if (_telegramCatalogue is null) return;
        item.IsSelected = !item.IsSelected;
        _telegramSelectedCount = TelegramChats.Count(c => c.IsSelected);
        await _telegramCatalogue.SetSelectedAsync(item.Id, item.IsSelected);
        RaiseTelegramScanState();
    }

    public async Task ScanTelegramAsync(CancellationToken cancellationToken = default)
        => await ScanTelegramCoreAsync(cancellationToken);

    private async Task<SourceSyncOutcome> ScanTelegramCoreAsync(CancellationToken cancellationToken)
    {
        if (_telegramAccount is not null && IsTelegramSignedIn)
        {
            _telegramConnectionStatus = "Reconnecting to Telegram…";
            OnPropertyChanged(nameof(TelegramConnectionStatus));
            try
            {
                _telegramConnectionOnline = await _telegramAccount.CheckConnectionAsync(cancellationToken);
                _telegramConnectionStatus = _telegramConnectionOnline == true ? "Connected" : "Connection unavailable — tap Sync to retry";
                if (_telegramConnectionOnline != true)
                {
                    // Telegram may have ended the login: the Account tab must then say so instead of "Connected".
                    var latest = await _telegramAccount.GetStateAsync(cancellationToken);
                    if (latest.Step != TelegramLoginStep.SignedIn)
                    {
                        ApplyTelegramState(latest with { Message = "The saved Telegram login on this device could not be restored. Connect Telegram again in Account." });
                        _telegramConnectionStatus = "Disconnected";
                    }
                    else if (!string.IsNullOrWhiteSpace(latest.Message))
                        _telegramConnectionStatus = latest.Message;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { _telegramConnectionOnline = false; _telegramConnectionStatus = "Connection unavailable — tap Sync to retry"; }
            OnPropertyChanged(nameof(IsTelegramConnectionOnline));
            OnPropertyChanged(nameof(TelegramConnectionStatus));
            if (_telegramConnectionOnline != true)
            {
                TelegramScanStatus = _telegramConnectionStatus;
                return new SourceSyncOutcome(false, TelegramScanStatus);
            }
        }
        if (_telegramAccount is not null && IsTelegramSignedIn)
        {
            // Sync for Telegram only keeps the connection alive (or restores it). Files are picked per channel.
            TelegramScanStatus = "Telegram is connected.";
            return new SourceSyncOutcome(true, TelegramScanStatus);
        }
        if (_telegramCatalogue is null || !CanScanTelegram) return new SourceSyncOutcome(true, string.Empty, Skipped: true);
        _isTelegramScanning = true;
        RaiseTelegramScanState();
        try
        {
            var progress = new Progress<TelegramScanProgress>(p => TelegramScanStatus = p.Note
                ?? $"Scanning {p.ChatTitle} ({p.ChatsDone + 1} of {p.ChatsTotal}): {p.MessagesScanned:N0} messages read, {p.BooksFound} books found.");
            var result = await Task.Run(() => _telegramCatalogue.ScanAsync(progress, cancellationToken), cancellationToken);
            try { await CreateReconciler().RunAsync(cancellationToken, [AudiobookSource.Telegram]); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* matching is a bonus; the scan itself succeeded */ }
            await ReloadAsync(cancellationToken);
            TelegramScanStatus = result.Message ?? (result.Incomplete
                ? $"Found {result.BooksFound} books so far. Scan again to continue."
                : $"Found {result.BooksFound} books" + (result.NeedsReview > 0 ? $" ({result.NeedsReview} need review)." : "."));
            return new SourceSyncOutcome(true, TelegramScanStatus);
        }
        catch (OperationCanceledException)
        {
            TelegramScanStatus = "Scan stopped. It will continue where it left off.";
            if (cancellationToken.IsCancellationRequested) throw;
            return new SourceSyncOutcome(false, TelegramScanStatus);
        }
        catch (Exception ex)
        {
            TelegramScanStatus = TelegramErrorMessages.Describe(ex.Message);
            return new SourceSyncOutcome(false, TelegramScanStatus);
        }
        finally
        {
            _isTelegramScanning = false;
            RaiseTelegramScanState();
        }
    }

    // ---- Per-source sync: each tab's Sync icon only touches its own source ----
    private bool _isTorrentChecking;

    private LocalMediaReconciler CreateReconciler() => new(_repository, async token =>
    {
        var sets = new Dictionary<string, SourceFileSet>();
        if (_telegramCatalogue is not null)
            foreach (var (id, set) in await _telegramCatalogue.GetFileSetsAsync(token)) sets[id] = set;
        if (_torrentLibrary is not null)
            foreach (var (id, set) in await _torrentLibrary.GetFileSetsAsync(token)) sets[id] = set;
        return sets;
    });

    /// <summary>Torrent tab sync: reuse audio already on this device for torrent cards that match it clearly.</summary>
    public async Task SyncTorrentsAsync(CancellationToken cancellationToken = default)
    {
        if (!CanSyncTorrents) return;
        _isTorrentChecking = true;
        OnPropertyChanged(nameof(CanSyncActiveSource));
        try
        {
            var result = await CreateReconciler().RunAsync(cancellationToken, [AudiobookSource.Torrent]);
            await ReloadAsync(cancellationToken);
            TorrentStatus = result.Linked == 0 && result.NeedsReview == 0
                ? "Checked. No torrent matches a book already on this device."
                : $"{result.Linked} matched to files already on this device" + (result.NeedsReview > 0 ? $", {result.NeedsReview} need review." : ".");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { TorrentStatus = "Could not check: " + ex.Message; }
        finally
        {
            _isTorrentChecking = false;
            OnPropertyChanged(nameof(CanSyncActiveSource));
        }
    }

    public bool CanSyncTorrents => _torrentLibrary is not null && !_isTorrentChecking && TorrentBooks.Count > 0;

    public bool HasNoTelegramBooks => TelegramBooks.Count == 0;
    /// <summary>Each tab has its own Sync: Audible metadata, the Telegram scan, or the torrent file check.</summary>
    public bool CanSyncActiveSource => IsAudibleSourceSelected ? CanSync : IsTelegramSourceSelected ? (CanChooseTelegramChats && !_isTelegramScanning) : CanSyncTorrents;
    public string TelegramLibraryEmptyMessage => !string.IsNullOrWhiteSpace(_telegramSearchText)
        ? "No Telegram books match your search."
        : IsTelegramSignedIn
            ? (_telegramSelectedCount == 0
                ? "Telegram is connected. Choose the channels and groups that hold your audiobooks, then tap Sync."
                : "Telegram is connected. Tap Sync to scan your chosen channels and groups for audiobooks.")
            : "Connect Telegram to bring audiobooks from your channels and groups into this library.";

    public bool IsLibrarySearchOpen
    {
        get => _isLibrarySearchOpen;
        private set { if (_isLibrarySearchOpen == value) return; _isLibrarySearchOpen = value; OnPropertyChanged(); }
    }

    /// <summary>Search text of whichever source tab is showing; each tab keeps its own text.</summary>
    public string ActiveLibrarySearchText
    {
        get => IsFreeLibrarySourceSelected ? _freeLibrarySearchText : AudibleSearchText;
        set
        {
            if (IsFreeLibrarySourceSelected)
            {
                var nextValue = value ?? string.Empty;
                if (_freeLibrarySearchText == nextValue) return;
                _freeLibrarySearchText = nextValue;
                OnPropertyChanged();
                if (_allBooks.Count < 256)
                    RefreshFreeLibraryBooks(_allBooks);
                else
                    _ = ApplyDebouncedFreeLibrarySearchAsync(nextValue);
                return;
            }

            AudibleSearchText = value;
            OnPropertyChanged();
        }
    }

    public void SelectLibrarySource(int index)
    {
        index = Math.Clamp(index, 0, 1);
        if (_librarySourceIndex == index) return;
        _librarySourceIndex = index;
        _fabScrolledAway = false; // Audible, Telegram and Audiobook Bay each start with the button showing
        RaiseFabState();
        OnPropertyChanged(nameof(IsAudibleSourceSelected));
        OnPropertyChanged(nameof(IsFreeLibrarySourceSelected));
        OnPropertyChanged(nameof(IsTelegramSourceSelected));
        OnPropertyChanged(nameof(IsAudiobookBaySourceSelected));
        OnPropertyChanged(nameof(IsTorrentSourceSelected));
        OnPropertyChanged(nameof(CanSyncActiveSource));
        OnPropertyChanged(nameof(ActiveLibrarySearchText));
    }

    public void ToggleLibrarySearch()
    {
        if (IsLibrarySearchOpen)
        {
            IsLibrarySearchOpen = false;
            ActiveLibrarySearchText = string.Empty;
        }
        else IsLibrarySearchOpen = true;
    }

    private static void OnUi(Action action)
    {
        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) action();
        else Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }

    private void RefreshTelegramBooks(IReadOnlyList<Audiobook> source)
    {
        var query = _telegramSearchText.Trim();
        var wanted = source
            .Where(book => book.Source == AudiobookSource.Telegram)
            .Where(book => string.IsNullOrWhiteSpace(query)
                || book.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || book.Author.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(book => book.NewestFirstTicks)
            .ThenBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        wanted = wanted.DistinctBy(b => b.Id).ToArray();
        // Lists bound to the screen change only on the UI thread; refreshes from worker threads could otherwise show a book twice.
        OnUi(() =>
        {
            var same = TelegramBooks.Count == wanted.Length && TelegramBooks.Select((b, i) => b == wanted[i]).All(x => x);
            if (same) return;
            TelegramBooks.Clear();
            foreach (var book in wanted) TelegramBooks.Add(book);
        });
        OnPropertyChanged(nameof(HasNoTelegramBooks));
        OnPropertyChanged(nameof(TelegramLibraryEmptyMessage));
        RefreshFreeLibraryBooks(source);
    }

    public bool IsHomeNavigationSelected => _selectedTabIndex == 0;
    public bool IsHomeBrandingVisible => IsHomeTab;
    public bool IsHomeTab => _selectedTabIndex == 0 && !_isTelegramUploadVisible && !_isHomeSearchVisible && !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsHomeSearchVisible => _selectedTabIndex == 0 && !_isTelegramUploadVisible && _isHomeSearchVisible && !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsAudibleLibraryTab => _selectedTabIndex == 1 && !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsAudibleAccountTab => _selectedTabIndex == 2 && !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsSettingsTab => _selectedTabIndex == 3 && !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsSettingsHomeVisible => IsSettingsTab && !_isDownloadsPageVisible && string.IsNullOrEmpty(_settingsSubPage);
    public bool IsPlayerSettingsPageVisible => IsSettingsTab && _settingsSubPage == "player" && !_isDownloadsPageVisible;
    public bool IsDownloadSettingsPageVisible => IsSettingsTab && _settingsSubPage == "download" && !_isDownloadsPageVisible;
    public bool IsQueuePickerVisible => _isQueuePickerVisible;
    public bool IsDownloadsPageVisible => IsSettingsTab && _isDownloadsPageVisible && !IsFullPlayerVisible && !IsChaptersVisible;
    public bool IsQueueRemovalConfirmationVisible => _isQueueRemovalConfirmationVisible;
    public string? PendingQueueRemovalId => _pendingQueueRemovalId;
    public string QueueRemovalConfirmationMessage => _queueRemovalConfirmationMessage;
    public bool IsFullPlayerVisible => _isFullPlayerVisible;
    public bool IsChaptersVisible => _isChaptersVisible;
    public bool IsBookDetailsVisible => _isBookDetailsVisible;
    public Audiobook? DetailBook => _detailBook;
    public string DetailBookSourceStateLabel => _detailBook?.SourceStateLabel ?? string.Empty;
    public bool HasDetailBookSourceStateLabel => _detailBook?.HasSourceStateLabel == true;
    /// <summary>Imported books can be edited or removed; downloaded Audible books only play and show info.</summary>
    public bool IsMenuBookOwned => _menuBook is not null && !_menuBook.IsProviderCatalogueEntry;
    public bool DetailCanPlay => _detailBook?.IsAudioFileAvailable == true;
    public bool DetailAudioFileMissing => _detailBook is { AudioFilePath: not null } && !_detailBook.IsAudioFileAvailable;
    public bool IsDetailPlayFabVisible => IsBookDetailsVisible && DetailCanPlay && !IsEditVisible;
    public bool DetailCanDownload => IsDetailProviderBook && !DetailCanPlay && !IsDetailPodcast;
    public bool IsDetailProviderBook => _detailBook?.IsProviderCatalogueEntry == true;
    private bool _isScanningInfo;
    public bool IsScanningInfo { get => _isScanningInfo; private set { if (_isScanningInfo == value) return; _isScanningInfo = value; OnPropertyChanged(); OnPropertyChanged(nameof(DetailCanScan)); OnPropertyChanged(nameof(MenuCanScan)); } }
    private static bool CoverMissing(Audiobook b)
    {
        if (!string.IsNullOrWhiteSpace(b.CoverImageUrl)) return false;
        if (string.IsNullOrWhiteSpace(b.CoverImagePath)) return true;
        try { return !AudioPath.IsReference(b.CoverImagePath) && !File.Exists(b.CoverImagePath); }
        catch (Exception) { return false; }
    }
    private static bool LacksInfo(Audiobook? b) => b is not null && !b.IsProviderCatalogueEntry &&
        (string.IsNullOrWhiteSpace(b.Description) || string.IsNullOrWhiteSpace(b.Author) ||
         string.IsNullOrWhiteSpace(b.Narrator) || CoverMissing(b));
    public bool DetailCanScan => !IsScanningInfo && LacksInfo(_detailBook);
    public bool MenuCanScan => !IsScanningInfo && LacksInfo(_menuBook);
    public bool IsDetailLocalBook => _detailBook is not null && !_detailBook.IsProviderCatalogueEntry;
    public static bool IsEditableBook(Audiobook? b) => b is not null && b.CanDelete
        && (!b.IsProviderCatalogueEntry || !string.IsNullOrWhiteSpace(b.AudioFilePath) || b.IsWidevineOfflineAvailable);
    public bool CanEditDetailBook => IsEditableBook(_detailBook);
    public bool IsMenuBookEditable => IsEditableBook(_menuBook);
    public string DetailMetadataStatus
    {
        get => _detailMetadataStatus;
        private set
        {
            if (_detailMetadataStatus == value) return;
            _detailMetadataStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DetailChapterEmptyMessage));
        }
    }
    public string DetailChapterEmptyMessage => HasDetailBookChapters
        ? string.Empty
        : IsDetailProviderBook
            ? (string.IsNullOrWhiteSpace(DetailMetadataStatus) ? "Chapter details have not been loaded yet." : DetailMetadataStatus)
            : "No chapter markers were found in this audiobook file.";
    public string DetailAudibleAvailabilityLabel => IsDetailProviderBook
        ? _detailBook!.AudibleAvailabilityLabel
        : string.Empty;
    public string DetailProtectedDownloadLabel => _detailBook?.IsWidevineOfflineAvailable == true
        ? "An Audible-protected offline copy is cached. Protected Audible playback is currently disabled in VØRATH; no unprotected MP3/M4B export has been created."
        : !string.IsNullOrWhiteSpace(_detailBook?.ProtectedAudioFileName)
            ? $"Protected backup saved as {_detailBook.ProtectedAudioFileName} in {(_detailBook.ProtectedAudioFolderName ?? "the selected folder")}. This encrypted file is not an ordinary MP3/M4B and cannot be opened by a normal audio player. VØRATH has not created a playable M4B from it."
            : string.Empty;
    public bool HasPlayableDetailAudio => IsDetailProviderBook && !string.IsNullOrWhiteSpace(_detailBook?.AudioFilePath);
    public bool HasProtectedDetailDownload => IsDetailProviderBook &&
        (_detailBook?.IsWidevineOfflineAvailable == true || !string.IsNullOrWhiteSpace(_detailBook?.ProtectedAudioFileName));
    /// <summary>"Series: X, Podcast, Language: English" for the details page.</summary>
    public string DetailMetaLine => AudibleSearchItem.DetailLineFor(_detailBook?.Series, _detailBook?.IsPodcastItem ?? false, _detailBook?.Language);
    public string DetailBookDescription
    {
        get
        {
            if (IsDetailProviderBook && string.IsNullOrWhiteSpace(_detailBook?.Description))
                return "Audible did not include a description in the library response.";
            if (string.IsNullOrWhiteSpace(_detailBook?.Description))
                return "No summary was embedded in this audiobook file.";
            var decoded = System.Net.WebUtility.HtmlDecode(_detailBook.Description);
            var plainText = System.Text.RegularExpressions.Regex.Replace(decoded, "<[^>]+>", " ");
            return System.Text.RegularExpressions.Regex.Replace(plainText.Replace('\u00A0', ' '), @"\s+", " ").Trim();
        }
    }
    public string DetailFileSizeLabel => _detailBook?.FileSizeBytes > 0
        ? FormatFileSize(_detailBook.FileSizeBytes)
        : IsDetailProviderBook ? "Not supplied by Audible" : "File size unavailable";
    public string DetailDurationLabel => string.IsNullOrWhiteSpace(_detailBook?.Length) ? "Duration unavailable" : _detailBook.Length;
    public string DetailChapterLabel => HasDetailBookChapters
        ? $"{_detailBook!.Chapters.Count} chapters"
        : "Not available";
    public bool HasDetailBookChapters => (_detailBook?.Chapters.Count ?? 0) > 0;
    public bool HasNoDetailBookChapters => !HasDetailBookChapters;
    public int AllCount => LocalAudioBooks.Count;
    public int NotStartedCount => LocalAudioBooks.Count(book => book.ListeningStatus == "Not started");
    public int InProgressCount => LocalAudioBooks.Count(book => book.ListeningStatus == "In progress");
    public int FinishedCount => LocalAudioBooks.Count(book => book.ListeningStatus == "Finished");
    public string AllTabLabel => $"All ({AllCount})";
    public string NotStartedTabLabel => $"Not started ({NotStartedCount})";
    public string InProgressTabLabel => $"In progress ({InProgressCount})";
    public string FinishedTabLabel => $"Finished ({FinishedCount})";
    public bool IsAllFilter => _listeningStatusFilter == "All";
    public bool IsNotStartedFilter => _listeningStatusFilter == "Not started";
    public bool IsInProgressFilter => _listeningStatusFilter == "In progress";
    public bool IsFinishedFilter => _listeningStatusFilter == "Finished";
    public string ListeningStatusFilter => _listeningStatusFilter;
    public void SetListeningStatusFilter(string status)
    {
        if (status is not ("All" or "Not started" or "In progress" or "Finished")) return;
        if (_listeningStatusFilter == status) return;
        _listeningStatusFilter = status;
        ScheduleUiStateSave();
        RefreshFilteredLocalAudioBooks();
        OnPropertyChanged(nameof(ListeningStatusFilter));
        OnPropertyChanged(nameof(IsAllFilter));
        OnPropertyChanged(nameof(IsNotStartedFilter));
        OnPropertyChanged(nameof(IsInProgressFilter));
        OnPropertyChanged(nameof(IsFinishedFilter));
    }
    public void OpenQueuePicker() { _isQueuePickerVisible = true; OnPropertyChanged(nameof(IsQueuePickerVisible)); }
    public void CloseQueuePicker() { _isQueuePickerVisible = false; OnPropertyChanged(nameof(IsQueuePickerVisible)); }
    public void OpenPlayerSettingsPage()
    {
        _selectedTabIndex = 3;
        _isDownloadsPageVisible = false;
        _settingsSubPage = "player";
        ScheduleUiStateSave();
        RaiseNavigationState();
        RaiseSettingsNavigation();
    }
    public void OpenDownloadSettingsPage()
    {
        _selectedTabIndex = 3;
        _isDownloadsPageVisible = false;
        _settingsSubPage = "download";
        ScheduleUiStateSave();
        RaiseNavigationState();
        RaiseSettingsNavigation();
    }
    public void CloseSettingsSubPage()
    {
        _selectedTabIndex = 3;
        _isDownloadsPageVisible = false;
        _settingsSubPage = string.Empty;
        ScheduleUiStateSave();
        RaiseNavigationState();
        RaiseSettingsNavigation();
    }
    private void RaiseSettingsNavigation()
    {
        OnPropertyChanged(nameof(IsSettingsHomeVisible));
        OnPropertyChanged(nameof(IsPlayerSettingsPageVisible));
        OnPropertyChanged(nameof(IsDownloadSettingsPageVisible));
        OnPropertyChanged(nameof(IsConversionSettingsPageVisible));
    }

    public void OpenBookDetails(string audiobookId)
    {
        _detailBook = _allBooks.FirstOrDefault(book => book.Id == audiobookId);
        if (_detailBook is null) return;
        // AudioImportStatus is also used for one-off download errors. Clear it
        // when opening a different detail page so an old failed request cannot
        // appear beside a successfully saved protected backup.
        AudioImportStatus = string.Empty;
        DetailMetadataStatus = string.Empty;
        // A detail-page navigation dismisses the expanded player and chapter overlay.
        _isFullPlayerVisible = false;
        _isChaptersVisible = false;
        _isBookDetailsVisible = true;
        _isBookMenuVisible = false;
        _isInfoVisible = false;
        RaiseNavigationState();
        OnPropertyChanged(nameof(IsBookMenuVisible));
        OnPropertyChanged(nameof(IsInfoVisible));
        OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
        OnPropertyChanged(nameof(DetailBookSourceStateLabel)); OnPropertyChanged(nameof(HasDetailBookSourceStateLabel));
        OnPropertyChanged(nameof(DetailMetadataStatus));
        OnPropertyChanged(nameof(DetailChapterEmptyMessage));
        OnPropertyChanged(nameof(IsBookDetailsVisible));
        _ = LoadDetailTorrentFilesAsync();
        LoadDetailPodcastEpisodes();
        OnPropertyChanged(nameof(IsDetailProviderBook));
        OnPropertyChanged(nameof(IsDetailLocalBook));
        OnPropertyChanged(nameof(DetailCanPlay)); OnPropertyChanged(nameof(IsDetailPlayFabVisible));
        OnPropertyChanged(nameof(DetailCanDownload));
        OnPropertyChanged(nameof(CanEditDetailBook));
        OnPropertyChanged(nameof(DetailAudibleAvailabilityLabel));
        OnPropertyChanged(nameof(DetailProtectedDownloadLabel));
        OnPropertyChanged(nameof(HasPlayableDetailAudio));
        OnPropertyChanged(nameof(HasProtectedDetailDownload));
        OnPropertyChanged(nameof(DetailBookDescription));
        OnPropertyChanged(nameof(DetailFileSizeLabel));
        OnPropertyChanged(nameof(DetailDurationLabel));
        OnPropertyChanged(nameof(DetailChapterLabel));
        OnPropertyChanged(nameof(HasDetailBookChapters));
        OnPropertyChanged(nameof(HasNoDetailBookChapters)); OnPropertyChanged(nameof(DetailCanImportChapters));
    }
    /// <summary>Tells the details page that the open book's data changed (after a scan or edit).</summary>
    private void RaiseDetailBookChanged()
    {
        OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
        OnPropertyChanged(nameof(DetailBookSourceStateLabel)); OnPropertyChanged(nameof(HasDetailBookSourceStateLabel));
        OnPropertyChanged(nameof(DetailCanPlay)); OnPropertyChanged(nameof(IsDetailPlayFabVisible)); OnPropertyChanged(nameof(CanEditDetailBook));
        OnPropertyChanged(nameof(HasPlayableDetailAudio));
        OnPropertyChanged(nameof(DetailBookDescription)); OnPropertyChanged(nameof(DetailFileSizeLabel));
        OnPropertyChanged(nameof(DetailDurationLabel)); OnPropertyChanged(nameof(DetailChapterLabel));
        OnPropertyChanged(nameof(HasDetailBookChapters)); OnPropertyChanged(nameof(HasNoDetailBookChapters)); OnPropertyChanged(nameof(DetailCanImportChapters));
        OnPropertyChanged(nameof(DetailChapterEmptyMessage));
    }

    public async Task<Audiobook?> RefreshAudiobookStateAsync(
        string audiobookId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        _allBooks = await _repository.GetBooksAsync(cancellationToken).ConfigureAwait(false);
        ApplyFilter(_allBooks);
        RefreshAudibleBooks(_allBooks);

        if (SelectedBook?.Id == audiobookId)
            SelectedBook = _allBooks.FirstOrDefault(item => item.Id == audiobookId);

        if (_detailBook?.Id == audiobookId)
        {
            _detailBook = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(DetailAudibleAvailabilityLabel));
            OnPropertyChanged(nameof(DetailProtectedDownloadLabel));
            OnPropertyChanged(nameof(HasPlayableDetailAudio));
            OnPropertyChanged(nameof(DetailCanPlay)); OnPropertyChanged(nameof(IsDetailPlayFabVisible));
            OnPropertyChanged(nameof(DetailCanDownload));
            OnPropertyChanged(nameof(HasProtectedDetailDownload));
            OnPropertyChanged(nameof(DetailFileSizeLabel));
            OnPropertyChanged(nameof(DetailDurationLabel));
        }

        return _allBooks.FirstOrDefault(item => item.Id == audiobookId);
    }

    public async Task LoadProviderBookDetailsAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        if (!AudiobookIds.IsAudible(audiobookId))
            return;

        await _providerDetailsGate.WaitAsync(cancellationToken);
        try
        {
            var current = _allBooks.FirstOrDefault(book => book.Id == audiobookId);
            if (current is null)
                return;
            if (current.FileSizeBytes > 0 && current.Chapters.Count > 0)
            {
                DetailMetadataStatus = $"Loaded {current.Chapters.Count} chapters and {FormatFileSize(current.FileSizeBytes)}.";
                return;
            }
            if (_audiobookDetailsProvider is null)
            {
                DetailMetadataStatus = "Audible chapter and file-size lookup is unavailable in this build.";
                return;
            }

            DetailMetadataStatus = "Loading chapter and file-size details from Audible…";
            var providerId = audiobookId[AudiobookIds.AudiblePrefix.Length..];
            var metadata = await _audiobookDetailsProvider.GetDetailsAsync(providerId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (metadata is null)
            {
                DetailMetadataStatus = "Audible did not return chapter or file-size metadata for this title.";
                return;
            }

            var chapters = AudiobookChapterService.Normalize(metadata.Chapters);
            var updated = current with
            {
                Chapters = chapters.Count > 0 ? chapters : current.Chapters,
                FileSizeBytes = metadata.FileSizeBytes > 0 ? metadata.FileSizeBytes : current.FileSizeBytes
            };
            if (updated != current)
            {
                await _repository.UpsertAsync(updated, cancellationToken);
                _allBooks = await _repository.GetBooksAsync(cancellationToken);
                ApplyFilter(_allBooks);
                RefreshAudibleBooks(_allBooks);
            }

            if (_detailBook?.Id == audiobookId)
            {
                _detailBook = _allBooks.FirstOrDefault(book => book.Id == audiobookId);
                OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
                OnPropertyChanged(nameof(DetailFileSizeLabel));
                OnPropertyChanged(nameof(DetailChapterLabel));
                OnPropertyChanged(nameof(HasDetailBookChapters));
                OnPropertyChanged(nameof(HasNoDetailBookChapters)); OnPropertyChanged(nameof(DetailCanImportChapters));
            }

            var statusParts = new List<string>();
            statusParts.Add(chapters.Count > 0
                ? $"Loaded {chapters.Count} chapters."
                : "Audible did not provide chapter markers.");
            statusParts.Add(updated.FileSizeBytes > 0
                ? $"Audio size: {FormatFileSize(updated.FileSizeBytes)}."
                : "Audio size was not supplied.");
            DetailMetadataStatus = string.Join(" ", statusParts);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Audible detail metadata request failed: {ex}");
            DetailMetadataStatus = "Could not load Audible chapter and file-size details. Try opening this title again.";
        }
        finally
        {
            _providerDetailsGate.Release();
        }
    }

    private static string FormatFileSize(long bytes)
    {
        const double bytesPerMegabyte = 1024d * 1024d;
        return bytes >= bytesPerMegabyte
            ? $"{bytes / bytesPerMegabyte:0.0} MB"
            : $"{bytes / 1024d:0} KB";
    }

    public void CloseBookDetails()
    {
        _isBookDetailsVisible = false;
        RaiseNavigationState();
        OnPropertyChanged(nameof(IsBookDetailsVisible));
    }
    public void BeginDetailBookEdit()
    {
        if (!IsEditableBook(_detailBook)) return;
        BeginEdit(_detailBook!.Id);
        RefreshEditTracks();
        if (IsEditing) { _isBookDetailsVisible = false; _isEditVisible = true; RaiseNavigationState(); OnPropertyChanged(nameof(IsEditVisible)); }
    }
    private bool _isEditVisible;
    public bool IsEditVisible => _isEditVisible;
    public void CancelDetailBookEdit()
    {
        CancelEdit();
        _isEditVisible = false;
        _isBookDetailsVisible = _detailBook is not null;
        RaiseNavigationState();
        OnPropertyChanged(nameof(IsEditVisible));
        OnPropertyChanged(nameof(IsBookDetailsVisible));
    }
    public async Task SaveDetailBookEditAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEditing) return;
        await AddBookAsync(cancellationToken);
        if (!HasError)
        {
            _detailBook = _allBooks.FirstOrDefault(book => book.Id == _detailBook?.Id);
            _isEditVisible = false;
            _isBookDetailsVisible = _detailBook is not null;
            RaiseNavigationState();
            OnPropertyChanged(nameof(IsEditVisible));
            OnPropertyChanged(nameof(IsBookDetailsVisible));
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(DetailBookDescription));
            OnPropertyChanged(nameof(DetailDurationLabel));
            OnPropertyChanged(nameof(DetailChapterLabel));
        }
    }
    public Audiobook? MenuBook => _menuBook;
    public bool IsBookMenuVisible => _isBookMenuVisible;
    public bool IsInfoVisible => _isInfoVisible;
    public bool IsSelectionMode => _isSelectionMode;
    public bool IsNotSelectionMode => !_isSelectionMode;
    /// <summary>The Home title row. Hidden elsewhere so it does not leave an empty band above other pages.</summary>
    public bool IsHomeHeaderVisible => IsHomeTab && !_isSelectionMode;
    public bool IsSelectionBarVisible => _isSelectionMode && IsHomeTab;
    public bool HasAudioImportStatus => !string.IsNullOrWhiteSpace(_audioImportStatus);
    private bool _fabScrolledAway;
    public bool IsImportFabVisible => IsHomeTab && !_isSelectionMode && !_fabScrolledAway;
    public bool IsLibraryFabVisible => IsLibraryRootVisible && !_isSelectionMode && !_fabScrolledAway;
    public void SetImportFabScrolledAway(bool away)
    {
        if (_fabScrolledAway == away) return;
        _fabScrolledAway = away;
        RaiseFabState();
    }

    /// <summary>
    /// The plus button is derived from the screen that is showing right now (Home, or the Library tab);
    /// it is re-evaluated on every navigation change so it never keeps the previous screen's answer.
    /// </summary>
    private void RaiseFabState()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsImportFabVisible)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLibraryFabVisible)));
    }
    public bool IsStatusPickerVisible => _isStatusPickerVisible;
    public bool IsRemovalConfirmationVisible => _isRemovalConfirmationVisible;
    public bool IsAddAccountSheetVisible => _isAddAccountSheetVisible;
    public string RemovalConfirmationMessage => _removalConfirmationMessage;
    public bool HasSelectedAudiobooks => _selectedAudiobookIds.Count > 0;
    public string SelectedAudiobookCountLabel => $"{_selectedAudiobookIds.Count} selected";
    public bool IsMenuBookSelected => _menuBook is not null && _selectedAudiobookIds.Contains(_menuBook.Id);
    public bool IsAudiobookSelected(string audiobookId) => _selectedAudiobookIds.Contains(audiobookId);
    public string MenuBookDescription => string.IsNullOrWhiteSpace(_menuBook?.Description) ? "No description was embedded in this audiobook file." : _menuBook.Description;
    public string MenuBookMetadataLabel => _menuBook is null ? string.Empty :
        $"{_menuBook.Author}\n{(string.IsNullOrWhiteSpace(_menuBook.Narrator) ? "Narrator not provided" : _menuBook.Narrator)}\n{(string.IsNullOrWhiteSpace(_menuBook.Length) ? "Duration not provided" : _menuBook.Length)}\n{_menuBook.Chapters.Count} chapters";
    public string MenuBookStatus => _menuBook?.ListeningStatus ?? "Not started";
    public string MenuBookStatusColor => MenuBookStatus switch { "Finished" => "#2EAD65", "In progress" => "#E34B4B", _ => "#E69A21" };
    private bool _audibleConnected;
    public bool ShowAddAudible => !_audibleConnected;
    public bool ShowAddAccountButton => !_audibleConnected || IsTelegramSignedOut;
    public void SetAudibleConnected(bool connected)
    {
        if (_audibleConnected == connected) return;
        _audibleConnected = connected;
        OnPropertyChanged(nameof(ShowAddAudible)); OnPropertyChanged(nameof(ShowAddAccountButton));
    }

    public void OpenAddAccountSheet()
    {
        if (_isAddAccountSheetVisible) return;
        _isAddAccountSheetVisible = true;
        OnPropertyChanged(nameof(IsAddAccountSheetVisible));
    }

    public void CloseAddAccountSheet()
    {
        if (!_isAddAccountSheetVisible) return;
        _isAddAccountSheetVisible = false;
        OnPropertyChanged(nameof(IsAddAccountSheetVisible));
    }

    public void OpenBookMenu(string audiobookId)
    {
        _menuBook = _allBooks.FirstOrDefault(book => book.Id == audiobookId &&
            (!AudiobookIds.IsAudible(book.Id) || book.HasPlayableAudio || !string.IsNullOrWhiteSpace(book.AudioFilePath)));
        _isBookMenuVisible = _menuBook is not null;
        OnPropertyChanged(nameof(MenuBook)); OnPropertyChanged(nameof(MenuCanScan)); OnPropertyChanged(nameof(MenuAudioMissing)); OnPropertyChanged(nameof(MenuAudioPresent)); OnPropertyChanged(nameof(MenuCanConvert));
        OnPropertyChanged(nameof(IsMenuBookOwned)); OnPropertyChanged(nameof(IsMenuBookEditable));
        OnPropertyChanged(nameof(IsBookMenuVisible));
        OnPropertyChanged(nameof(MenuCanUploadToTelegram));
        OnPropertyChanged(nameof(MenuBookDescription));
        OnPropertyChanged(nameof(MenuBookMetadataLabel));
        OnPropertyChanged(nameof(MenuBookStatus));
        OnPropertyChanged(nameof(MenuBookStatusColor));
    }
    public void CloseBookMenu() { _isBookMenuVisible = false; OnPropertyChanged(nameof(IsBookMenuVisible)); }
    public void OpenBookInfo()
    {
        if (_menuBook is null) return;
        OpenBookDetails(_menuBook.Id);
    }
    public void CloseBookInfo() { _isInfoVisible = false; OnPropertyChanged(nameof(IsInfoVisible)); }
    public void BeginSelectionMode()
    {
        _isBookMenuVisible = false;
        _isSelectionMode = true;
        _selectedAudiobookIds.Clear();
        if (_menuBook is not null) _selectedAudiobookIds.Add(_menuBook.Id);
        RaiseSelectionState();
        RefreshLocalAudioBooks(_allBooks);
        OnPropertyChanged(nameof(IsBookMenuVisible));
    }
    public void BeginSelectionWith(string audiobookId)
    {
        if (_isSelectionMode) { ToggleAudiobookSelection(audiobookId); return; }
        _isBookMenuVisible = false;
        _isSelectionMode = true;
        _selectedAudiobookIds.Clear();
        _selectedAudiobookIds.Add(audiobookId);
        SetCardSelected(audiobookId, true);
        RaiseSelectionState();
        OnPropertyChanged(nameof(IsBookMenuVisible));
    }
    /// <summary>"Mark as" from the book menu: acts on that one book through the same status picker.</summary>
    public void MarkMenuBookAs()
    {
        if (_menuBook is null) return;
        _selectedAudiobookIds.Clear();
        _selectedAudiobookIds.Add(_menuBook.Id);
        _isBookMenuVisible = false;
        OnPropertyChanged(nameof(IsBookMenuVisible));
        RaiseSelectionState();
        OpenStatusPicker();
    }
    /// <summary>Marks one card selected or not by replacing only that card, so the list is never rebuilt.</summary>
    private void SetCardSelected(string id, bool selected)
    {
        ReplaceSelectionFlag(LocalAudioBooks, id, selected);
        ReplaceSelectionFlag(FilteredLocalAudioBooks, id, selected);
        ReplaceSelectionFlag(VisibleLocalAudioBooks, id, selected);
    }

    private static void ReplaceSelectionFlag(System.Collections.ObjectModel.ObservableCollection<Audiobook> list, string id, bool selected)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Id != id) continue;
            if (list[i].IsSelectedForBulkAction != selected)
                list[i] = list[i] with { IsSelectedForBulkAction = selected };
            return;
        }
    }

    public void ToggleAudiobookSelection(string audiobookId)
    {
        if (!_isSelectionMode) return;
        var nowSelected = _selectedAudiobookIds.Add(audiobookId);
        if (!nowSelected) _selectedAudiobookIds.Remove(audiobookId);
        SetCardSelected(audiobookId, nowSelected);
        RaiseSelectionState();
    }

    /// <summary>All: selects every shown book; pressing it again when all are selected clears the selection.</summary>
    public void SelectAllLocalAudiobooks()
    {
        var shown = FilteredLocalAudioBooks.Select(b => b.Id).ToArray();
        var allSelected = shown.Length > 0 && shown.All(_selectedAudiobookIds.Contains);
        foreach (var id in shown)
        {
            if (allSelected) _selectedAudiobookIds.Remove(id); else _selectedAudiobookIds.Add(id);
            SetCardSelected(id, !allSelected);
        }
        RaiseSelectionState();
    }
    public void ExitSelectionMode()
    {
        _isSelectionMode = false;
        _isStatusPickerVisible = false;
        _selectedAudiobookIds.Clear();
        RaiseSelectionState();
        RefreshLocalAudioBooks(_allBooks);
        OnPropertyChanged(nameof(IsStatusPickerVisible));
    }
    public void OpenStatusPicker() { if (!_selectedAudiobookIds.Any()) return; _isStatusPickerVisible = true; OnPropertyChanged(nameof(IsStatusPickerVisible)); }
    public void CloseStatusPicker()
    {
        _isStatusPickerVisible = false;
        if (!_isSelectionMode) { _selectedAudiobookIds.Clear(); RaiseSelectionState(); }
        OnPropertyChanged(nameof(IsStatusPickerVisible));
    }
    /// <summary>Own imports can be deleted; an Audible title on this device can be removed from the device.</summary>
    private static bool CanRemove(Audiobook book) =>
        book.Source == AudiobookSource.Torrent ? true
        : book.Source != AudiobookSource.Local ? !string.IsNullOrWhiteSpace(book.AudioFilePath) : book.CanDelete;

    public void RequestRemoveBook(string audiobookId)
    {
        var book = _allBooks.FirstOrDefault(item => item.Id == audiobookId && CanRemove(item));
        if (book is null) return;
        _pendingRemovalIds = [book.Id];
        _removalConfirmationMessage = book.IsProviderCatalogueEntry
            ? $"Remove \"{book.Title}\" from this device? It stays in your Audible library and can be downloaded again. Choose Delete to also erase its files from your phone."
            : book.Source == AudiobookSource.Torrent
            ? $"Remove \"{book.Title}\" from your torrent list and delete its audio from this device?"
            : $"Remove \"{book.Title}\" from your library? The files stay on your phone. Choose Delete to erase them too.";
        _isRemovalConfirmationVisible = true;
        OnPropertyChanged(nameof(RemovalConfirmationMessage));
        OnPropertyChanged(nameof(IsRemovalConfirmationVisible));
    }

    public void RequestRemoveSelectedAudiobooks()
    {
        var selected = _allBooks.Where(book => CanRemove(book) && _selectedAudiobookIds.Contains(book.Id)).ToArray();
        if (selected.Length == 0)
        {
            AudioImportStatus = "Nothing to remove: the selected books are not on this device.";
            return;
        }
        _pendingRemovalIds = selected.Select(book => book.Id).ToArray();
        _removalConfirmationMessage = selected.Any(b => b.IsProviderCatalogueEntry)
            ? $"Remove {selected.Length} selected audiobook(s) from this device? Audible titles stay in your Audible library."
            : $"Remove {selected.Length} selected audiobook(s) from your library? The files stay on your phone. Choose Delete to erase them too.";
        _isRemovalConfirmationVisible = true;
        OnPropertyChanged(nameof(RemovalConfirmationMessage));
        OnPropertyChanged(nameof(IsRemovalConfirmationVisible));
    }

    public void CancelPendingRemoval()
    {
        _pendingRemovalIds = [];
        _removalConfirmationMessage = string.Empty;
        _isRemovalConfirmationVisible = false;
        OnPropertyChanged(nameof(RemovalConfirmationMessage));
        OnPropertyChanged(nameof(IsRemovalConfirmationVisible));
    }

    public async Task ConfirmPendingRemovalAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRemovalConfirmationVisible || _pendingRemovalIds.Length == 0) return;
        var ids = _pendingRemovalIds.ToArray();
        CancelPendingRemoval();
        foreach (var id in ids)
            await RemoveBookAsync(id, cancellationToken);
        if (_isSelectionMode) ExitSelectionMode();
        AudioImportStatus = ids.Length == 1
            ? "Removed from the app. The audio files were kept on your phone."
            : $"Removed {ids.Length} audiobooks from the app. Their audio files were kept on your phone.";
    }

    // ---- permanent delete (second confirmation, cannot be undone) ----
    private bool _isPermanentDeleteConfirmVisible;
    private string[] _permanentDeleteIds = [];
    private string _permanentDeleteMessage = string.Empty;
    public bool IsPermanentDeleteConfirmVisible => _isPermanentDeleteConfirmVisible;
    public string PermanentDeleteMessage => _permanentDeleteMessage;

    /// <summary>"Delete" in the first dialog: ask once more before anything is erased.</summary>
    public void BeginPermanentDelete()
    {
        if (_pendingRemovalIds.Length == 0) return;
        _permanentDeleteIds = _pendingRemovalIds.ToArray();
        var count = _permanentDeleteIds.Length;
        var only = count == 1 ? _allBooks.FirstOrDefault(b => b.Id == _permanentDeleteIds[0]) : null;
        _permanentDeleteMessage = (only is not null
                ? $"\"{only.Title}\" and its audio files, cover and book folder will be permanently deleted from your phone."
                : $"{count} audiobooks and their audio files, covers and book folders will be permanently deleted from your phone.")
            + "\n\nThis action can't be undone. Are you sure you want to delete?";
        CancelPendingRemoval();
        _isPermanentDeleteConfirmVisible = true;
        OnPropertyChanged(nameof(IsPermanentDeleteConfirmVisible));
        OnPropertyChanged(nameof(PermanentDeleteMessage));
    }

    public void CancelPermanentDelete()
    {
        _isPermanentDeleteConfirmVisible = false;
        _permanentDeleteIds = [];
        OnPropertyChanged(nameof(IsPermanentDeleteConfirmVisible));
    }

    public async Task ConfirmPermanentDeleteAsync(CancellationToken cancellationToken = default)
    {
        if (!_isPermanentDeleteConfirmVisible || _permanentDeleteIds.Length == 0) return;
        var ids = _permanentDeleteIds.ToArray();
        CancelPermanentDelete();
        var failed = 0;
        foreach (var id in ids)
        {
            var book = _allBooks.FirstOrDefault(b => b.Id == id);
            if (book is null) continue;
            if (!DeleteBookFilesAndFolders(book)) failed++;
            await RemoveBookAsync(id, cancellationToken);
        }
        if (_isSelectionMode) ExitSelectionMode();
        AudioImportStatus = failed == 0
            ? (ids.Length == 1 ? "Permanently deleted from your phone." : $"Permanently deleted {ids.Length} audiobooks from your phone.")
            : $"Removed from the app, but {failed} audiobook(s) could not be fully deleted from storage (no delete permission for that folder).";
    }

    private static string? ReferenceFolderKey(string path)
    {
        var i = path.LastIndexOf("%2F", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? path[..i] : null;
    }

    /// <summary>Erases a book's audio files and the folder made for it. Another book's files and the chosen root folder are never touched.</summary>
    private bool DeleteBookFilesAndFolders(Audiobook book)
    {
        var allOk = true;
        var others = _allBooks.Where(o => o.Id != book.Id)
            .SelectMany(o => o.Tracks.Select(t => t.Path).Append(o.AudioFilePath))
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToArray();
        var mine = book.Tracks.Select(t => t.Path).Append(book.AudioFilePath)
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).Distinct(StringComparer.Ordinal).ToArray();
        var folderRefs = new Dictionary<string, string>();
        var folderDirs = new HashSet<string>();
        foreach (var path in mine)
        {
            if (others.Contains(path, StringComparer.Ordinal)) continue;
            if (AudioPath.IsReference(path))
            {
                var key = ReferenceFolderKey(path);
                if (key is not null) folderRefs[key] = path;
                try { if (AudioPath.ReferenceDeleter?.Invoke(path) != true) allOk = false; } catch (Exception) { allOk = false; }
            }
            else
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (File.Exists(path)) File.Delete(path);
                    if (!string.IsNullOrEmpty(dir)) folderDirs.Add(dir);
                }
                catch (Exception) { allOk = false; }
            }
        }
        foreach (var (key, anyRef) in folderRefs)
        {
            if (others.Any(o => AudioPath.IsReference(o) && ReferenceFolderKey(o) == key)) continue;
            try { AudioPath.ReferenceFolderDeleter?.Invoke(anyRef); } catch (Exception) { }
        }
        foreach (var dir in folderDirs)
        {
            if (others.Any(o => !AudioPath.IsReference(o) && o.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))) continue;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { allOk = false; }
        }
        try
        {
            foreach (var note in ChapterNoteStore.Get(book.Id)) ChapterNoteStore.Delete(note.Id);
        }
        catch (Exception) { }
        return allOk;
    }

    public async Task ApplyListeningStatusAsync(string status, CancellationToken cancellationToken = default)
    {
        if (status is not ("Finished" or "In progress" or "Not started")) return;
        try
        {
            var selected = _allBooks.Where(book => _selectedAudiobookIds.Contains(book.Id)).ToArray();
            foreach (var book in selected)
                await _repository.UpsertAsync(book with { ListeningStatus = status }, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            ExitSelectionMode();
            AudioImportStatus = $"Updated {selected.Length} audiobook(s): {status}.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not update listening status for the selected audiobooks."; }
    }
    public async Task RemoveSelectedAudiobooksAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var selected = _selectedAudiobookIds.ToArray();
            foreach (var id in selected) await _repository.RemoveAsync(id, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            ExitSelectionMode();
            AudioImportStatus = $"Removed {selected.Length} audiobook(s).";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not remove the selected audiobooks."; }
    }
    private void RaiseSelectionState()
    {
        OnPropertyChanged(nameof(IsSelectionMode));
        OnPropertyChanged(nameof(IsNotSelectionMode));
        OnPropertyChanged(nameof(IsSelectionBarVisible));
        OnPropertyChanged(nameof(IsImportFabVisible));
        OnPropertyChanged(nameof(HasSelectedAudiobooks));
        OnPropertyChanged(nameof(SelectedAudiobookCountLabel));
        OnPropertyChanged(nameof(IsMenuBookSelected));
    }

    public bool HasNowPlayingBook => NowPlayingBook is not null;
    public bool HasMiniPlayer => HasNowPlayingBook && !IsFullPlayerVisible && !IsChaptersVisible && !IsLibriVoxCataloguePage;

    /// <summary>Handles one Android system Back press without tearing down the activity or player.</summary>
    public bool TryNavigateBack()
    {
        if (_tgScreen != TgScreen.None) { BackTg(); return true; }
        if (_isAddAccountSheetVisible) { CloseAddAccountSheet(); return true; }
        if (IsQueueRemovalConfirmationVisible) { CancelQueueRemoval(); return true; }
        if (IsDownloadsPageVisible) { CloseDownloadsPage(); return true; }
        if (_isPermanentDeleteConfirmVisible) { CancelPermanentDelete(); return true; }
        if (IsRemovalConfirmationVisible) { CancelPendingRemoval(); return true; }
        if (_isStatusPickerVisible) { CloseStatusPicker(); return true; }
        if (_isBookMenuVisible) { CloseBookMenu(); return true; }
        if (_isSelectionMode) { ExitSelectionMode(); return true; }
        if (_isTelegramUploadVisible) { CloseTelegramUpload(); return true; }
        if (_isChaptersVisible) { CloseChapters(); return true; }
        if (_isFullPlayerVisible) { CloseFullPlayer(); return true; }
        if (_isEditVisible) { CancelDetailBookEdit(); return true; }
        // Close an audiobook detail overlay before navigating away from its parent Library page.
        if (_isBookDetailsVisible) { CloseBookDetails(); return true; }
        if (_libraryPage != LibraryPage.None && _selectedTabIndex == 1) { CloseLibraryPage(); return true; }
        if (_isNoteMenuVisible || _isNoteRenameVisible || _isNoteDeleteVisible) { CloseNoteDialogs(); return true; }
        if (_isCoverEditorVisible) { CloseCoverEditor(); return true; }
        if (_isInfoVisible) { CloseBookInfo(); return true; }
        if (_isHomeSearchVisible) { CloseHomeSearch(); return true; }
        if (!string.IsNullOrEmpty(_settingsSubPage)) { CloseSettingsSubPage(); return true; }
        if (_selectedTabIndex == 1 && (IsLibrarySearchOpen || !string.IsNullOrWhiteSpace(ActiveLibrarySearchText)))
        {
            IsLibrarySearchOpen = false;
            ActiveLibrarySearchText = string.Empty;
            return true;
        }
        if (_selectedTabIndex != 0) { SelectTab(0); return true; }
        return false;
    }

    public void OpenHomeSearch()
    {
        if (_selectedTabIndex != 0 || _isHomeSearchVisible) return;
        _isHomeSearchVisible = true;
        RaiseNavigationState();
    }

    public void CloseHomeSearch()
    {
        if (!_isHomeSearchVisible) return;
        _isHomeSearchVisible = false;
        RaiseNavigationState();
    }

    public void SelectTab(int index)
    {
        _selectedTabIndex = Math.Clamp(index, 0, 3);
        ScheduleUiStateSave();
        _isDownloadsPageVisible = false;
        _isHomeSearchVisible = false;
        _isFullPlayerVisible = false;
        _isChaptersVisible = false;
        // Leaving for another section also leaves any open details/info page.
        _isBookDetailsVisible = false;
        _isInfoVisible = false;
        _isBookMenuVisible = false;
        _fabScrolledAway = false; // a new section always starts with the button showing
        RaiseNavigationState();
        OnPropertyChanged(nameof(IsInfoVisible));
        OnPropertyChanged(nameof(IsBookMenuVisible));
    }
    public void OpenDownloadsPage()
    {
        if (_selectedTabIndex != 3 || _isDownloadsPageVisible) return;
        _isDownloadsPageVisible = true;
        RaiseNavigationState();
    }

    public void CloseDownloadsPage()
    {
        if (!_isDownloadsPageVisible) return;
        _isDownloadsPageVisible = false;
        RaiseNavigationState();
    }

    public void RequestQueueRemoval(string audiobookId, string displayTitle)
    {
        if (string.IsNullOrWhiteSpace(audiobookId) ||
            QueueItems.FirstOrDefault(item => item.AudiobookId == audiobookId)?.CanRemove != true)
            return;

        _pendingQueueRemovalId = audiobookId;
        _queueRemovalConfirmationMessage =
            $"Remove “{displayTitle}” from the download list and delete its unfinished cached data? A completed audiobook already saved to your library is not deleted.";
        _isQueueRemovalConfirmationVisible = true;
        OnPropertyChanged(nameof(QueueRemovalConfirmationMessage));
        OnPropertyChanged(nameof(IsQueueRemovalConfirmationVisible));
    }

    /// <summary>Hides the confirmation straight away and hands back the item to remove.</summary>
    public string? TakePendingQueueRemoval()
    {
        var id = _pendingQueueRemovalId;
        _pendingQueueRemovalId = null;
        _isQueueRemovalConfirmationVisible = false;
        OnPropertyChanged(nameof(IsQueueRemovalConfirmationVisible));
        return id;
    }

    public void CancelQueueRemoval()
    {
        _pendingQueueRemovalId = null;
        _isQueueRemovalConfirmationVisible = false;
        OnPropertyChanged(nameof(IsQueueRemovalConfirmationVisible));
    }

    public async Task ConfirmQueueRemovalAsync(CancellationToken cancellationToken = default)
    {
        var audiobookId = _pendingQueueRemovalId;
        if (string.IsNullOrWhiteSpace(audiobookId)) return;
        await RemoveFromQueueAsync(audiobookId, cancellationToken);
        _pendingQueueRemovalId = null;
        _isQueueRemovalConfirmationVisible = false;
        OnPropertyChanged(nameof(IsQueueRemovalConfirmationVisible));
    }

    public void OpenFullPlayer()
    {
        if (NowPlayingBook is null) return;
        _isChaptersVisible = false;
        _isFullPlayerVisible = true;
        RaiseNavigationState();
    }
    private long _currentChapterStartMs = -1;

    /// <summary>Called as playback moves; rebuilds the chapter list only when the playing chapter changes.</summary>
    public void UpdateCurrentChapterPosition(long positionMs)
    {
        var book = NowPlayingBook;
        if (book is null) return;
        var chapters = AudiobookChapterService.Normalize(book.Chapters, ChapterImportRules.LocalDurationMs(book));
        long start = -1;
        foreach (var c in chapters)
        {
            if (c.IsSection) continue;
            if (c.StartPositionMilliseconds <= positionMs) start = c.StartPositionMilliseconds; else break;
        }
        if (start == _currentChapterStartMs) return;
        _currentChapterStartMs = start;
        if (_isChaptersVisible) OnPropertyChanged(nameof(NowPlayingChapterRows));
    }

    /// <summary>Numbered rows for the chapter list (number left, title stretching, time right).</summary>
    public IReadOnlyList<ChapterRow> NowPlayingChapterRows
    {
        get
        {
            var book = NowPlayingBook;
            var total = book is null ? 0 : ChapterImportRules.LocalDurationMs(book);
            var chapters = AudiobookChapterService.Normalize(book?.Chapters, total);
            return chapters.Select((chapter, index) =>
            {
                var end = index + 1 < chapters.Count
                    ? chapters[index + 1].StartPositionMilliseconds
                    : Math.Max(chapter.StartPositionMilliseconds, total);
                var duration = Math.Max(0, end - chapter.StartPositionMilliseconds);
                var span = TimeSpan.FromMilliseconds(duration);
                var label = duration <= 0 ? "—" : span.TotalHours >= 1
                    ? span.ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
                    : span.ToString(@"m\:ss", System.Globalization.CultureInfo.InvariantCulture);
                return new ChapterRow(index + 1, chapter.Title, label, chapter.StartPositionMilliseconds, chapter.IsSection,
                    !chapter.IsSection && chapter.StartPositionMilliseconds == _currentChapterStartMs);
            }).ToList();
        }
    }

    public void OpenChapters()
    {
        ResetChaptersTab();
        OnPropertyChanged(nameof(NowPlayingChapterRows));
        if (NowPlayingBook is null) return;
        _isFullPlayerVisible = false;
        _isBookDetailsVisible = false; // the chapter list must never share the screen with a details page
        _isChaptersVisible = true;
        RaiseNavigationState();
    }
    public void CloseFullPlayer()
    {
        _isFullPlayerVisible = false;
        RaiseNavigationState();
    }
    public void CloseChapters()
    {
        _isChaptersVisible = false;
        _isFullPlayerVisible = true;
        RaiseNavigationState();
    }
    private void RaiseNavigationState()
    {
        OnPropertyChanged(nameof(IsDetailPlayFabVisible));
        OnPropertyChanged(nameof(IsHomeTab));
        OnPropertyChanged(nameof(IsHomeNavigationSelected));
        OnPropertyChanged(nameof(IsHomeBrandingVisible));
        OnPropertyChanged(nameof(IsHomeSearchVisible));
        OnPropertyChanged(nameof(IsAudibleLibraryTab));
        OnPropertyChanged(nameof(IsAudibleAccountTab));
        OnPropertyChanged(nameof(IsSettingsTab));
        OnPropertyChanged(nameof(IsSettingsHomeVisible));
        OnPropertyChanged(nameof(IsDownloadsPageVisible));
        OnPropertyChanged(nameof(IsFullPlayerVisible));
        OnPropertyChanged(nameof(IsChaptersVisible));
        OnPropertyChanged(nameof(HasMiniPlayer));
        OnPropertyChanged(nameof(IsBookDetailsVisible));
        OnPropertyChanged(nameof(IsEditVisible));
        OnPropertyChanged(nameof(IsSelectionBarVisible));
        RaiseLibraryPageState();
        RaiseFabState();
        // Selecting only makes sense on the Home list; leaving it (tab, player, details) cancels it.
        if (_isSelectionMode && !IsHomeTab) ExitSelectionMode();
    }

    public bool HasSelectedBook => SelectedBook is not null;
    public string SelectedBookAudioLabel => SelectedBook is null ? string.Empty :
        string.IsNullOrWhiteSpace(SelectedBook.AudioFilePath) ? "Audio not imported on this device" : "Local audio is ready to play";
    public string SelectedBookResumeLabel => SelectedBook is null ? string.Empty :
        SelectedBook.PlaybackPositionMilliseconds > 0
            ? $"Saved position: {TimeSpan.FromMilliseconds(SelectedBook.PlaybackPositionMilliseconds):h\\:mm\\:ss}"
            : "Not started yet";
    public void SelectBook(string audiobookId)
    {
        SelectedBook = _allBooks.FirstOrDefault(book => book.Id == audiobookId);
    }

    public MainViewModel(ILibraryRepository repository, IDownloadQueue downloadQueue, LibrarySyncService? syncService = null, LocalAudioImportService? audioImportService = null, CoverArtImportService? coverArtImportService = null, ISyncStateStore? syncStateStore = null, Func<string>? widevineDiagnosticFactory = null, AudiobookFileImportService? audiobookFileImportService = null, IAudiobookDetailsProvider? audiobookDetailsProvider = null, IDownloadSettingsStore? downloadSettingsStore = null, ITelegramAccountService? telegramAccount = null, TelegramCatalogueService? telegramCatalogue = null, ITorrentLibrary? torrentLibrary = null, IAudiobookBayAccountService? audiobookBayAccountService = null, IAudiobookBayCatalogue? audiobookBayCatalogue = null)
    {
        _torrentLibrary = torrentLibrary;
        _audiobookBayAccountService = audiobookBayAccountService;
        _audiobookBayCatalogue = audiobookBayCatalogue ?? audiobookBayAccountService;
        _telegramAccount = telegramAccount;
        _telegramCatalogue = telegramCatalogue;
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _downloadQueue = downloadQueue ?? throw new ArgumentNullException(nameof(downloadQueue));
        _syncService = syncService;
        _audioImportService = audioImportService;
        _coverArtImportService = coverArtImportService;
        _audiobookFileImportService = audiobookFileImportService;
        _audiobookDetailsProvider = audiobookDetailsProvider;
        _syncStateStore = syncStateStore;
        _downloadSettingsStore = downloadSettingsStore;
        _widevineDiagnosticFactory = widevineDiagnosticFactory;
    }

    public string WidevineDiagnostic { get => _widevineDiagnostic; private set { if (_widevineDiagnostic == value) return; _widevineDiagnostic = value; OnPropertyChanged(); } }
    public bool CanProbeWidevine => _widevineDiagnosticFactory is not null;
    public void ProbeWidevine()
    {
        if (_widevineDiagnosticFactory is null) { WidevineDiagnostic = "Widevine check is available only in the Android app."; return; }
        try { WidevineDiagnostic = _widevineDiagnosticFactory(); }
        catch (Exception ex) { WidevineDiagnostic = $"Widevine check failed ({ex.GetType().Name})."; }
    }

    public bool IsSyncing { get => _isSyncing; private set { if (_isSyncing == value) return; _isSyncing = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSync)); OnPropertyChanged(nameof(CanSyncActiveSource)); } }
    public bool CanSync => _syncService is not null && !IsSyncing;
    public bool HasSyncStatus => !string.IsNullOrWhiteSpace(_syncStatus);
    public string SyncStatus { get => _syncStatus; private set { if (_syncStatus == value) return; _syncStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSyncStatus)); ScheduleStatusClear(value, isSync: true); } }
    public DateTimeOffset? LastSuccessfulSync
    {
        get => _lastSuccessfulSync;
        private set
        {
            if (_lastSuccessfulSync == value) return;
            _lastSuccessfulSync = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LastSuccessfulSyncLabel));
        }
    }
    private bool _showLastSyncLabel;
    private CancellationTokenSource? _lastSyncFlashCts;
    /// <summary>True for one minute after a sync finishes; the label is not shown otherwise.</summary>
    public bool ShowLastSyncLabel { get => _showLastSyncLabel; private set { if (_showLastSyncLabel == value) return; _showLastSyncLabel = value; OnPropertyChanged(); } }

    private async void FlashLastSyncLabel()
    {
        _lastSyncFlashCts?.Cancel();
        var cts = _lastSyncFlashCts = new CancellationTokenSource();
        ShowLastSyncLabel = true;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), cts.Token);
            ShowLastSyncLabel = false;
        }
        catch (OperationCanceledException) { }
    }

    public string LastSuccessfulSyncLabel => LastSuccessfulSync is null
        ? "No successful sync yet."
        : $"Last successful sync: {LastSuccessfulSync.Value.ToLocalTime():g}";

    public async Task SyncLibraryAsync(CancellationToken cancellationToken = default)
    {
        if (_syncService is null)
        {
            SyncStatus = string.Empty;
            return;
        }
        var gateAcquired = false;
        try
        {
            if (!await _syncGate.WaitAsync(0, cancellationToken)) return;
            gateAcquired = true;
            IsSyncing = true;
            SyncStatus = "Syncing library metadata…";
            var count = await _syncService.SyncAsync(cancellationToken);
            // Refresh directly instead of InitializeAsync: an intentionally empty
            // provider library must remain empty, not trigger first-run demo seeding.
            await LinkImportedBooksToAudibleAsync(cancellationToken);
            await MergeDuplicateLocalBooksAsync(cancellationToken);
            var stored = await _repository.GetBooksAsync(cancellationToken);
            _allBooks = stored;
            ApplyFilter(_allBooks);
            RefreshAudibleBooks(_allBooks);
            _ = ClassifyPodcastsAsync();
            await ReloadQueueAsync(cancellationToken);
            LastSuccessfulSync = DateTimeOffset.UtcNow;
            FlashLastSyncLabel();
            var timestampSaved = true;
            if (_syncStateStore is not null)
            {
                try { await _syncStateStore.SaveLastSuccessfulSyncAsync(LastSuccessfulSync.Value, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { timestampSaved = false; }
            }
            SyncStatus = timestampSaved
                ? $"Sync complete. {count} audiobook metadata entr{(count == 1 ? "y" : "ies")} updated."
                : $"Sync complete. {count} audiobook metadata entr{(count == 1 ? "y" : "ies")} updated, but the timestamp could not be saved.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SyncStatus = "Sync cancelled. Your local catalogue was not intentionally changed.";
            return;
        }
        catch (Exception)
        {
            SyncStatus = "Sync failed. Your existing local catalogue was kept; try again later.";
        }
        finally
        {
            if (gateAcquired)
            {
                IsSyncing = false;
                _syncGate.Release();
            }
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            var nextValue = value ?? string.Empty;
            if (_searchText == nextValue) return;
            _searchText = nextValue;
            OnPropertyChanged();
            // Keep small catalogues synchronous (including immediate UI/test semantics);
            // debounce only large catalogues where repeated filtering is measurable.
            if (_allBooks.Count < 256)
                ApplyFilter(_allBooks, refreshLocal: false);
            else
                _ = ApplyDebouncedSearchAsync(nextValue);
        }
    }

    private async Task ApplyDebouncedSearchAsync(string query)
    {
        var owner = new CancellationTokenSource();
        var token = owner.Token;
        var previous = Interlocked.Exchange(ref _searchDebounceCancellation, owner);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            // Avoid a full catalogue pass for every keystroke while keeping search responsive.
            await Task.Delay(TimeSpan.FromMilliseconds(180), token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested
                    || !string.Equals(query, _searchText, StringComparison.Ordinal)) return;
                Interlocked.CompareExchange(ref _searchDebounceCancellation, null, owner);
                ApplyFilter(_allBooks, refreshLocal: false);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("debounced catalogue search failed: " + ex.GetType().Name);
        }
        finally
        {
            Interlocked.CompareExchange(ref _searchDebounceCancellation, null, owner);
            owner.Dispose();
        }
    }

    public string NewTitle { get => _newTitle; set => SetField(ref _newTitle, value); }
    public string NewAuthor { get => _newAuthor; set => SetField(ref _newAuthor, value); }
    public string NewNarrator { get => _newNarrator; set => SetField(ref _newNarrator, value); }
    public string NewLength { get => _newLength; set => SetField(ref _newLength, value); }
    public string NewSeries { get => _newSeries; set => SetField(ref _newSeries, value); }
    public string NewGenre { get => _newGenre; set => SetField(ref _newGenre, value); }
    private string _newDate = string.Empty;
    public string NewDate { get => _newDate; set => SetField(ref _newDate, value); }
    public string NewDescription { get => _newDescription; set => SetField(ref _newDescription, value); }
    public string NewChapterTitle { get => _newChapterTitle; set => SetField(ref _newChapterTitle, value); }
    public string NewChapterStart { get => _newChapterStart; set => SetField(ref _newChapterStart, value); }
    public string SelectedBookChapterCountLabel => SelectedBook is null ? string.Empty : $"{SelectedBook.Chapters.Count} chapter marker(s)";
    public bool IsEditing => _editingBookId is not null;
    public string EditorTitle => IsEditing ? "Edit audiobook" : "Add an audiobook";
    public string SaveButtonLabel => IsEditing ? "Save changes" : "Save to local catalogue";
    public string CatalogueSummaryLabel => $"{FilteredLocalAudioBooks.Count} of {LocalAudioBooks.Count} audiobooks";

    private const int HomeLocalPageSize = 32;
    private const int HomeLocalPageIncrement = 24;

    public bool HasMoreHomeLocalAudiobooks => VisibleLocalAudioBooks.Count < FilteredLocalAudioBooks.Count;

    /// <summary>Append the next Home batch; called from the main scroll viewer near the end of the list.</summary>
    public void LoadMoreHomeLocalAudiobooks()
    {
        var start = VisibleLocalAudioBooks.Count;
        if (start >= FilteredLocalAudioBooks.Count) return;

        var next = FilteredLocalAudioBooks.Skip(start).Take(HomeLocalPageIncrement).ToArray();
        if (VisibleLocalAudioBooks is RangeObservableCollection<Audiobook> batched)
            batched.AddRange(next);
        else
            foreach (var book in next) VisibleLocalAudioBooks.Add(book);
        OnPropertyChanged(nameof(HasMoreHomeLocalAudiobooks));
    }

    private void RefreshVisibleLocalAudioBooks()
    {
        ReplaceCollection(VisibleLocalAudioBooks, FilteredLocalAudioBooks.Take(HomeLocalPageSize).ToArray());
        OnPropertyChanged(nameof(HasMoreHomeLocalAudiobooks));
    }

    private IReadOnlyList<Audiobook> _allBooks = [];
    private int _filterGeneration;
    private CancellationTokenSource? _filterCancellation;
    private CancellationTokenSource? _searchDebounceCancellation;
    public bool IsLoading { get => _isLoading; private set { if (_isLoading == value) return; _isLoading = value; OnPropertyChanged(); } }
    public string ErrorMessage
    {
        get => _errorMessage;
        private set { if (_errorMessage == value) return; _errorMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasError)); }
    }

    public bool HasBooks => Books.Count > 0;
    public string AudioImportStatus
    {
        get => _audioImportStatus;
        private set
        {
            if (_audioImportStatus == value) return;
            _audioImportStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasAudioImportStatus));
            ScheduleStatusClear(value, isSync: false);
        }
    }

    // Short messages fade away by themselves. "…" messages are progress notes that the final
    // result message replaces, so they are left alone.
    private async void ScheduleStatusClear(string value, bool isSync)
    {
        if (string.IsNullOrEmpty(value) || value.EndsWith('…')) return;
        try
        {
            await Task.Delay(isSync ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(4));
            if (isSync)
            {
                if (_syncStatus == value && !IsSyncing) SyncStatus = string.Empty;
            }
            else if (_audioImportStatus == value && !IsImportingAudio && !IsScanningInfo)
            {
                AudioImportStatus = string.Empty;
            }
        }
        catch (Exception) { /* a missed clear only leaves the text a little longer */ }
    }

    private static readonly string[] PlaybackNoisePrefixes =
    [
        "Playing:", "Paused:", "Playback paused", "Playback position", "Playback speed set", "Playback will",
        "Moved ", "Jumped to", "Sleep timer is off", "Sleep timer finished", "Finished:"
    ];
    private bool _isImportingAudio;
    public bool IsImportingAudio { get => _isImportingAudio; private set { if (_isImportingAudio == value) return; _isImportingAudio = value; OnPropertyChanged(); } }
    public void SetImportingAudio(bool value) => IsImportingAudio = value;
    public bool CanImportAudio => _audioImportService is not null;
    public void ReportAudioStatus(string message)
    {
        // Play, pause, skip and timer notes are not worth a message; the player already shows them.
        if (PlaybackNoisePrefixes.Any(prefix => message.StartsWith(prefix, StringComparison.Ordinal))) return;
        AudioImportStatus = message;
    }
    public void ReportSyncStatus(string message) => SyncStatus = message;
    public string SortLabel => _sortAscending ? "Sort: A-Z" : "Sort: Z-A";
    public string FilterLabel => _catalogueFilterIndex switch { 1 => "Filter: Manual", 2 => "Filter: Demo", _ => "Filter: All" };
    public void ToggleSort() { _sortAscending = !_sortAscending; OnPropertyChanged(nameof(SortLabel)); ApplyFilter(_allBooks); }
    public void CycleCatalogueFilter() { _catalogueFilterIndex = (_catalogueFilterIndex + 1) % 3; OnPropertyChanged(nameof(FilterLabel)); ApplyFilter(_allBooks); }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool IsQueueEmpty => QueueItems.Count == 0;
    public bool HasPendingDownloadItems => QueueItems.Any(x => x.Status == DownloadStatus.Queued && !AudiobookIds.IsAudible(x.AudiobookId));
    public string QueueCountLabel => $"Download queue ({QueueItems.Count})";
    public string QueueSummaryLabel
    {
        get
        {
            var queued = QueueItems.Count(x => x.Status == DownloadStatus.Queued);
            var downloading = QueueItems.Count(x => x.Status == DownloadStatus.Downloading);
            var completed = QueueItems.Count(x => x.Status == DownloadStatus.Completed);
            var protectedCount = QueueItems.Count(x => x.Status == DownloadStatus.Protected);
            var paused = QueueItems.Count(x => x.Status == DownloadStatus.Paused);
            var failed = QueueItems.Count(x => x.Status == DownloadStatus.Failed);
            var completedLabel = $"{completed} completed" +
                (protectedCount > 0 ? $" · {protectedCount} protected" : string.Empty);
            return $"{queued} queued · {downloading} downloading · {paused} paused · {completedLabel} · {failed} failed";
        }
    }
    public bool IsDownloadQueueRunning => _isDownloadQueueRunning;
    public string DownloadQueueActionLabel => IsDownloadQueueRunning
        ? "Pause downloads"
        : QueueItems.Any(item => item.Status == DownloadStatus.Paused ||
            (item.Status == DownloadStatus.Queued && item.BytesReceived > 0))
            ? "Resume downloads"
            : "Start pending downloads";
    private DownloadQueueItem? ActiveQueueItem =>
        QueueItems.FirstOrDefault(item => item.Status == DownloadStatus.Downloading)
        ;
    private bool IsActiveItemPaused => false;
    public string? ActiveDownloadAudiobookId => ActiveQueueItem?.AudiobookId;
    public bool HasActiveDownloadProgress => ActiveQueueItem is not null;
    public string ActiveDownloadPercentLabel => $"{ActiveDownloadProgressPercent:0}%";
    public bool ShowQueueActionButton => true;
    public string ActiveDownloadToggleLabel => IsActiveItemPaused ? "Resume" : "Pause";
    public string ActiveDownloadProgressTitle => ActiveQueueItem?.DisplayTitle
        ?? (_activeDownloadProgress is null ? string.Empty : "Downloading audiobook");
    public string ActiveDownloadStage => IsActiveItemPaused ? "Paused" : _activeDownloadProgress?.Stage ?? "Downloading";
    public string ActiveDownloadProgressLabel => IsActiveItemPaused
        ? (ActiveQueueItem is { BytesReceived: > 0 } paused ? $"Paused · {paused.ProgressLabel}" : "Paused")
        : _activeDownloadProgress is null
        ? "Starting…"
        : _activeDownloadProgress.Stage is { } stage && stage != "Downloading"
            ? (_activeDownloadProgress.Percentage is { } stagePercent ? $"{stage}… {stagePercent:0}%" : $"{stage}…")
            : _activeDownloadProgress.Percentage is { } percentage
            ? $"{percentage:0}% · {FormatDownloadBytes(_activeDownloadProgress.BytesReceived)} of {FormatDownloadBytes(_activeDownloadProgress.TotalBytes ?? 0)}"
            : $"{FormatDownloadBytes(_activeDownloadProgress.BytesReceived)} downloaded";
    public double ActiveDownloadProgressPercent => IsActiveItemPaused
        ? ActiveQueueItem?.ProgressPercentage ?? 0d
        : _activeDownloadProgress?.Percentage
            ?? (_activeDownloadProgress?.Stage is { } st && st != "Downloading" ? (double?)100d : null)
            ?? ActiveQueueItem?.ProgressPercentage ?? 0d;
    public string EmptyMessage => Books.Count > 0 ? string.Empty :
        _allBooks.Count == 0 ? "Your local catalogue is empty." : "No matching audiobooks. Try another title, author or narrator.";

    private static async Task ProfileWorkerStepAsync(string name, Func<Task> operation, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        await Task.Run(operation, cancellationToken);
        DiagnosticLog.Write($"startup worker step '{name}' completed in {elapsed.ElapsedMilliseconds}ms");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        RestoreTelegramUploads();
        var savedUiState = _hasLoadedLibraryOnce ? null : await Task.Run(AppUiStateStore.Load, cancellationToken);
        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            IsLoading = true;
            ErrorMessage = string.Empty;
            await _repository.EnsureInitializedAsync(InitialSamples, cancellationToken);
            await LoadDownloadSettingsAsync(cancellationToken);
            await LoadTelegramStateAsync(cancellationToken);
            if (_syncStateStore is not null)
                LastSuccessfulSync = await _syncStateStore.GetLastSuccessfulSyncAsync(cancellationToken);
            var stored = await _repository.GetBooksAsync(cancellationToken);
            if (!_hasLoadedLibraryOnce)
            {
                // Show the library as soon as it can be read; the slower repair steps below run after it.
                _allBooks = stored;
                ApplyFilter(_allBooks);
                RefreshAudibleBooks(_allBooks);
            }
            // Remove only the three seeded demo rows from older installations.
            foreach (var demo in stored.Where(book => book.Status == "Demo" || book.Id.StartsWith("demo-", StringComparison.Ordinal)).ToArray())
                await _repository.RemoveAsync(demo.Id, cancellationToken);
            await ProfileWorkerStepAsync("recover finished downloads", () => RecoverFinishedDownloadsAsync(cancellationToken), cancellationToken);
            await ProfileWorkerStepAsync("link imports to Audible", () => LinkImportedBooksToAudibleAsync(cancellationToken), cancellationToken);
            await ProfileWorkerStepAsync("merge duplicate local books", () => MergeDuplicateLocalBooksAsync(cancellationToken), cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshAudibleBooks(_allBooks);
            _ = ClassifyPodcastsAsync();
            await ReloadQueueAsync(cancellationToken);
            if (savedUiState is not null)
            {
                RestoreUiState(savedUiState);
                RestoreOpenBook(savedUiState.OpenBookId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not load local data. Check app storage and try again."; _allBooks = []; ApplyFilter(_allBooks); }
        finally { IsLoading = false; FinishInitialLibraryLoad(); _loadGate.Release(); }
    }

    /// <summary>
    /// Loads only the local catalogue and saved navigation state needed for the first usable frame.
    /// Network/account work and catalogue repair are deliberately deferred to CompleteStartupInitializationAsync.
    /// </summary>
    public async Task InitializeForFastStartupAsync(CancellationToken cancellationToken = default)
    {
        var savedUiStateTask = _hasLoadedLibraryOnce
            ? null
            : Task.Run(AppUiStateStore.Load, cancellationToken);
        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            IsLoading = true;
            ErrorMessage = string.Empty;
            await _repository.EnsureInitializedAsync(InitialSamples, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshAudibleBooks(_allBooks);
            var savedUiState = savedUiStateTask is null
                ? null
                : await savedUiStateTask;
            if (savedUiState is not null)
            {
                RestoreUiState(savedUiState);
                RestoreOpenBook(savedUiState.OpenBookId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            ErrorMessage = "Could not load local data. Check app storage and try again.";
            _allBooks = [];
            ApplyFilter(_allBooks);
        }
        finally
        {
            IsLoading = false;
            FinishInitialLibraryLoad();
            _loadGate.Release();
        }
    }

    private bool _startupCompleted;

    /// <summary>Completes non-critical startup work after Home is already interactive.</summary>
    public async Task CompleteStartupInitializationAsync(CancellationToken cancellationToken = default)
    {
        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            // A recreated view reuses this view model; restoring twice would duplicate rows of running transfers.
            if (_startupCompleted)
            {
                await ReloadQueueAsync(cancellationToken);
                return;
            }
            _startupCompleted = true;
            RestoreTelegramUploads();
            await LoadDownloadSettingsAsync(cancellationToken);
            await LoadTelegramStateAsync(cancellationToken);
            if (_syncStateStore is not null)
                LastSuccessfulSync = await _syncStateStore.GetLastSuccessfulSyncAsync(cancellationToken);

            var stored = await _repository.GetBooksAsync(cancellationToken);
            foreach (var demo in stored.Where(book => book.Status == "Demo" || book.Id.StartsWith("demo-", StringComparison.Ordinal)).ToArray())
                await _repository.RemoveAsync(demo.Id, cancellationToken);

            await ProfileWorkerStepAsync("recover finished downloads", () => RecoverFinishedDownloadsAsync(cancellationToken), cancellationToken);
            await ProfileWorkerStepAsync("link imports to Audible", () => LinkImportedBooksToAudibleAsync(cancellationToken), cancellationToken);
            await ProfileWorkerStepAsync("merge duplicate local books", () => MergeDuplicateLocalBooksAsync(cancellationToken), cancellationToken);

            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshAudibleBooks(_allBooks);
            _ = ClassifyPodcastsAsync();
            await ReloadQueueAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"background startup initialization failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// A file you imported that is the same book as one in your Audible library becomes that Audible
    /// book: it keeps Audible's information (summary, chapters, cover link, narrator, series) and gains
    /// the playable file and your progress, so the Audible card shows Play and nothing is downloaded twice.
    /// </summary>
    private async Task LinkImportedBooksToAudibleAsync(CancellationToken cancellationToken)
    {
        try
        {
            var all = await _repository.GetBooksAsync(cancellationToken);
            var providers = all.Where(b => b.IsProviderCatalogueEntry && string.IsNullOrWhiteSpace(b.AudioFilePath)).ToList();
            if (providers.Count == 0) return;
            foreach (var local in all.Where(b => b.Source == AudiobookSource.Local && !string.IsNullOrWhiteSpace(b.AudioFilePath)).ToArray())
            {
                var candidates = providers
                    .Select(p => (Book: p, Score: AudibleCatalogLookup.TitleScore(local.Title, p.Title)))
                    .Where(x => x.Score >= 0.85 && AudibleCatalogLookup.AuthorMatches(local.Author, x.Book.Author))
                    .OrderByDescending(x => x.Score).ToArray();
                if (candidates.Length == 0) continue;
                if (candidates.Length > 1 && candidates[0].Score - candidates[1].Score < 0.1 && candidates[0].Score < 1.0) continue;
                var p = candidates[0].Book;
                var linked = p with
                {
                    AudioFilePath = local.AudioFilePath,
                    FileSizeBytes = local.FileSizeBytes,
                    PlaybackPositionMilliseconds = local.PlaybackPositionMilliseconds,
                    LastPlayedUtcTicks = local.LastPlayedUtcTicks,
                    DownloadedUtcTicks = local.DownloadedUtcTicks,
                    ListeningStatus = local.ListeningStatus,
                    Status = "Downloaded",
                    // Audible's information wins; fall back to the file's own only where Audible has none.
                    Chapters = p.Chapters.Count > 0 ? p.Chapters : local.Chapters,
                    Description = string.IsNullOrWhiteSpace(p.Description) ? local.Description : p.Description,
                    Narrator = string.IsNullOrWhiteSpace(p.Narrator) ? local.Narrator : p.Narrator,
                    CoverImagePath = string.IsNullOrWhiteSpace(p.CoverImagePath) ? local.CoverImagePath : p.CoverImagePath
                };
                await _repository.UpsertAsync(linked, cancellationToken);
                await _repository.RemoveAsync(local.Id, cancellationToken);
                providers.Remove(p);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* best effort; the two cards simply stay separate */ }
    }

    private static string FileNameOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        string decoded;
        try { decoded = Uri.UnescapeDataString(path); } catch (Exception) { decoded = path; }
        var i = decoded.LastIndexOfAny(['/', ':', '\\']);
        return (i >= 0 ? decoded[(i + 1)..] : decoded).Trim().ToLowerInvariant();
    }

    /// <summary>
    /// The same file kept in two folders is one book. Cards that point at files of the same size
    /// and the same title or file name are merged; an Audible-linked card is kept first, then the
    /// one with listening progress.
    /// </summary>
    private async Task MergeDuplicateLocalBooksAsync(CancellationToken cancellationToken)
    {
        try
        {
            var books = (await _repository.GetBooksAsync(cancellationToken))
                .Where(b => b.Source is AudiobookSource.Local or AudiobookSource.Audible
                    && !string.IsNullOrEmpty(b.AudioFilePath) && b.FileSizeBytes > 0)
                .ToList();
            var removed = new HashSet<string>();
            foreach (var group in books.GroupBy(b => b.FileSizeBytes).Where(g => g.Count() > 1))
            {
                var ordered = group
                    .OrderByDescending(b => b.IsProviderCatalogueEntry)
                    .ThenByDescending(b => b.LastPlayedUtcTicks)
                    .ThenByDescending(b => b.PlaybackPositionMilliseconds).ToList();
                foreach (var keep in ordered)
                {
                    if (removed.Contains(keep.Id)) continue;
                    foreach (var other in ordered)
                    {
                        if (other.Id == keep.Id || removed.Contains(other.Id)) continue;
                        if (keep.IsProviderCatalogueEntry && other.IsProviderCatalogueEntry) continue;
                        var sameName = FileNameOf(keep.AudioFilePath) == FileNameOf(other.AudioFilePath)
                            && FileNameOf(keep.AudioFilePath).Length > 0;
                        if (!sameName && AudibleCatalogLookup.TitleScore(keep.Title, other.Title) < 0.9) continue;
                        if (keep.PlaybackPositionMilliseconds == 0 && other.PlaybackPositionMilliseconds > 0)
                            await _repository.UpsertAsync(keep with
                            {
                                PlaybackPositionMilliseconds = other.PlaybackPositionMilliseconds,
                                LastPlayedUtcTicks = other.LastPlayedUtcTicks,
                                ListeningStatus = other.ListeningStatus
                            }, cancellationToken);
                        await _repository.RemoveAsync(other.Id, cancellationToken);
                        removed.Add(other.Id);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* best effort */ }
    }

    /// <summary>Link imported books to Audible titles and merge duplicate files; refreshes the lists.</summary>
    public async Task CleanUpLibraryAsync(CancellationToken cancellationToken = default)
    {
        await ProfileWorkerStepAsync("link imports to Audible", () => LinkImportedBooksToAudibleAsync(cancellationToken), cancellationToken);
        await ProfileWorkerStepAsync("merge duplicate local books", () => MergeDuplicateLocalBooksAsync(cancellationToken), cancellationToken);
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshAudibleBooks(_allBooks);
    }

    /// <summary>
    /// If the app was closed or killed after a book's playable copy was written but before the
    /// catalogue was updated, attach that copy now so the book shows up in Downloaded and Library.
    /// </summary>
    private async Task RecoverFinishedDownloadsAsync(CancellationToken cancellationToken)
    {
        if (_audioImportService is null) return;
        try
        {
            var books = await _repository.GetBooksAsync(cancellationToken);
            foreach (var book in books.Where(b => string.IsNullOrWhiteSpace(b.AudioFilePath)))
            {
                if (_audioImportService.FindExistingImport(book.Id) is not { } path) continue;
                await _repository.UpsertAsync(book with
                {
                    AudioFilePath = path,
                    FileSizeBytes = new FileInfo(path).Length,
                    Status = "Downloaded"
                }, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* Recovery is best effort; it must never block start-up. */ }
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default) => InitializeAsync(cancellationToken);

    public void BeginEdit(string audiobookId)
    {
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null || !IsEditableBook(book)) return;
        _editingBookId = book!.Id;
        NewTitle = book.Title;
        NewAuthor = book.Author;
        NewNarrator = book.Narrator;
        NewLength = book.Length;
        NewSeries = book.Series;
        NewGenre = book.Genre;
        NewDate = book.ReleaseDate;
        NewDescription = book.Description;
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(SaveButtonLabel));
        ErrorMessage = string.Empty;
    }

    public void CancelEdit()
    {
        _editingBookId = null;
        ClearEditor();
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(SaveButtonLabel));
        ErrorMessage = string.Empty;
    }

    public async Task AddBookAsync(CancellationToken cancellationToken = default)
    {
        var title = NewTitle.Trim();
        var author = NewAuthor.Trim();
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(author))
        {
            ErrorMessage = "Enter at least the audiobook title and author.";
            return;
        }

        try
        {
            Audiobook book;
            if (_editingBookId is not null)
            {
                var existing = _allBooks.FirstOrDefault(x => x.Id == _editingBookId);
                if (existing is null) { CancelEdit(); ErrorMessage = "This audiobook is no longer in the catalogue."; return; }
                book = existing with { Title = title, Author = author, Narrator = NewNarrator.Trim(), Length = NewLength.Trim(), Series = NewSeries.Trim(), Genre = NewGenre.Trim(), ReleaseDate = NewDate.Trim(), Description = NewDescription.Trim() };
            }
            else
            {
                book = new Audiobook(Guid.NewGuid().ToString("N"), title, author, NewNarrator.Trim(), NewLength.Trim(), "Manually added")
                {
                    Series = NewSeries.Trim(),
                    Genre = NewGenre.Trim(),
                    Description = NewDescription.Trim()
                };
            }

            await _repository.UpsertAsync(book, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            _editingBookId = null;
            ClearEditor();
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(EditorTitle));
            OnPropertyChanged(nameof(SaveButtonLabel));
            ApplyFilter(_allBooks);
            if (SelectedBook?.Id == book.Id) SelectBook(book.Id);
            ErrorMessage = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not save this audiobook to the local catalogue."; }
    }

    public async Task AddChapterAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedBook is null) { ErrorMessage = "Open an audiobook's details before adding a chapter."; return; }
        var title = NewChapterTitle.Trim();
        if (string.IsNullOrWhiteSpace(title)) { ErrorMessage = "Enter a chapter title."; return; }
        if (!TimeSpan.TryParseExact(NewChapterStart.Trim(), [@"m\:ss", @"mm\:ss", @"h\:mm\:ss", @"hh\:mm\:ss"], CultureInfo.InvariantCulture, out var start)
            || start < TimeSpan.Zero || start.TotalMilliseconds > long.MaxValue)
        { ErrorMessage = "Enter a valid start time as mm:ss or hh:mm:ss."; return; }
        var startMilliseconds = (long)start.TotalMilliseconds;
        var chapters = AudiobookChapterService.Normalize(SelectedBook.Chapters).ToList();
        if (chapters.Any(chapter => chapter.StartPositionMilliseconds == startMilliseconds))
        { ErrorMessage = "A chapter already starts at that time. Choose a different start time."; return; }
        try
        {
            var updated = SelectedBook with { Chapters = AudiobookChapterService.Normalize(chapters.Append(new AudiobookChapter(title, startMilliseconds))) };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            SelectBook(updated.Id);
            NewChapterTitle = string.Empty; NewChapterStart = string.Empty;
            ErrorMessage = string.Empty; AudioImportStatus = $"Chapter added to: {updated.Title}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not save this chapter marker."; }
    }

    public async Task RemoveChapterAsync(long startPositionMilliseconds, CancellationToken cancellationToken = default)
    {
        if (SelectedBook is null) return;
        try
        {
            var updated = SelectedBook with { Chapters = AudiobookChapterService.Normalize(SelectedBook.Chapters).Where(chapter => chapter.StartPositionMilliseconds != startPositionMilliseconds).ToArray() };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            SelectBook(updated.Id);
            ErrorMessage = string.Empty; AudioImportStatus = $"Chapter marker removed from: {updated.Title}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not remove this chapter marker."; }
    }

    public async Task RemoveBookAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        try
        {
            var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
            if (book is null || !CanRemove(book)) { ErrorMessage = "Demo entries are protected; only manually added entries can be deleted."; return; }
            if (_editingBookId == audiobookId)
            {
                _editingBookId = null;
                ClearEditor();
                OnPropertyChanged(nameof(IsEditing));
                OnPropertyChanged(nameof(EditorTitle));
                OnPropertyChanged(nameof(SaveButtonLabel));
                OnPropertyChanged(nameof(IsEditVisible));
            }
            if (SelectedBook?.Id == audiobookId) SelectedBook = null;
            if (_detailBook?.Id == audiobookId)
            {
                _detailBook = null;
                _isBookDetailsVisible = false;
                _isEditVisible = false;
                OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
                OnPropertyChanged(nameof(IsBookDetailsVisible));
                OnPropertyChanged(nameof(DetailBookDescription));
            }
            if (_menuBook?.Id == audiobookId)
            {
                _menuBook = null;
                _isBookMenuVisible = false;
                _isInfoVisible = false;
                OnPropertyChanged(nameof(MenuBook)); OnPropertyChanged(nameof(MenuCanScan));
                OnPropertyChanged(nameof(IsBookMenuVisible));
                OnPropertyChanged(nameof(IsInfoVisible));
            }
            _selectedAudiobookIds.Remove(audiobookId);
            RaiseSelectionState();
            RaiseNavigationState();
            if (book.Source is AudiobookSource.Audible or AudiobookSource.Telegram)
            {
                // A catalogue title (Audible, Telegram): forget only the copy on this device. Your own files are never deleted;
                // a copy the app made itself is.
                // Audio that another card or import also uses stays on the device.
                var usedElsewhere = _allBooks.Where(other => other.Id != book.Id)
                    .SelectMany(other => other.Tracks.Select(t => t.Path).Append(other.AudioFilePath))
                    .Where(p => !string.IsNullOrWhiteSpace(p)).ToHashSet(StringComparer.Ordinal);
                var path = book.AudioFilePath;
                if (!string.IsNullOrWhiteSpace(path) && !AudioPath.IsReference(path) && !usedElsewhere.Contains(path))
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
                }
                foreach (var track in book.Tracks)
                {
                    if (!string.IsNullOrWhiteSpace(track.Path) && !AudioPath.IsReference(track.Path) && !usedElsewhere.Contains(track.Path))
                    {
                        try { if (File.Exists(track.Path)) File.Delete(track.Path); } catch (Exception) { }
                    }
                }
                await _repository.UpsertAsync(book with
                {
                    AudioFilePath = null,
                    Tracks = Array.Empty<AudioTrack>(),
                    FileSizeBytes = 0,
                    PlaybackPositionMilliseconds = 0,
                    LastPlayedUtcTicks = 0,
                    ListeningStatus = "Not started",
                    Status = book.Source == AudiobookSource.Telegram ? TelegramCatalogueBuilder.SourceStatus : "Library"
                }, cancellationToken);
            }
            else
            {
                if (book.Source == AudiobookSource.Torrent)
                {
                    // The app made these copies itself; the entry and its staging data go too.
                    var sharedPaths = _allBooks.Where(other => other.Id != book.Id)
                        .SelectMany(other => other.Tracks.Select(t => t.Path).Append(other.AudioFilePath)).ToHashSet(StringComparer.Ordinal);
                    foreach (var path in book.Tracks.Select(t => t.Path).Append(book.AudioFilePath).Where(p => !string.IsNullOrWhiteSpace(p) && !AudioPath.IsReference(p) && !sharedPaths.Contains(p!)))
                    {
                        try { if (File.Exists(path)) File.Delete(path!); } catch (Exception) { }
                    }
                    if (_torrentLibrary is not null) await _torrentLibrary.ForgetAsync(audiobookId, cancellationToken);
                }
                await _repository.RemoveAsync(audiobookId, cancellationToken);
            }
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshAudibleBooks(_allBooks);
            ErrorMessage = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not delete this audiobook from the local catalogue."; }
    }


    private static string NormalizeTitle(string value)
    {
        var chars = value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// If an imported file's title matches a book in the user's Audible library, borrow the
    /// summary, series, genre, narrator and cover from the catalogue. Nothing is changed when
    /// there is no clear (exact normalised title) match.
    /// </summary>
    internal Audiobook EnrichFromAudibleCatalogue(Audiobook book)
    {
        var key = NormalizeTitle(book.Title);
        if (key.Length < 3) return book;
        var matches = _allBooks
            .Where(x => x.IsProviderCatalogueEntry && NormalizeTitle(x.Title) == key)
            .Take(2).ToList();
        if (matches.Count != 1) return book;
        var m = matches[0];
        return book with
        {
            Author = string.IsNullOrWhiteSpace(book.Author) ? m.Author : book.Author,
            Narrator = string.IsNullOrWhiteSpace(book.Narrator) ? m.Narrator : book.Narrator,
            Description = string.IsNullOrWhiteSpace(book.Description) ? m.Description : book.Description,
            Series = string.IsNullOrWhiteSpace(book.Series) ? m.Series : book.Series,
            Genre = string.IsNullOrWhiteSpace(book.Genre) ? m.Genre : book.Genre,
            CoverImageUrl = string.IsNullOrWhiteSpace(book.CoverImageUrl) ? m.CoverImageUrl : book.CoverImageUrl
        };
    }

    public enum ImportOutcome { Imported, Duplicate, Failed }

    /// <summary>True when this file is already in the library: same address, or same size and file name.</summary>
    private bool IsAlreadyImported(string fileName, long sizeBytes, string? reference)
    {
        foreach (var x in _allBooks)
        {
            if (string.IsNullOrEmpty(x.AudioFilePath)) continue;
            if (reference is not null && string.Equals(x.AudioFilePath, reference, StringComparison.Ordinal)) return true;
            if (sizeBytes > 0 && x.FileSizeBytes == sizeBytes)
            {
                string decoded;
                try { decoded = Uri.UnescapeDataString(x.AudioFilePath); } catch (Exception) { decoded = x.AudioFilePath; }
                if (decoded.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                    || decoded.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase)
                    || decoded.EndsWith(":" + fileName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Several audio files (or a folder of them) become ONE audiobook, put in natural order (2 before 10).</summary>
    public async Task<ImportOutcome> ImportFilesAsOneAudiobookAsync(
        IReadOnlyList<(string FileName, string Reference, Func<Task<Stream>> Open)> files, string? title = null, CancellationToken cancellationToken = default)
    {
        if (_audiobookFileImportService is null || files.Count == 0)
        {
            AudioImportStatus = "Audiobook file import is unavailable on this platform.";
            return ImportOutcome.Failed;
        }
        var streams = new List<Stream>();
        try
        {
            AudioImportStatus = $"Reading {files.Count} files as one audiobook…";
            var sources = new List<AudioTrackSource>();
            foreach (var f in files)
            {
                var stream = await f.Open();
                streams.Add(stream);
                sources.Add(new AudioTrackSource(f.FileName, f.Reference, stream));
            }
            var id = Guid.NewGuid().ToString("N");
            var imported = await _audiobookFileImportService.ImportTracksReferenceAsync(id, sources, cancellationToken);
            var name = !string.IsNullOrWhiteSpace(title) ? title!
                : !string.IsNullOrWhiteSpace(imported.Title) ? imported.Title
                : Path.GetFileNameWithoutExtension(files[0].FileName);
            var book = new Audiobook(id, name, imported.Author, imported.Narrator, imported.Length, "Imported")
            {
                AudioFilePath = imported.AudioFilePath,
                CoverImagePath = imported.CoverImagePath,
                Description = imported.Description,
                FileSizeBytes = imported.FileSizeBytes,
                DurationMilliseconds = imported.DurationMilliseconds,
                Chapters = imported.Chapters,
                Tracks = imported.Tracks
            };
            book = EnrichFromAudibleCatalogue(book);
            await _repository.UpsertAsync(book, cancellationToken);
            await LinkImportedBooksToAudibleAsync(cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            AudioImportStatus = $"Imported {name} from {files.Count} files, {imported.Chapters.Count} chapters.";
            return ImportOutcome.Imported;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AudioImportStatus = "Audiobook import cancelled.";
            return ImportOutcome.Failed;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("import as one audiobook failed: " + ex.GetType().Name + ": " + ex.Message);
            AudioImportStatus = "Could not import these files as one audiobook.";
            return ImportOutcome.Failed;
        }
        finally { foreach (var st in streams) { try { await st.DisposeAsync(); } catch (Exception) { } } }
    }

    public async Task<ImportOutcome> ImportAudiobookAsync(
        string fileName, Stream source, CancellationToken cancellationToken = default, string? reference = null)
    {
        if (_audiobookFileImportService is null)
        {
            AudioImportStatus = "Audiobook file import is unavailable on this platform.";
            return ImportOutcome.Failed;
        }

        long knownSize = 0;
        try { if (source.CanSeek) knownSize = source.Length; } catch (Exception) { }
        if (IsAlreadyImported(fileName, knownSize, reference))
        {
            AudioImportStatus = $"{Path.GetFileNameWithoutExtension(fileName)} is already in your library.";
            return ImportOutcome.Duplicate;
        }

        // This entry point is deliberately metadata-only. A missing durable file reference
        // must never trigger ImportAsync, because that method copies the entire audio stream
        // into private app storage and can consume gigabytes.
        if (!AudioPath.IsReference(reference))
        {
            AudioImportStatus = "Metadata-only import requires a persistent Android file reference. Re-select the audiobook or its parent folder.";
            return ImportOutcome.Failed;
        }

        var id = Guid.NewGuid().ToString("N");
        try
        {
            AudioImportStatus = "Reading audiobook metadata without copying the audio file…";
            var imported = await _audiobookFileImportService.ImportReferenceAsync(
                id, fileName, reference!, source, cancellationToken);
            var title = string.IsNullOrWhiteSpace(imported.Title)
                ? Path.GetFileNameWithoutExtension(fileName) : imported.Title;
            var book = new Audiobook(id, title, imported.Author, imported.Narrator, imported.Length, "Imported")
            {
                AudioFilePath = imported.AudioFilePath,
                CoverImagePath = imported.CoverImagePath,
                Description = imported.Description,
                FileSizeBytes = imported.FileSizeBytes,
                DurationMilliseconds = imported.DurationMilliseconds,
                Chapters = imported.Chapters
            };
            if (IsAlreadyImported(fileName, imported.FileSizeBytes, reference)
                || _allBooks.Any(x => !x.IsProviderCatalogueEntry && !string.IsNullOrEmpty(x.AudioFilePath)
                    && x.FileSizeBytes > 0 && x.FileSizeBytes == imported.FileSizeBytes
                    && AudibleCatalogLookup.TitleScore(x.Title, title) >= 0.9))
            {
                AudioImportStatus = $"{title} is already in your library.";
                return ImportOutcome.Duplicate;
            }
            book = EnrichFromAudibleCatalogue(book);
            await _repository.UpsertAsync(book, cancellationToken);
            await LinkImportedBooksToAudibleAsync(cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            AudioImportStatus = imported.Chapters.Count > 0
                ? $"Imported {title}. Found {imported.Chapters.Count} chapters and {(imported.CoverImagePath is null ? "no embedded cover" : "embedded cover artwork")}."
                : $"Imported {title}. {(imported.CoverImagePath is null ? "No embedded cover artwork was found." : "Embedded cover artwork was imported.")} Chapter markers were not present in the file.";
            ErrorMessage = string.Empty;
            return ImportOutcome.Imported;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AudioImportStatus = "Audiobook import cancelled.";
            return ImportOutcome.Failed;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"import failed {fileName}: {ex.GetType().Name}: {ex.Message}");
            AudioImportStatus = "Could not import this audiobook. Check that the file is a supported audio format and try again.";
            return ImportOutcome.Failed;
        }
    }

    public async Task ImportAudioAsync(string audiobookId, string fileName, Stream source, CancellationToken cancellationToken = default)
    {
        if (_audioImportService is null) { AudioImportStatus = "Local audio import is unavailable."; return; }
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null) { AudioImportStatus = "Select an audiobook in your catalogue first."; return; }
        try
        {
            AudioImportStatus = "Importing audio…";
            var path = await _audioImportService.ImportAsync(audiobookId, fileName, source, cancellationToken);
            var updated = book with { AudioFilePath = path };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            AudioImportStatus = "Audio attached to: " + book.Title;
            ErrorMessage = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { AudioImportStatus = "Audio import cancelled."; }
        catch (Exception) { AudioImportStatus = "Could not import this audio file. Choose a supported audio file and try again."; }
    }
    private static readonly HttpClient ScanHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// Fills in missing summary, author, narrator, series and cover for a local book from
    /// Audible. Only fields that are empty are filled; if no clear match is found nothing changes.
    /// </summary>
    public async Task ScanBookInfoAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null || IsScanningInfo) return;
        IsScanningInfo = true;
        AudioImportStatus = "Searching Audible for " + book.Title + "…";
        try
        {
            // 1) Your synced Audible library first (no network needed), 2) Audible's public catalogue.
            AudibleCatalogMatch? match = null;
            var fromLibrary = false;
            var library = _allBooks
                .Where(x => x.IsProviderCatalogueEntry && x.Id != book.Id)
                .Select(x => (Book: x, Score: AudibleCatalogLookup.TitleScore(book.Title, x.Title)
                    + (AudibleCatalogLookup.AuthorMatches(book.Author, x.Author) ? 0.05 : -1)))
                .Where(x => x.Score >= 0.65)
                .OrderByDescending(x => x.Score)
                .ToArray();
            if (library.Length > 0 && (library.Length == 1 || library[0].Score - library[1].Score >= 0.1 || library[0].Score >= 1.0))
            {
                var l = library[0].Book;
                match = new AudibleCatalogMatch(l.Title, l.Author, l.Narrator, l.Description, l.Series, l.CoverImageUrl);
                fromLibrary = true;
            }
            if (match is null)
            {
                var lookup = new AudibleCatalogLookup(ScanHttp);
                match = await lookup.FindAsync(book.Title, book.Author, cancellationToken);
            }
            if (match is null)
            {
                AudioImportStatus = "No clear match was found on Audible. Nothing was changed.";
                return;
            }

            var updated = book with
            {
                Author = string.IsNullOrWhiteSpace(book.Author) ? match.Author : book.Author,
                Narrator = string.IsNullOrWhiteSpace(book.Narrator) ? match.Narrator : book.Narrator,
                Description = string.IsNullOrWhiteSpace(book.Description) ? match.Description : book.Description,
                Series = string.IsNullOrWhiteSpace(book.Series) ? match.Series : book.Series
            };
            if (CoverMissing(book) &&
                match.CoverUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var bytes = await ScanHttp.GetByteArrayAsync(match.CoverUrl, cancellationToken);
                    if (_coverArtImportService is not null && bytes.Length > 0)
                    {
                        using var ms = new MemoryStream(bytes);
                        var path = await _coverArtImportService.ImportAsync(audiobookId, "cover.jpg", ms, cancellationToken);
                        updated = updated with { CoverImagePath = path };
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { /* keep the text info even if the picture fails */ }
            }

            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshFilteredLocalAudioBooks();
            if (SelectedBook?.Id == audiobookId) SelectBook(audiobookId);
            if (_detailBook?.Id == audiobookId)
                _detailBook = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
            if (_menuBook?.Id == audiobookId)
                _menuBook = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
            RaiseDetailBookChanged();
            OnPropertyChanged(nameof(MenuBook)); OnPropertyChanged(nameof(MenuCanScan));
            AudioImportStatus = (fromLibrary ? "Book info matched from your Audible library: " : "Book info updated from Audible: ") + match.Title;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { AudioImportStatus = "Scan cancelled."; }
        catch (Exception) { AudioImportStatus = "Could not reach Audible. Check your connection and try again."; }
        finally
        {
            IsScanningInfo = false;
            OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(MenuCanScan));
        }
    }

    public async Task ImportCoverArtAsync(string audiobookId, string fileName, Stream source, CancellationToken cancellationToken = default)
    {
        if (_coverArtImportService is null) { AudioImportStatus = "Cover artwork import is unavailable."; return; }
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null) { AudioImportStatus = "Select an audiobook in your catalogue first."; return; }
        try
        {
            AudioImportStatus = "Importing cover artwork…";
            var path = await _coverArtImportService.ImportAsync(audiobookId, fileName, source, cancellationToken);
            var updated = book with { CoverImagePath = path };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            if (SelectedBook?.Id == audiobookId) SelectBook(audiobookId);
            AudioImportStatus = "Cover artwork saved for: " + book.Title;
            ErrorMessage = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { AudioImportStatus = "Cover artwork import cancelled."; }
        catch (Exception) { AudioImportStatus = "Could not import this cover image. Choose a valid JPG, PNG or WebP image and try again."; }
    }

    /// <summary>Persist a safe resume position for a locally imported audiobook.</summary>
    public async Task SavePlaybackPositionAsync(string audiobookId, long positionMilliseconds, CancellationToken cancellationToken = default)
    {
        if (positionMilliseconds < 0) positionMilliseconds = 0;
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null || string.IsNullOrWhiteSpace(book.AudioFilePath)) return;
        try
        {
            var updated = book with { PlaybackPositionMilliseconds = positionMilliseconds, LastPlayedUtcTicks = positionMilliseconds > 0 ? DateTime.UtcNow.Ticks : book.LastPlayedUtcTicks };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { AudioImportStatus = "Could not save playback position."; }
    }

    /// <summary>Automatically move a locally playable audiobook into the In progress state when playback begins.</summary>
    public async Task MarkPlaybackStartedAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null || string.IsNullOrWhiteSpace(book.AudioFilePath) || book.ListeningStatus == "In progress")
            return;

        try
        {
            await _repository.UpsertAsync(book with { ListeningStatus = "In progress" }, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            AudioImportStatus = "Playback started, but listening progress could not be saved.";
        }
    }

    /// <summary>
    /// Mark a locally imported audiobook Finished after the player reports natural
    /// end-of-file. Reset the resume point so replay starts from the beginning.
    /// </summary>
    public async Task MarkPlaybackCompletedAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(x => x.Id == audiobookId);
        if (book is null || string.IsNullOrWhiteSpace(book.AudioFilePath))
            return;

        if (book.ListeningStatus == "Finished" && book.PlaybackPositionMilliseconds == 0)
            return;

        try
        {
            var updated = book with
            {
                ListeningStatus = "Finished",
                PlaybackPositionMilliseconds = 0
            };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            AudioImportStatus = "Playback finished, but listening progress could not be saved.";
        }
    }

    public long GetResumePositionMilliseconds(string audiobookId)
        => _allBooks.FirstOrDefault(x => x.Id == audiobookId)?.PlaybackPositionMilliseconds ?? 0;

    public async Task EnqueueAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(audiobookId))
            return;

        try
        {
            if (AudiobookIds.IsAudible(audiobookId))
            {
                var providerTitle = _allBooks.FirstOrDefault(book => book.Id == audiobookId)?.Title
                    ?? "Audible audiobook";
                await _downloadQueue.EnqueueProviderAsync(audiobookId, providerTitle, cancellationToken);
            }
            else
            {
                await _downloadQueue.EnqueueAsync(audiobookId, cancellationToken);
            }
            await ReloadQueueAsync(cancellationToken);
            ErrorMessage = string.Empty;
            DownloadSettingsStatus = AudiobookIds.IsAudible(audiobookId)
                ? "Added to the Audible download queue. VØRATH will request an Audible-issued offline licence and save the granted file to your selected folder."
                : "Added to the download queue.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not update the local download queue."; }
    }

    /// <summary>Queues a download for a catalogue book from a non-Audible source (Telegram, later torrents).</summary>
    public async Task EnqueueSourceDownloadAsync(Audiobook book, CancellationToken cancellationToken = default)
    {
        if (book.Source is AudiobookSource.Local or AudiobookSource.Audible) return;
        try
        {
            await _downloadQueue.EnqueueAsync(book.Id, cancellationToken);
            await ReloadQueueAsync(cancellationToken);
            ErrorMessage = string.Empty;
            DownloadSettingsStatus = "Added to the download queue.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            ErrorMessage = "Could not add this book to the download queue.";
            DownloadSettingsStatus = ErrorMessage;
        }
    }

    public async Task EnqueueAudibleDownloadAsync(
        string audiobookId,
        string displayTitle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(audiobookId) ||
            !AudiobookIds.IsAudible(audiobookId) ||
            string.IsNullOrWhiteSpace(displayTitle))
            return;

        try
        {
            await _downloadQueue.EnqueueProviderAsync(audiobookId, displayTitle, cancellationToken);
            await ReloadQueueAsync(cancellationToken);
            ErrorMessage = string.Empty;
            DownloadSettingsStatus = "Added to the Audible download queue. Downloads will run one at a time.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            ErrorMessage = "Could not add this Audible title to the persistent download queue.";
            DownloadSettingsStatus = ErrorMessage;
        }
    }

    public async Task EnqueueAuthorizedDownloadAsync(
        string audiobookId,
        string sourceUrl,
        CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(item => string.Equals(item.Id, audiobookId, StringComparison.Ordinal));
        if (book is null || !book.CanQueueDownload)
        {
            DownloadSettingsStatus = "Only local audiobook entries can use a direct audio URL. Audible titles stay in the official Audible app.";
            return;
        }

        if (!_downloadSettings.HasSelectedDirectory)
        {
            DownloadSettingsStatus = "Choose a download folder in Settings before starting a download.";
            return;
        }

        try
        {
            var uri = AuthorizedAudioDownloadUrl.Parse(sourceUrl);
            var existing = QueueItems.FirstOrDefault(item => item.AudiobookId == audiobookId);
            if (existing?.Status == DownloadStatus.Completed)
            {
                DownloadSettingsStatus = "This audiobook is already downloaded. Remove its completed queue entry before downloading it again.";
                return;
            }

            await _downloadQueue.EnqueueAuthorizedAsync(
                audiobookId, uri.AbsoluteUri, book.Title, cancellationToken);
            await ReloadQueueAsync(cancellationToken);
            DownloadSettingsStatus = "Added to the download queue. The direct URL is kept only in the app-private queue and is not included in backups.";
            ErrorMessage = string.Empty;
        }
        catch (ArgumentException exception)
        {
            DownloadSettingsStatus = exception.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            DownloadSettingsStatus = "Could not add this audio URL to the download queue.";
        }
    }

    public void SetDownloadQueueRunning(bool isRunning)
    {
        if (_isDownloadQueueRunning == isRunning) return;
        _isDownloadQueueRunning = isRunning;
        OnPropertyChanged(nameof(IsDownloadQueueRunning));
        OnPropertyChanged(nameof(DownloadQueueActionLabel));
    }

    public void ReportDownloadProgress(DownloadQueueProgress? progress)
    {
        // With parallel downloads, the header follows one book (the first downloading one);
        // every book still updates its own row below.
        var leadId = ActiveDownloadAudiobookId;
        if (progress is null || leadId is null ||
            string.Equals(leadId, progress.AudiobookId, StringComparison.Ordinal) ||
            _activeDownloadProgress is null)
            _activeDownloadProgress = progress;
        if (progress is not null && _isDownloadQueueRunning)
        {
            for (var index = 0; index < QueueItems.Count; index++)
            {
                var current = QueueItems[index];
                if (!string.Equals(current.AudiobookId, progress.AudiobookId, StringComparison.Ordinal))
                    continue;
                if (current.Status is DownloadStatus.Queued or DownloadStatus.Downloading)
                {
                    QueueItems[index] = current with
                    {
                        Status = DownloadStatus.Downloading,
                        BytesReceived = Math.Max(current.BytesReceived, progress.BytesReceived),
                        TotalBytes = progress.TotalBytes is > 0 ? progress.TotalBytes : current.TotalBytes,
                        Stage = progress.Stage,
                        StagePercent = progress.Percentage
                    };
                    OnPropertyChanged(nameof(QueueSummaryLabel));
                }
                break;
            }
        }
        NotifyActiveDownloadChanged();
    }

    private void NotifyActiveDownloadChanged()
    {
        OnPropertyChanged(nameof(HasActiveDownloadProgress));
        OnPropertyChanged(nameof(ActiveDownloadAudiobookId));
        OnPropertyChanged(nameof(ActiveDownloadPercentLabel));
        OnPropertyChanged(nameof(ShowQueueActionButton));
        OnPropertyChanged(nameof(ActiveDownloadToggleLabel));
        OnPropertyChanged(nameof(ActiveDownloadProgressTitle));
        OnPropertyChanged(nameof(ActiveDownloadProgressLabel));
        OnPropertyChanged(nameof(ActiveDownloadStage));
        OnPropertyChanged(nameof(ActiveDownloadProgressPercent));
    }

    public async Task RefreshDownloadQueueAsync(CancellationToken cancellationToken = default)
        => await ReloadQueueAsync(cancellationToken);

    public async Task MarkWidevineOfflineAvailableAsync(
        string audiobookId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(audiobookId))
            return;

        var book = _allBooks.FirstOrDefault(item =>
            string.Equals(item.Id, audiobookId, StringComparison.Ordinal));
        if (book is null || !book.IsProviderCatalogueEntry || book.IsWidevineOfflineAvailable)
            return;

        await _repository.UpsertAsync(
            book with { IsWidevineOfflineAvailable = true }, cancellationToken).ConfigureAwait(false);
        _allBooks = await _repository.GetBooksAsync(cancellationToken).ConfigureAwait(false);
        ApplyFilter(_allBooks);
        RefreshAudibleBooks(_allBooks);

        if (_detailBook is not null &&
            string.Equals(_detailBook.Id, audiobookId, StringComparison.Ordinal))
        {
            _detailBook = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(DetailAudibleAvailabilityLabel));
            OnPropertyChanged(nameof(DetailProtectedDownloadLabel));
            OnPropertyChanged(nameof(HasProtectedDetailDownload));
        }
    }

    public async Task MarkWidevineOfflineRemovedAsync(
        string audiobookId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(audiobookId))
            return;

        var book = _allBooks.FirstOrDefault(item =>
            string.Equals(item.Id, audiobookId, StringComparison.Ordinal));
        if (book is null || !book.IsProviderCatalogueEntry || !book.IsWidevineOfflineAvailable)
            return;

        await _repository.UpsertAsync(
            book with { IsWidevineOfflineAvailable = false }, cancellationToken).ConfigureAwait(false);
        _allBooks = await _repository.GetBooksAsync(cancellationToken).ConfigureAwait(false);
        ApplyFilter(_allBooks);
        RefreshAudibleBooks(_allBooks);

        if (_detailBook is not null &&
            string.Equals(_detailBook.Id, audiobookId, StringComparison.Ordinal))
        {
            _detailBook = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(DetailAudibleAvailabilityLabel));
            OnPropertyChanged(nameof(DetailProtectedDownloadLabel));
            OnPropertyChanged(nameof(HasProtectedDetailDownload));
        }
    }

    /// <summary>
    /// Clears catalogue "offline available" labels only after account-wide
    /// device cleanup has succeeded during Audible disconnect.
    /// </summary>
    public async Task ClearAllWidevineOfflineFlagsAsync(CancellationToken cancellationToken = default)
    {
        var changed = _allBooks
            .Where(book => book.IsProviderCatalogueEntry && book.IsWidevineOfflineAvailable)
            .ToArray();
        if (changed.Length == 0)
            return;

        var changedIds = changed.Select(book => book.Id).ToHashSet(StringComparer.Ordinal);
        var updated = _allBooks
            .Select(book => changedIds.Contains(book.Id)
                ? book with { IsWidevineOfflineAvailable = false }
                : book)
            .ToArray();
        await _repository.ReplaceAllAsync(updated, cancellationToken).ConfigureAwait(false);

        _allBooks = await _repository.GetBooksAsync(cancellationToken).ConfigureAwait(false);
        ApplyFilter(_allBooks);
        RefreshAudibleBooks(_allBooks);
        if (_detailBook is not null && changedIds.Contains(_detailBook.Id))
        {
            _detailBook = _allBooks.FirstOrDefault(book => book.Id == _detailBook.Id);
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(DetailAudibleAvailabilityLabel));
            OnPropertyChanged(nameof(DetailProtectedDownloadLabel));
            OnPropertyChanged(nameof(HasProtectedDetailDownload));
        }
    }

    public async Task RefreshLibraryAfterDownloadAsync(CancellationToken cancellationToken = default)
    {
        _allBooks = await _repository.GetBooksAsync(cancellationToken);
        ApplyFilter(_allBooks);
        RefreshAudibleBooks(_allBooks);
        if (_detailBook is not null)
        {
            _detailBook = _allBooks.FirstOrDefault(book => book.Id == _detailBook.Id);
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailCanScan));
            OnPropertyChanged(nameof(DetailAudibleAvailabilityLabel));
            OnPropertyChanged(nameof(DetailProtectedDownloadLabel));
            OnPropertyChanged(nameof(HasPlayableDetailAudio));
            OnPropertyChanged(nameof(HasProtectedDetailDownload));
        }
    }

    private static string FormatDownloadBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.0} {units[unit]}";
    }

    public Task RetryFailedAsync(string audiobookId, CancellationToken cancellationToken = default) => EnqueueAsync(audiobookId, cancellationToken);

    public async Task RemoveFromQueueAsync(string audiobookId, CancellationToken cancellationToken = default)
    {
        try { await _downloadQueue.RemoveAsync(audiobookId, cancellationToken); await ReloadQueueAsync(cancellationToken); ErrorMessage = string.Empty; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ErrorMessage = "Could not remove the item from the local download queue."; }
    }

    private void ClearEditor() { NewTitle = string.Empty; NewAuthor = string.Empty; NewNarrator = string.Empty; NewLength = string.Empty; NewSeries = string.Empty; NewGenre = string.Empty; NewDate = string.Empty; NewDescription = string.Empty; NewChapterTitle = string.Empty; NewChapterStart = string.Empty; }

    private HashSet<string> _activeQueueIds = new(StringComparer.Ordinal);

    private async Task ReloadQueueAsync(CancellationToken cancellationToken)
    {
        var items = await _downloadQueue.GetItemsAsync(cancellationToken);
        var activeIds = items
            .Where(item => item.Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused)
            .Select(item => item.AudiobookId)
            .ToHashSet(StringComparer.Ordinal);
        var activeChanged = !activeIds.SetEquals(_activeQueueIds);
        var finishedSomething = _activeQueueIds.Any(id => !activeIds.Contains(id));
        _activeQueueIds = activeIds;
        if (finishedSomething)
        {
            // A download just finished and was scanned: show its cover and details on every card straight away.
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshTelegramBooks(_allBooks);
            RefreshTorrentBooks(_allBooks);
        }
        var booksById = _allBooks.ToDictionary(book => book.Id, StringComparer.Ordinal);
        QueueItems.Clear();
        foreach (var item in items)
        {
            // A finished download moves to the Downloaded audiobooks section.
            if (item.Status == DownloadStatus.Completed &&
                booksById.TryGetValue(item.AudiobookId, out var finishedBook) &&
                !string.IsNullOrWhiteSpace(finishedBook.AudioFilePath))
                continue;
            // Telegram and torrent downloads are scanned and registered once saved, so a finished one never stays here.
            if (item.Status == DownloadStatus.Completed && (AudiobookIds.IsTelegram(item.AudiobookId) || AudiobookIds.IsTorrent(item.AudiobookId) || AudiobookIds.IsLibriVox(item.AudiobookId)))
                continue;
            if (string.IsNullOrWhiteSpace(item.DisplayTitle) &&
                booksById.TryGetValue(item.AudiobookId, out var book))
                QueueItems.Add(item with { DisplayTitle = $"{book.Title} — {book.Author}" });
            else
                QueueItems.Add(item);
        }
        OnPropertyChanged(nameof(IsQueueEmpty));
        OnPropertyChanged(nameof(HasPendingDownloadItems));
        OnPropertyChanged(nameof(QueueCountLabel));
        OnPropertyChanged(nameof(QueueSummaryLabel));
        OnPropertyChanged(nameof(DownloadQueueActionLabel));
        NotifyActiveDownloadChanged();
        if (activeChanged) RefreshAudibleBooks(_allBooks);
    }

    private Audiobook[] _audibleMatches = [];
    private string _lastAudibleQuery = string.Empty;

    private void FillAudibleBooks()
    {
        // Keep the entire catalogue and its count in memory, but attach a bounded
        // batch of cards to the visual tree. The scroll handler appends more
        // automatically as the reader approaches the bottom of the list.
        ReconcileAudiobookCollection(AudibleBooks, _audibleMatches);
        ReconcileAudiobookCollection(
            VisibleAudibleBooks,
            _audibleMatches.Take(Math.Min(_audibleShown, _audibleMatches.Length)).ToArray());
    }

    public void LoadMoreAudibleBooks()
    {
        var start = VisibleAudibleBooks.Count;
        if (start >= AudibleBooks.Count) return;
        var next = AudibleBooks.Skip(start).Take(AudiblePageIncrement).ToArray();
        if (next.Length == 0) return;
        if (VisibleAudibleBooks is RangeObservableCollection<Audiobook> batched)
            batched.AddRange(next);
        else
            foreach (var book in next) VisibleAudibleBooks.Add(book);
    }

    private void RefreshAudibleCatalogueBooks(IReadOnlyList<Audiobook> source)
    {
        var query = AudibleSearchText.Trim();
        var books = source
            .Where(book => AudiobookIds.IsAudible(book.Id) && string.IsNullOrEmpty(book.ParentAsin))
            .Where(book => string.IsNullOrWhiteSpace(query)
                || book.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || book.Author.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(book => book.NewestFirstTicks)
            .ThenBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!string.Equals(_lastAudibleQuery, query, StringComparison.Ordinal))
            _audibleShown = AudiblePageSize;
        _lastAudibleQuery = query;
        _audibleMatches = books;
        FillAudibleBooks();
        OnPropertyChanged(nameof(HasAudibleBooks));
        OnPropertyChanged(nameof(HasNoAudibleBooks));
        OnPropertyChanged(nameof(AudibleLibraryEmptyMessage));
    }

    private void RefreshAudibleBooks(IReadOnlyList<Audiobook> source)
    {
        var pendingSearch = Interlocked.Exchange(ref _audibleSearchDebounceCancellation, null);
        if (pendingSearch is not null)
        {
            pendingSearch.Cancel();
            pendingSearch.Dispose();
        }

        RefreshAudibleCatalogueBooks(source);
        var downloaded = source
            .Where(book => (AudiobookIds.IsAudible(book.Id) || AudiobookIds.IsTelegram(book.Id) || AudiobookIds.IsTorrent(book.Id) || AudiobookIds.IsLibriVox(book.Id))
                && !string.IsNullOrWhiteSpace(book.AudioFilePath)
                // A book that is still being saved belongs to the queue card only, never to both lists.
                && !_activeQueueIds.Contains(book.Id))
            .OrderByDescending(book => book.NewestFirstTicks)
            .ThenBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ReplaceCollection(DownloadedBooks, downloaded);
        RefreshVisibleDownloadedBooks();
        OnPropertyChanged(nameof(HasDownloadedBooks));
        OnPropertyChanged(nameof(HasNoDownloadedBooks));
        OnPropertyChanged(nameof(DownloadedCountLabel));
        RefreshTelegramBooks(source);
        RefreshTorrentBooks(source);
    }

    private void RefreshRecentlyPlayedBooks()
    {
        var books = _allBooks
            .Where(book => !string.IsNullOrWhiteSpace(book.AudioFilePath) && book.PlaybackPositionMilliseconds > 0)
            .OrderByDescending(book => book.LastPlayedUtcTicks)
            .ThenByDescending(book => book.PlaybackPositionMilliseconds)
            .ThenBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .Take(1)
            .ToArray();
        ReplaceCollection(RecentlyPlayedBooks, books);
        OnPropertyChanged(nameof(HasRecentlyPlayedBooks));
        OnPropertyChanged(nameof(HasNoRecentlyPlayedBooks));
    }

    private int _localProjectionGeneration;
    private int _localFilterGeneration;
    private CancellationTokenSource? _localProjectionCancellation;
    private CancellationTokenSource? _localFilterCancellation;

    private sealed record LocalAudioProjection(
        Audiobook[] All,
        Audiobook[] Filtered,
        Audiobook[] RecentlyPlayed,
        string Filter);

    private static LocalAudioProjection BuildLocalAudioProjection(
        IReadOnlyList<Audiobook> source,
        IReadOnlySet<string> selectedIds,
        string filter,
        CancellationToken cancellationToken)
    {
        var ordered = new List<(Audiobook Book, int SourceIndex)>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            if ((i & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var book = source[i];
            if (!string.IsNullOrWhiteSpace(book.AudioFilePath))
                ordered.Add((book with { IsSelectedForBulkAction = selectedIds.Contains(book.Id) }, i));
        }

        cancellationToken.ThrowIfCancellationRequested();
        ordered.Sort(static (left, right) =>
        {
            var date = right.Book.NewestFirstTicks.CompareTo(left.Book.NewestFirstTicks);
            if (date != 0) return date;
            var title = StringComparer.OrdinalIgnoreCase.Compare(left.Book.Title, right.Book.Title);
            return title != 0 ? title : left.SourceIndex.CompareTo(right.SourceIndex);
        });
        var all = ordered.Select(item => item.Book).ToArray();
        var filtered = all.Where(book => filter == "All" || book.ListeningStatus == filter).ToArray();
        var recentlyPlayed = source
            .Where(book => !string.IsNullOrWhiteSpace(book.AudioFilePath) && book.PlaybackPositionMilliseconds > 0)
            .OrderByDescending(book => book.LastPlayedUtcTicks)
            .ThenByDescending(book => book.PlaybackPositionMilliseconds)
            .ThenBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .Take(1)
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        return new LocalAudioProjection(all, filtered, recentlyPlayed, filter);
    }

    private void RefreshLocalAudioBooks(IReadOnlyList<Audiobook> source)
    {
        var snapshot = source.ToArray();
        var selectedIds = _selectedAudiobookIds.ToHashSet(StringComparer.Ordinal);
        var filter = _listeningStatusFilter;
        var generation = Interlocked.Increment(ref _localProjectionGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _localProjectionCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();

        // Large catalogue projections run away from the UI thread. New projections cancel
        // stale sorting/filtering instead of letting obsolete work compete with scrolling.
        if (snapshot.Length >= 256)
        {
            _ = ApplyLocalAudioProjectionAsync(snapshot, selectedIds, filter, generation, cancellation);
            return;
        }

        try
        {
            ApplyLocalAudioProjection(BuildLocalAudioProjection(snapshot, selectedIds, filter, cancellation.Token));
        }
        finally
        {
            Interlocked.CompareExchange(ref _localProjectionCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private async Task ApplyLocalAudioProjectionAsync(
        IReadOnlyList<Audiobook> snapshot,
        IReadOnlySet<string> selectedIds,
        string filter,
        int generation,
        CancellationTokenSource owner)
    {
        var token = owner.Token;
        try
        {
            var projection = await Task.Run(
                () => BuildLocalAudioProjection(snapshot, selectedIds, filter, token),
                token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || generation != Volatile.Read(ref _localProjectionGeneration)) return;
                ApplyLocalAudioProjection(projection);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("background local-library projection failed: " + ex.GetType().Name);
        }
        finally
        {
            Interlocked.CompareExchange(ref _localProjectionCancellation, null, owner);
            owner.Dispose();
        }
    }

    private void ApplyLocalAudioProjection(LocalAudioProjection projection)
    {
        ReplaceCollection(LocalAudioBooks, projection.All);
        ReplaceCollection(RecentlyPlayedBooks, projection.RecentlyPlayed);
        if (string.Equals(projection.Filter, _listeningStatusFilter, StringComparison.Ordinal))
        {
            ReplaceCollection(FilteredLocalAudioBooks, projection.Filtered);
            RefreshVisibleLocalAudioBooks();
        }
        else
            RefreshFilteredLocalAudioBooks();

        foreach (var name in new[]
        {
            nameof(AllCount), nameof(AllTabLabel), nameof(NotStartedCount), nameof(InProgressCount),
            nameof(FinishedCount), nameof(NotStartedTabLabel), nameof(InProgressTabLabel),
            nameof(FinishedTabLabel), nameof(HasRecentlyPlayedBooks), nameof(HasNoRecentlyPlayedBooks),
            nameof(HasLocalAudioBooks), nameof(HasNoLocalAudioBooks), nameof(ShowEmptyLibraryState), nameof(LocalAudioEmptyMessage)
        }) OnPropertyChanged(name);
    }

    private void RefreshFilteredLocalAudioBooks()
    {
        var snapshot = LocalAudioBooks.ToArray();
        var filter = _listeningStatusFilter;
        var generation = Interlocked.Increment(ref _localFilterGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _localFilterCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();

        if (snapshot.Length >= 256)
        {
            _ = ApplyLocalAudioFilterAsync(snapshot, filter, generation, cancellation);
            return;
        }

        try
        {
            var filtered = snapshot.Where(book => filter == "All" || book.ListeningStatus == filter).ToArray();
            if (!cancellation.IsCancellationRequested)
            {
                ReplaceCollection(FilteredLocalAudioBooks, filtered);
                RefreshVisibleLocalAudioBooks();
                OnPropertyChanged(nameof(CatalogueSummaryLabel));
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _localFilterCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private async Task ApplyLocalAudioFilterAsync(
        IReadOnlyList<Audiobook> snapshot,
        string filter,
        int generation,
        CancellationTokenSource owner)
    {
        var token = owner.Token;
        try
        {
            var filtered = await Task.Run(() =>
            {
                var result = new List<Audiobook>(snapshot.Count);
                for (var i = 0; i < snapshot.Count; i++)
                {
                    if ((i & 63) == 0) token.ThrowIfCancellationRequested();
                    var book = snapshot[i];
                    if (filter == "All" || book.ListeningStatus == filter) result.Add(book);
                }
                return result.ToArray();
            }, token).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested
                    || generation != Volatile.Read(ref _localFilterGeneration)
                    || !string.Equals(filter, _listeningStatusFilter, StringComparison.Ordinal)) return;
                ReplaceCollection(FilteredLocalAudioBooks, filtered);
                RefreshVisibleLocalAudioBooks();
                OnPropertyChanged(nameof(CatalogueSummaryLabel));
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("background local-library filter failed: " + ex.GetType().Name);
        }
        finally
        {
            Interlocked.CompareExchange(ref _localFilterCancellation, null, owner);
            owner.Dispose();
        }
    }

    private static void ReconcileAudiobookCollection(
        ObservableCollection<Audiobook> target,
        IReadOnlyList<Audiobook> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            var wanted = desired[index];
            if (index < target.Count && string.Equals(target[index].Id, wanted.Id, StringComparison.Ordinal))
            {
                if (!EqualityComparer<Audiobook>.Default.Equals(target[index], wanted))
                    target[index] = wanted;
                continue;
            }

            var existingIndex = -1;
            for (var candidate = index + 1; candidate < target.Count; candidate++)
            {
                if (!string.Equals(target[candidate].Id, wanted.Id, StringComparison.Ordinal)) continue;
                existingIndex = candidate;
                break;
            }

            if (existingIndex >= 0)
            {
                target.Move(existingIndex, index);
                if (!EqualityComparer<Audiobook>.Default.Equals(target[index], wanted))
                    target[index] = wanted;
            }
            else
            {
                target.Insert(index, wanted);
            }
        }

        while (target.Count > desired.Count)
            target.RemoveAt(target.Count - 1);
    }

    private void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(items);
        var next = items as IReadOnlyList<T> ?? items.ToArray();

        // Playback checkpoints and metadata refreshes often produce the same visible rows.
        if (target.Count == next.Count)
        {
            var identical = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (EqualityComparer<T>.Default.Equals(target[i], next[i])) continue;
                identical = false;
                break;
            }
            if (identical) return;

            // Audiobook is immutable. If order and IDs are stable, replace only changed
            // rows so unrelated realized cards keep their containers and bindings.
            if (typeof(T) == typeof(Audiobook))
            {
                var sameOrder = true;
                for (var i = 0; i < next.Count; i++)
                {
                    if (target[i] is Audiobook current && next[i] is Audiobook updated
                        && string.Equals(current.Id, updated.Id, StringComparison.Ordinal)) continue;
                    sameOrder = false;
                    break;
                }

                if (sameOrder)
                {
                    for (var i = 0; i < next.Count; i++)
                    {
                        if (EqualityComparer<T>.Default.Equals(target[i], next[i])) continue;
                        target[i] = next[i];
                    }
                    return;
                }
            }
        }

        var isIncrementalAudiobookList =
            ReferenceEquals(target, AudibleBooks)
            || ReferenceEquals(target, TorrentBooks)
            || ReferenceEquals(target, FreeLibraryBooks)
            || ReferenceEquals(target, VisibleFreeLibraryBooks)
            || ReferenceEquals(target, RecentlyPlayedBooks);
        if (typeof(T) == typeof(Audiobook) && isIncrementalAudiobookList
            && target.Count <= 128 && next.Count <= 128)
        {
            ReconcileAudiobookCollection(
                (ObservableCollection<Audiobook>)(object)target,
                (IReadOnlyList<Audiobook>)(object)next);
            return;
        }

        if (target is RangeObservableCollection<T> ranged)
        {
            ranged.ReplaceAll(next);
            return;
        }

        target.Clear();
        foreach (var item in next) target.Add(item);
    }

    private void ApplyFilter(IReadOnlyList<Audiobook> source, bool refreshLocal = true)
    {
        // Explicit sort/filter/data refreshes supersede a pending keystroke debounce.
        var pendingSearch = Interlocked.Exchange(ref _searchDebounceCancellation, null);
        if (pendingSearch is not null)
        {
            pendingSearch.Cancel();
            pendingSearch.Dispose();
        }

        if (refreshLocal) RefreshLocalAudioBooks(source);
        var snapshot = source.ToArray();
        var query = SearchText.Trim();
        var filterIndex = _catalogueFilterIndex;
        var ascending = _sortAscending;
        var generation = Interlocked.Increment(ref _filterGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _filterCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();

        // Small lists remain instant; large catalogue queries are cancellable background work.
        if (snapshot.Length >= 256)
        {
            _ = ApplyFilterInBackgroundAsync(snapshot, query, filterIndex, ascending, generation, cancellation);
            return;
        }

        try
        {
            ApplyFilterResults(FilterBooks(snapshot, query, filterIndex, ascending, cancellation.Token));
        }
        finally
        {
            Interlocked.CompareExchange(ref _filterCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private async Task ApplyFilterInBackgroundAsync(
        IReadOnlyList<Audiobook> snapshot,
        string query,
        int filterIndex,
        bool ascending,
        int generation,
        CancellationTokenSource owner)
    {
        var token = owner.Token;
        try
        {
            var result = await Task.Run(
                () => FilterBooks(snapshot, query, filterIndex, ascending, token),
                token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || generation != Volatile.Read(ref _filterGeneration)) return;
                ApplyFilterResults(result);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("background catalogue filter failed: " + ex.GetType().Name);
        }
        finally
        {
            Interlocked.CompareExchange(ref _filterCancellation, null, owner);
            owner.Dispose();
        }
    }

    private static Audiobook[] FilterBooks(
        IReadOnlyList<Audiobook> source, string query, int filterIndex, bool ascending,
        CancellationToken cancellationToken)
    {
        var matches = new List<Audiobook>();
        for (var i = 0; i < source.Count; i++)
        {
            if ((i & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var book = source[i];
            var matchesFilter = filterIndex == 0 ||
                (filterIndex == 1 && book.CanDelete) ||
                (filterIndex == 2 && !book.CanDelete);
            var matchesQuery = string.IsNullOrEmpty(query) ||
                book.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                book.Author.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                book.Narrator.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                book.Series.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                book.Genre.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                book.Description.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (matchesFilter && matchesQuery) matches.Add(book);
        }

        cancellationToken.ThrowIfCancellationRequested();
        matches.Sort((left, right) =>
        {
            var comparison = StringComparer.OrdinalIgnoreCase.Compare(left.Title, right.Title);
            return ascending ? comparison : -comparison;
        });
        cancellationToken.ThrowIfCancellationRequested();
        return matches.ToArray();
    }

    public void LoadMoreSearchBooks()
    {
        var start = VisibleSearchBooks.Count;
        if (start >= Books.Count) return;
        var next = Books.Skip(start).Take(SearchResultsPageIncrement).ToArray();
        if (VisibleSearchBooks is RangeObservableCollection<Audiobook> batched) batched.AddRange(next);
        else foreach (var book in next) VisibleSearchBooks.Add(book);
        OnPropertyChanged(nameof(HasMoreSearchBooks));
        OnPropertyChanged(nameof(ShowMoreSearchLabel));
    }

    private void RefreshVisibleSearchBooks()
    {
        var visible = Books.Take(SearchResultsPageSize).ToArray();
        ReplaceCollection(VisibleSearchBooks, visible);
        OnPropertyChanged(nameof(HasMoreSearchBooks));
        OnPropertyChanged(nameof(ShowMoreSearchLabel));
    }

    public void LoadMoreDownloadedBooks()
    {
        var start = VisibleDownloadedBooks.Count;
        if (start >= DownloadedBooks.Count) return;
        var next = DownloadedBooks.Skip(start).Take(DownloadedBooksPageIncrement).ToArray();
        _downloadedBooksShown += next.Length;
        if (VisibleDownloadedBooks is RangeObservableCollection<Audiobook> batched) batched.AddRange(next);
        else foreach (var book in next) VisibleDownloadedBooks.Add(book);
        OnPropertyChanged(nameof(HasMoreDownloadedBooks));
        OnPropertyChanged(nameof(ShowMoreDownloadedLabel));
    }

    private void RefreshVisibleDownloadedBooks()
    {
        var visible = DownloadedBooks.Take(_downloadedBooksShown).ToArray();
        var same = VisibleDownloadedBooks.Count == visible.Length
            && VisibleDownloadedBooks.Select((book, index) => book == visible[index]).All(equal => equal);
        if (!same)
        {
            if (VisibleDownloadedBooks is RangeObservableCollection<Audiobook> batched) batched.ReplaceAll(visible);
            else
            {
                VisibleDownloadedBooks.Clear();
                foreach (var book in visible) VisibleDownloadedBooks.Add(book);
            }
        }
        OnPropertyChanged(nameof(HasMoreDownloadedBooks));
        OnPropertyChanged(nameof(ShowMoreDownloadedLabel));
    }

    private void ApplyFilterResults(IReadOnlyList<Audiobook> matches)
    {
        var update = Stopwatch.StartNew();
        ReplaceCollection(Books, matches);
        RefreshVisibleSearchBooks();
        OnPropertyChanged(nameof(Books));
        OnPropertyChanged(nameof(HasBooks));
        OnPropertyChanged(nameof(CatalogueSummaryLabel));
        OnPropertyChanged(nameof(EmptyMessage));
        if (update.ElapsedMilliseconds > 150)
            DiagnosticLog.Write($"UI catalogue collection update took {update.ElapsedMilliseconds}ms items={matches.Count}");
    }

    private void SetField(ref string field, string value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName == nameof(DetailBook))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DetailMetaLine)));
        if (propertyName == nameof(IsHomeTab))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsImportFabVisible)));
        if (propertyName is nameof(IsHomeTab) or nameof(IsNotSelectionMode))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHomeHeaderVisible)));
    }
}

/// <summary>
/// Bulk-replaces a visible list with one Reset notification instead of one UI notification per row.
/// </summary>
internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var batch = items as IReadOnlyCollection<T> ?? items.ToArray();
        if (batch.Count == 0) return;

        CheckReentrancy();
        foreach (var item in batch) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
