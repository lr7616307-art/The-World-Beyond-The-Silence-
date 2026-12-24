using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public enum LibraryPage { None, FreeLibraryPicker, UniversalSearch, AudibleSearch, TelegramManage, TelegramChannel, TorrentAdd, AudiobookBayHome, LibriVox, LibriVoxDetails, AudiobookBayDetails, AudiobookBaySearch, AudiobookBayLatest, ArchiveOrg, PodcastEpisodes }

/// <summary>The three-dot pages of the Library tab, and uploading a book to Telegram.</summary>
public sealed partial class MainViewModel
{
    private LibraryPage _libraryPage;
    private LibraryPage _audiobookBayReturnPage = LibraryPage.AudiobookBayHome;
    private LibraryPage _archiveOrgReturnPage = LibraryPage.FreeLibraryPicker;
    private LibraryPage _libriVoxReturnPage = LibraryPage.LibriVox;

    private bool OverlayFree => !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsLibraryRootVisible => IsAudibleLibraryTab && _libraryPage == LibraryPage.None;
    public bool IsFreeLibraryPickerPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.FreeLibraryPicker;
    public bool IsUniversalSearchPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.UniversalSearch;
    public bool IsAudibleSearchPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudibleSearch;
    public bool IsTelegramManagePage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.TelegramManage;
    public bool IsTelegramChannelPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.TelegramChannel;
    public bool IsTorrentAddPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.TorrentAdd;
    public bool IsAudiobookBayHomePage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBayHome;
    public bool IsLibriVoxPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.LibriVox;
    public bool IsLibriVoxDetailsPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.LibriVoxDetails;
    public bool IsLibriVoxCataloguePage => _selectedTabIndex == 1 && OverlayFree && (_libraryPage is LibraryPage.LibriVox or LibraryPage.LibriVoxDetails);
    public bool IsMainNavigationVisible => !IsFullPlayerVisible && !IsLibriVoxCataloguePage;
    public bool IsAudiobookBayDetailsPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBayDetails;
    public bool IsAudiobookBaySearchPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBaySearch;
    public bool IsAudiobookBayLatestPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBayLatest;
    public bool IsArchiveOrgPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.ArchiveOrg;
    // IsPodcastEpisodesPage lives in MainViewModel.Podcasts.cs
    public bool IsTelegramUploadPage => _selectedTabIndex == 0 && OverlayFree && _isTelegramUploadVisible;

    private void RaiseLibraryPageState()
    {
        OnPropertyChanged(nameof(IsLibraryRootVisible));
        OnPropertyChanged(nameof(IsFreeLibraryPickerPage));
        OnPropertyChanged(nameof(IsUniversalSearchPage));
        OnPropertyChanged(nameof(IsAudibleSearchPage));
        OnPropertyChanged(nameof(IsTelegramManagePage));
        OnPropertyChanged(nameof(IsTelegramChannelPage));
        OnPropertyChanged(nameof(IsTorrentAddPage));
        OnPropertyChanged(nameof(IsAudiobookBayHomePage));
        OnPropertyChanged(nameof(IsLibriVoxPage));
        OnPropertyChanged(nameof(IsLibriVoxDetailsPage));
        OnPropertyChanged(nameof(IsLibriVoxCataloguePage));
        OnPropertyChanged(nameof(IsMainNavigationVisible));
        OnPropertyChanged(nameof(IsAudiobookBayDetailsPage));
        OnPropertyChanged(nameof(IsAudiobookBaySearchPage));
        OnPropertyChanged(nameof(IsAudiobookBayLatestPage));
        OnPropertyChanged(nameof(IsArchiveOrgPage));
        OnPropertyChanged(nameof(IsTelegramUploadPage));
        OnPropertyChanged(nameof(IsPodcastEpisodesPage));
    }

    /// <summary>Both Library sections open the same unified source picker.</summary>
    public void OpenLibraryMenu() => OpenFreeLibraryAddPage();

    /// <summary>Opens the one shared search surface for all supported audiobook sources.</summary>
    public void OpenUniversalSearchPage()
    {
        CancelUniversalSearch();
        _universalSearchFilter = "All";
        _universalSearchQuery = string.Empty;
        UniversalSearchResults.Clear();
        VisibleUniversalSearchResults.Clear();
        UniversalSearchStatus = string.Empty;
        OnPropertyChanged(nameof(UniversalSearchQuery));
        OnPropertyChanged(nameof(HasNoUniversalSearchResults));
        _libraryPage = LibraryPage.UniversalSearch;
        RaiseNavigationState();
    }

    /// <summary>Opens Audible catalogue search after the Audible source card is selected.</summary>
    public void OpenAudibleAddPage()
    {
        _libraryPage = LibraryPage.AudibleSearch;
        RaiseNavigationState();
    }

    /// <summary>Shared Add audiobook destination used by both Library sections.</summary>
    public void OpenFreeLibraryAddPage()
    {
        _libraryPage = LibraryPage.FreeLibraryPicker;
        RaiseNavigationState();
    }

    public void OpenFreeLibraryTelegram()
    {
        if (!CanChooseTelegramChats)
        {
            TelegramScanStatus = "Connect Telegram in the Account tab first.";
            SelectTab(2);
            return;
        }
        _ = OpenTelegramFullAsync();
    }

    public void OpenFreeLibraryAudiobookBay()
    {
        _ = OpenAudiobookBayLatestPageAsync();
    }

    public void OpenFreeLibraryLibriVox()
    {
        _libraryPage = LibraryPage.LibriVox;
        RaiseNavigationState();
        _ = LoadLatestLibriVoxAsync();
    }

    public void OpenFreeLibraryTorrent()
    {
        _libraryPage = LibraryPage.TorrentAdd;
        RaiseNavigationState();
    }

    // Retained as a compatibility alias for older callers.
    public void OpenFreeLibraryOnline() => OpenFreeLibraryAudiobookBay();

    public void OpenFreeLibraryArchiveOrg()
    {
        _archiveOrgReturnPage = LibraryPage.FreeLibraryPicker;
        _libraryPage = LibraryPage.ArchiveOrg;
        RaiseNavigationState();
    }

    /// <summary>Opens Archive.org from Universal Search and returns to that exact search surface.</summary>
    public void OpenArchiveOrgFromUniversalSearch()
    {
        _archiveOrgReturnPage = LibraryPage.UniversalSearch;
        _libraryPage = LibraryPage.ArchiveOrg;
        RaiseNavigationState();
    }

    private LibraryPage _audiobookBayBrowseReturnPage = LibraryPage.AudiobookBayHome;

    public void OpenAudiobookBaySearchPage(bool returnToLibraryRoot = false)
    {
        if (!_audiobookBayConnected)
        {
            _audiobookBayAccountStatus = "Connect Audiobook Bay in Account before searching.";
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
            SelectTab(2);
            return;
        }

        _audiobookBayBrowseReturnPage = returnToLibraryRoot ? LibraryPage.None : LibraryPage.FreeLibraryPicker;
        ResetAudiobookBayBrowse();
        AudiobookBaySearchText = string.Empty;
        _libraryPage = LibraryPage.AudiobookBayLatest;
        RaiseNavigationState();
        _ = LoadAudiobookBayResultsAsync(string.Empty, CancellationToken.None);
    }

    public async Task OpenAudiobookBayLatestPageAsync()
    {
        if (!await EnsureAudiobookBayConnectedAsync())
        {
            _audiobookBayAccountStatus = "Could not sign in to Audiobook Bay: " + _audiobookBayAccountStatus;
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
            SelectTab(2);
            return;
        }
        _audiobookBayBrowseReturnPage = LibraryPage.FreeLibraryPicker;
        ResetAudiobookBayBrowse();
        AudiobookBaySearchText = string.Empty;
        _libraryPage = LibraryPage.AudiobookBayLatest;
        RaiseNavigationState();
        await LoadAudiobookBayResultsAsync(string.Empty, CancellationToken.None);
    }

    public void CloseLibraryPage()
    {
        if (_libraryPage == LibraryPage.UniversalSearch) CancelUniversalSearch();
        if (_libraryPage is LibraryPage.AudiobookBaySearch or LibraryPage.AudiobookBayLatest) ResetAudiobookBayBrowse();
        if (_libraryPage == LibraryPage.TelegramChannel) FocusedTelegramSearchHit = null;
        _libraryPage = _libraryPage switch
        {
            LibraryPage.TelegramChannel => LibraryPage.TelegramManage,
            LibraryPage.UniversalSearch => LibraryPage.FreeLibraryPicker,
            LibraryPage.LibriVoxDetails => _libriVoxReturnPage,
            LibraryPage.AudiobookBayDetails => _audiobookBayReturnPage,
            LibraryPage.AudiobookBaySearch or LibraryPage.AudiobookBayLatest => _audiobookBayBrowseReturnPage,
            LibraryPage.ArchiveOrg => _archiveOrgReturnPage,
            LibraryPage.AudiobookBayHome or LibraryPage.LibriVox or LibraryPage.TorrentAdd => LibraryPage.FreeLibraryPicker,
            _ => LibraryPage.None
        };
        RaiseNavigationState();
    }

    /// <summary>A different Telegram account signed in: drop what was read from the previous one.</summary>
    private async Task ForgetPreviousTelegramAccountAsync()
    {
        try
        {
            if (_telegramCatalogue is not null)
                await Task.Run(() => _telegramCatalogue.ClearAsync(TelegramAvatarDirectory));
            foreach (var book in _allBooks.Where(b => b.Source == AudiobookSource.Telegram && string.IsNullOrWhiteSpace(b.AudioFilePath)).ToList())
                await _repository.RemoveAsync(book.Id);
            TelegramChats.Clear();
            RefreshVisibleTelegramChats();
            _telegramSelectedCount = 0;
            await ReloadAsync();
            TelegramScanStatus = "New Telegram account connected. Open ⋮ to choose its channels and groups.";
            RaiseTelegramScanState();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { TelegramScanStatus = "Could not clear the previous account: " + ex.Message; }
    }

    // ---- Torrent: files inside the torrent, shown in the details page instead of chapters ----

    public ObservableCollection<TorrentFileRow> DetailTorrentFiles { get; } = [];
    private string _detailTorrentReadinessLabel = string.Empty;
    public string DetailTorrentReadinessLabel
    {
        get => _detailTorrentReadinessLabel;
        private set { if (_detailTorrentReadinessLabel == value) return; _detailTorrentReadinessLabel = value; OnPropertyChanged(); }
    }
    public bool IsDetailTorrentBook => _detailBook?.Source == AudiobookSource.Torrent;
    public bool IsDetailNotTorrentBook => !IsDetailTorrentBook;
    public bool HasNoDetailTorrentFiles => DetailTorrentFiles.Count == 0;

    private async Task LoadDetailTorrentFilesAsync()
    {
        DetailTorrentFiles.Clear();
        DetailTorrentReadinessLabel = "Checking torrent metadata and download selection…";
        OnPropertyChanged(nameof(IsDetailTorrentBook));
        OnPropertyChanged(nameof(IsDetailNotTorrentBook));
        if (_detailBook is not { Source: AudiobookSource.Torrent } book || _torrentLibrary is null)
        {
            OnPropertyChanged(nameof(HasNoDetailTorrentFiles));
            return;
        }
        try
        {
            var files = await _torrentLibrary.GetFilesAsync(book.Id);
            var readiness = await _torrentLibrary.GetDownloadReadinessAsync(book.Id);
            if (_detailBook?.Id != book.Id) return;
            var selectedPaths = readiness?.SelectedPaths.ToHashSet(StringComparer.Ordinal)
                ?? new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
                DetailTorrentFiles.Add(new TorrentFileRow(file, selectedPaths.Contains(file.Path)));

            DetailTorrentReadinessLabel = readiness switch
            {
                null => "Torrent metadata is not loaded yet. Metadata can load without peers; peers are still required to transfer the files.",
                { IsReady: true } ready => $"{ready.TotalFiles} files found · {ready.SelectedPaths.Count} selected ({ready.SelectedBytes / 1048576d:0.0} MB). Selection is ready; file transfer still requires connected peers.",
                { } unavailable => $"{unavailable.TotalFiles} files found, but no downloadable audio/archive was selected: {unavailable.Error ?? "No eligible files."}"
            };
        }
        catch (Exception exception)
        {
            DetailTorrentReadinessLabel = "Could not verify torrent file selection: " + exception.Message;
        }
        OnPropertyChanged(nameof(HasNoDetailTorrentFiles));
    }

    // ---- Telegram channel and group list (search) ------------------------------------------------------------

    public ObservableCollection<TelegramChatItem> VisibleTelegramChats { get; } = [];
    private string _telegramChatSearch = string.Empty;
    public string TelegramChatSearch
    {
        get => _telegramChatSearch;
        set { if (_telegramChatSearch == value) return; _telegramChatSearch = value ?? string.Empty; OnPropertyChanged(); RefreshVisibleTelegramChats(); RefreshTgLists(); _ = SearchTelegramFilesAsync(_telegramChatSearch); }
    }

    private void RefreshVisibleTelegramChats()
    {
        var query = _telegramChatSearch.Trim();
        var matches = TelegramChats
            .Where(c => query.Length == 0 || c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Where(c => _isTelegramUploadVisible ? c.CanPost : (query.Length > 0 || c.HasAudio || c.CanPost || c.IsSelected))
            .ToList();
        VisibleTelegramChats.Clear();
        foreach (var chat in matches) VisibleTelegramChats.Add(chat);
        OnPropertyChanged(nameof(HasNoVisibleTelegramChats));
    }
    public bool HasNoVisibleTelegramChats => VisibleTelegramChats.Count == 0 && !string.IsNullOrWhiteSpace(_telegramChatSearch);

    // ---- Searching message files from the add page ------------------------------------------------------------

    public ObservableCollection<TelegramFileHitRow> TelegramFileHits { get; } = [];
    private CancellationTokenSource? _fileSearchCts;
    public bool HasTelegramFileHits => TelegramFileHits.Count > 0;
    private string _telegramSearchStatus = string.Empty;
    public string TelegramSearchStatus
    {
        get => _telegramSearchStatus;
        private set { if (_telegramSearchStatus == value) return; _telegramSearchStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTelegramSearchStatus)); }
    }
    public bool HasTelegramSearchStatus => !string.IsNullOrWhiteSpace(_telegramSearchStatus);
    private bool _telegramReturnToUniversalSearch;
    private TelegramFileHitRow? _focusedTelegramSearchHit;
    public TelegramFileHitRow? FocusedTelegramSearchHit
    {
        get => _focusedTelegramSearchHit;
        private set
        {
            if (_focusedTelegramSearchHit == value) return;
            _focusedTelegramSearchHit = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFocusedTelegramSearchHit));
        }
    }
    public bool HasFocusedTelegramSearchHit => FocusedTelegramSearchHit is not null;

    private async Task SearchTelegramFilesAsync(string query)
    {
        _fileSearchCts?.Cancel();
        query = query.Trim();
        if (query.Length < 3 || _isTelegramUploadVisible || _telegramCatalogue is null)
        {
            TelegramFileHits.Clear();
            OnPropertyChanged(nameof(HasTelegramFileHits));
            TelegramSearchStatus = string.Empty;
            return;
        }
        var cts = _fileSearchCts = new CancellationTokenSource();
        TelegramSearchStatus = "Searching audio, pictures and audiobook covers across all accessible chats…";
        try
        {
            await Task.Delay(600, cts.Token);
            var hits = await Task.Run(() => _telegramCatalogue.SearchMessagesAsync(query, 30, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            TelegramFileHits.Clear();
            foreach (var hit in hits) TelegramFileHits.Add(new TelegramFileHitRow(hit));
            OnPropertyChanged(nameof(HasTelegramFileHits));
            TelegramSearchStatus = hits.Count == 0
                ? "No matching audio, pictures or audiobook covers were found."
                : $"Found {hits.Count} message result(s). Each result shows its chat and message number.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                TelegramSearchStatus = "Telegram search failed: " + TelegramErrorMessages.Describe(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_fileSearchCts, cts)) _fileSearchCts = null;
            cts.Dispose();
        }
    }

    /// <summary>Opens the originating chat at the result's message location.</summary>
    public async Task OpenTelegramFileHitAsync(TelegramFileHitRow hit)
    {
        _telegramReturnToUniversalSearch = _libraryPage == LibraryPage.UniversalSearch;
        var chat = TelegramChats.FirstOrDefault(c => c.Id == hit.ChatId)
                   ?? new TelegramChatItem(hit.ChatId, hit.ChatTitle, "Chat");
        await OpenTelegramChannelAsync(chat, hit);
    }

    // ---- Audible catalogue search ------------------------------------------------------------------------------

    public ObservableCollection<AudibleSearchItem> AudibleSearchResults { get; } = [];
    /// <summary>Returns the marketplace code selected for the connected Audible account.</summary>
    public Func<string>? AudibleMarketplaceProvider { get; set; }
    private string _catalogueSearchText = string.Empty;
    private bool _isAudibleSearching;
    private string _audibleSearchStatus = string.Empty;
    public string CatalogueSearchText { get => _catalogueSearchText; set { if (_catalogueSearchText == value) return; _catalogueSearchText = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(CanSearchAudible)); } }
    public bool IsAudibleSearching { get => _isAudibleSearching; private set { if (_isAudibleSearching == value) return; _isAudibleSearching = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSearchAudible)); } }
    public bool CanSearchAudible => !_isAudibleSearching && _catalogueSearchText.Trim().Length >= 2;
    public string AudibleSearchStatus { get => _audibleSearchStatus; private set { if (_audibleSearchStatus == value) return; _audibleSearchStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAudibleSearchStatus)); } }
    public bool HasAudibleSearchStatus => !string.IsNullOrWhiteSpace(_audibleSearchStatus);

    private static string AudibleSearchCoverDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "audible-search");

    private CancellationTokenSource? _audibleSearchCts;
    private string _audibleQuery = string.Empty;
    private int _audiblePage;
    private int _audibleMarket = -1;
    private bool _audibleHasMore;
    private bool _audibleLoadingPage;

    public async Task SearchAudibleAsync()
    {
        if (!CanSearchAudible) return;

        int selectedMarket;
        try
        {
            selectedMarket = AudibleCatalogLookup.GetMarketIndex(AudibleMarketplaceProvider?.Invoke() ?? "in");
        }
        catch (ArgumentException)
        {
            AudibleSearchStatus = "The selected Audible marketplace is not supported. Check the marketplace in your Audible account settings.";
            return;
        }

        _audibleSearchCts?.Cancel();
        var cts = _audibleSearchCts = new CancellationTokenSource();
        _audibleQuery = _catalogueSearchText.Trim();
        _audiblePage = 0;
        _audibleMarket = selectedMarket;
        _audibleHasMore = true;
        AudibleSearchResults.Clear();
        AudibleSearchStatus = "Searching Audible…";
        IsAudibleSearching = true;
        try { await LoadAudiblePageAsync(cts.Token); }
        finally { if (_audibleSearchCts == cts) IsAudibleSearching = false; }
    }

    /// <summary>Loads the next page of the same search; called when the list is scrolled near its end.</summary>
    public async Task LoadMoreAudibleResultsAsync()
    {
        if (!IsAudibleSearchPage || !_audibleHasMore || _audibleLoadingPage || string.IsNullOrEmpty(_audibleQuery)) return;
        var token = _audibleSearchCts?.Token ?? CancellationToken.None;
        await LoadAudiblePageAsync(token);
    }

    private async Task LoadAudiblePageAsync(CancellationToken token)
    {
        if (_audibleLoadingPage) return;
        _audibleLoadingPage = true;
        try
        {
            var page = await new AudibleCatalogLookup(ScanHttp).SearchPageAsync(_audibleQuery, _audiblePage, _audibleMarket, token);
            if (token.IsCancellationRequested) return;
            _audibleMarket = page.Market;
            _audibleHasMore = page.HasMore;
            _audiblePage++;
            var have = _allBooks.Select(b => b.Id).ToHashSet();
            var known = AudibleSearchResults.Select(x => x.Result.Asin).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var addedNew = 0;
            foreach (var r in page.Results)
            {
                if (!known.Add(r.Asin)) continue;
                addedNew++;
                var checker = Views.MainView.PlatformAudibleMembershipChecker;
                // The public catalogue cannot know this account's membership, so with a signed-in account its guess is not shown.
                var item = new AudibleSearchItem(checker is null ? r : r with { InMembership = null }, have.Contains(AudiobookIds.ForAudible(r.Asin)));
                AudibleSearchResults.Add(item);
                if (checker is not null) _ = CheckMembershipAsync(checker, item, token); // each card appears as soon as it is parsed…
                _ = LoadAudibleSearchCoverAsync(item, token); // …and its cover loads on its own, not after the whole batch
                if ((r.Description?.Length ?? 0) < 700) _ = EnrichSearchItemAsync(item, token); // short blurb: fetch the full summary
            }
            if (addedNew == 0) _audibleHasMore = false; // a page of nothing new means the catalogue has no more for this search
            AudibleSearchStatus = AudibleSearchResults.Count == 0 ? "No audiobooks found. Try a different title or author." : string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AudibleSearchStatus = "Could not reach Audible. Check your connection and try again.";
        }
        finally { _audibleLoadingPage = false; }
    }

    private static readonly SemaphoreSlim AudibleCoverGate = new(4);
    private static readonly SemaphoreSlim MembershipGate = new(3);

    private async Task CheckMembershipAsync(IAudibleMembershipChecker checker, AudibleSearchItem item, CancellationToken token)
    {
        try
        {
            await MembershipGate.WaitAsync(token);
            try
            {
                var answer = await checker.CheckAsync(item.Result.Asin, token);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => item.SetMembership(answer));
            }
            finally { MembershipGate.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("Audible availability check failed: " + ex.GetType().Name);
        }
    }

    /// <summary>The search answer had no description: ask Audible's catalogue about this exact title (not the user's library).</summary>
    private async Task EnrichSearchItemAsync(AudibleSearchItem item, CancellationToken token)
    {
        try
        {
            await AudibleCoverGate.WaitAsync(token);
            try
            {
                var better = await new AudibleCatalogLookup(ScanHttp).GetByAsinAsync(item.Result.Asin, token);
                if (better is not null) Avalonia.Threading.Dispatcher.UIThread.Post(() => item.Update(better));
                else if (string.IsNullOrWhiteSpace(item.Result.Description)) Avalonia.Threading.Dispatcher.UIThread.Post(() => item.Update(item.Result with { Description = "Audible has no description for this title." }));
            }
            finally { AudibleCoverGate.Release(); }
        }
        catch (Exception) { }
    }

    private async Task LoadAudibleSearchCoverAsync(AudibleSearchItem item, CancellationToken token)
    {
        var url = item.Result.CoverUrl;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Directory.CreateDirectory(AudibleSearchCoverDirectory);
            var path = Path.Combine(AudibleSearchCoverDirectory, item.Result.Asin + ".jpg");
            if (!File.Exists(path))
            {
                await AudibleCoverGate.WaitAsync(token);
                try
                {
                    var bytes = await ScanHttp.GetByteArrayAsync(url, token);
                    if (bytes.Length == 0) return;
                    await File.WriteAllBytesAsync(path, bytes, token);
                }
                finally { AudibleCoverGate.Release(); }
            }
            item.CoverPath = path;
        }
        catch (Exception) { }
    }

    /// <summary>Opens Audible's official title page inside VØRATH; account sync is the only success check.</summary>
    public IAudibleLibraryAddPage? AudibleLibraryAddPage { get; set; }

    public async Task AddAudibleResultAsync(AudibleSearchItem item)
    {
        if (!item.CanAdd) return;
        if (item.IsArmed)
        {
            // Second tap inside the 30-second window: send the details instead of opening Audible again.
            await SendAudibleDetailsToSavedMessagesAsync(item);
            return;
        }
        var result = item.Result;
        var open = Views.MainView.PlatformOpenAudibleTitleFactory;
        if (open is null) { AudibleSearchStatus = "Could not open Audible on this device."; return; }
        try
        {
            await open(result.Asin);
            AudibleSearchStatus = $"Opened “{result.Title}” on Audible. Add it to your library there, then tap Sync here. Tap again within 30 seconds to send its details to Telegram.";
            item.Arm();
            _ = Task.Delay(TimeSpan.FromSeconds(31)).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!item.IsArmed) item.Disarm(); }));
        }
        catch (Exception)
        {
            AudibleSearchStatus = "Could not open the Audible page for this title.";
        }
    }

    /// <summary>Double-tap on Add/Added: sends the book's details (cover, author, narrator, length, size "NA", about) to Saved Messages.</summary>
    public async Task SendAudibleDetailsToSavedMessagesAsync(AudibleSearchItem item)
    {
        if (TelegramUploader is null || _telegramCatalogue is null || !IsTelegramSignedIn)
        {
            AudibleSearchStatus = "Sign in to Telegram first to send details to Saved Messages.";
            return;
        }
        if (!item.TryBeginSend()) return; // double-taps and extra taps cannot send twice
        var sent = false;
        try
        {
            var chats = await Task.Run(() => _telegramCatalogue.ListAllChatsAsync());
            var saved = chats.FirstOrDefault(c => c.Kind == "Saved Messages");
            if (saved is null) { AudibleSearchStatus = "Could not find your Saved Messages."; return; }
            var r = item.Result;
            var cover = !string.IsNullOrWhiteSpace(item.CoverPath) && AudioPath.Exists(item.CoverPath) ? item.CoverPath : null;
            var request = new TelegramUploadRequest(r.Title, r.Author, r.Narrator, r.Length, "NA", r.Description, cover, Array.Empty<string>());
            await Task.Run(() => TelegramUploader.UploadAsync(saved.Id, request, new DirectProgress(_ => { })));
            AudibleSearchStatus = $"Sent details of “{r.Title}” to Saved Messages.";
            sent = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AudibleSearchStatus = "Could not send to Saved Messages: " + TelegramErrorMessages.Describe(ex.Message);
        }
        finally { item.EndSend(sent); }
    }

    // ---- Upload a downloaded book to Telegram -----------------------------------------------------------------

    public ITelegramUploader? TelegramUploader { get; set; }
    private bool _isTelegramUploadVisible;
    private Audiobook? _uploadBook;
    private bool _isUploading;
    private string _telegramUploadStatus = string.Empty;

    public bool MenuCanUploadToTelegram => TelegramUploader is not null && IsTelegramSignedIn && _menuBook is { HasPlayableAudio: true };
    public string TelegramUploadTitle => _uploadBook is null ? string.Empty : $"Send “{_uploadBook.Title}” to…";
    public bool IsUploadingToTelegram { get => _isUploading; private set { if (_isUploading == value) return; _isUploading = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanPickUploadDestination)); } }
    public bool CanPickUploadDestination => !_isUploading;
    public string TelegramUploadStatus { get => _telegramUploadStatus; private set { if (_telegramUploadStatus == value) return; _telegramUploadStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTelegramUploadStatus)); } }
    public bool HasTelegramUploadStatus => !string.IsNullOrWhiteSpace(_telegramUploadStatus);

    public async Task BeginTelegramUploadAsync()
    {
        if (_menuBook is not { HasPlayableAudio: true } book || !MenuCanUploadToTelegram) return;
        _uploadBook = book;
        CloseBookMenu();
        TelegramUploadStatus = string.Empty;
        _telegramChatSearch = string.Empty;
        OnPropertyChanged(nameof(TelegramChatSearch));
        _isTelegramUploadVisible = true;
        OnPropertyChanged(nameof(TelegramUploadTitle));
        RaiseNavigationState();
        await OpenTelegramChatPickerAsync();
    }

    public void CloseTelegramUpload()
    {
        _isTelegramUploadVisible = false;
        RaiseNavigationState();
    }

    private int _uploadNotificationCounter = 5000;

    /// <summary>
    /// Picking a destination starts the upload in the background, closes the picker and returns to Home.
    /// Progress and the result are shown as notifications.
    /// </summary>
    public Task UploadToTelegramAsync(TelegramChatItem chat)
    {
        if (TelegramUploader is null || _uploadBook is not { } book) return Task.CompletedTask;
        var paths = book.Tracks.Count > 0 ? book.Tracks.Select(t => t.Path).ToList() : [book.AudioFilePath!];
        var cover = !string.IsNullOrWhiteSpace(book.CoverImagePath) && AudioPath.Exists(book.CoverImagePath) ? book.CoverImagePath : null;
        var record = new TelegramUploadRecord
        {
            Id = ++_uploadNotificationCounter,
            ChatId = chat.Id,
            Destination = chat.Title,
            Title = book.Title,
            Author = book.Author,
            Narrator = book.Narrator,
            Length = book.Length,
            SizeLabel = book.FileSizeLabel,
            Description = book.Description,
            CoverPath = cover,
            AudioPaths = paths,
            State = nameof(TelegramUploadState.Queued)
        };

        _isTelegramUploadVisible = false;
        _uploadBook = null;
        SelectTab(0);
        RaiseNavigationState();
        QueueTelegramUpload(record);
        return Task.CompletedTask;
    }
}

/// <summary>Reports on the calling thread, so progress can never arrive after the operation has completed.</summary>
internal sealed class DirectProgress(Action<string> report) : IProgress<string>
{
    public void Report(string value) => report(value);
}
