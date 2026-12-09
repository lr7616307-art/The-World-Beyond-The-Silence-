using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public enum LibraryPage { None, AudibleSearch, TelegramManage, TelegramChannel, TorrentAdd, AudiobookBayDetails, AudiobookBaySearch, AudiobookBayLatest, PodcastEpisodes }

/// <summary>The three-dot pages of the Library tab, and uploading a book to Telegram.</summary>
public sealed partial class MainViewModel
{
    private LibraryPage _libraryPage;
    private LibraryPage _audiobookBayReturnPage = LibraryPage.TorrentAdd;

    private bool OverlayFree => !IsFullPlayerVisible && !IsChaptersVisible && !IsBookDetailsVisible && !IsEditVisible;
    public bool IsLibraryRootVisible => IsAudibleLibraryTab && _libraryPage == LibraryPage.None;
    public bool IsAudibleSearchPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudibleSearch;
    public bool IsTelegramManagePage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.TelegramManage;
    public bool IsTelegramChannelPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.TelegramChannel;
    public bool IsTorrentAddPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.TorrentAdd;
    public bool IsAudiobookBayDetailsPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBayDetails;
    public bool IsAudiobookBaySearchPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBaySearch;
    public bool IsAudiobookBayLatestPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.AudiobookBayLatest;
    // IsPodcastEpisodesPage lives in MainViewModel.Podcasts.cs
    public bool IsTelegramUploadPage => _selectedTabIndex == 0 && OverlayFree && _isTelegramUploadVisible;

    private void RaiseLibraryPageState()
    {
        OnPropertyChanged(nameof(IsLibraryRootVisible));
        OnPropertyChanged(nameof(IsAudibleSearchPage));
        OnPropertyChanged(nameof(IsTelegramManagePage));
        OnPropertyChanged(nameof(IsTelegramChannelPage));
        OnPropertyChanged(nameof(IsTorrentAddPage));
        OnPropertyChanged(nameof(IsAudiobookBayDetailsPage));
        OnPropertyChanged(nameof(IsAudiobookBaySearchPage));
        OnPropertyChanged(nameof(IsAudiobookBayLatestPage));
        OnPropertyChanged(nameof(IsTelegramUploadPage));
        OnPropertyChanged(nameof(IsPodcastEpisodesPage));
    }

    /// <summary>The three-dot button: opens the page that belongs to the selected source.</summary>
    public void OpenLibraryMenu()
    {
        if (IsAudibleSourceSelected) _libraryPage = LibraryPage.AudibleSearch;
        else if (IsTelegramSourceSelected)
        {
            if (!CanChooseTelegramChats)
            {
                TelegramScanStatus = "Connect Telegram in the Account tab first.";
                SelectTab(2);
                return;
            }
            _libraryPage = LibraryPage.TelegramManage;
            _ = OpenTelegramChatPickerAsync();
        }
        else if (IsAudiobookBaySourceSelected && CanUseTorrents) _libraryPage = LibraryPage.TorrentAdd;
        RaiseNavigationState();
    }

    private LibraryPage _audiobookBayBrowseReturnPage = LibraryPage.TorrentAdd;

    public void OpenAudiobookBaySearchPage(bool returnToLibraryRoot = false)
    {
        if (!_audiobookBayConnected)
        {
            _audiobookBayAccountStatus = "Connect Audiobook Bay in Account before searching.";
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
            SelectTab(2);
            return;
        }

        _audiobookBayBrowseReturnPage = returnToLibraryRoot ? LibraryPage.None : LibraryPage.TorrentAdd;
        AudiobookBaySearchText = string.Empty;
        AudiobookBaySearchResults.Clear();
        _audiobookBaySearchStatus = string.Empty;
        OnPropertyChanged(nameof(AudiobookBaySearchStatus));
        _libraryPage = LibraryPage.AudiobookBaySearch;
        RaiseNavigationState();
    }

    public async Task OpenAudiobookBayLatestPageAsync()
    {
        if (!_audiobookBayConnected)
        {
            _audiobookBayAccountStatus = "Connect Audiobook Bay in Account before browsing releases.";
            OnPropertyChanged(nameof(AudiobookBayAccountStatus));
            SelectTab(2);
            return;
        }
        _audiobookBayBrowseReturnPage = LibraryPage.TorrentAdd;
        _libraryPage = LibraryPage.AudiobookBayLatest;
        RaiseNavigationState();
        await LoadAudiobookBayResultsAsync(string.Empty, CancellationToken.None);
    }

    public void CloseLibraryPage()
    {
        if (_libraryPage == LibraryPage.TelegramChannel) FocusedTelegramSearchHit = null;
        _libraryPage = _libraryPage switch
        {
            LibraryPage.TelegramChannel => LibraryPage.TelegramManage,
            LibraryPage.AudiobookBayDetails => _audiobookBayReturnPage,
            LibraryPage.AudiobookBaySearch or LibraryPage.AudiobookBayLatest => _audiobookBayBrowseReturnPage,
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
        set { if (_telegramChatSearch == value) return; _telegramChatSearch = value ?? string.Empty; OnPropertyChanged(); RefreshVisibleTelegramChats(); _ = SearchTelegramFilesAsync(_telegramChatSearch); }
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
        var chat = TelegramChats.FirstOrDefault(c => c.Id == hit.ChatId)
                   ?? new TelegramChatItem(hit.ChatId, hit.ChatTitle, "Chat");
        await OpenTelegramChannelAsync(chat, hit);
    }

    // ---- Browsing one channel or group and adding files by hand ----------------------------------------------

    public ObservableCollection<TelegramMessageRow> TelegramChannelFiles { get; } = [];
    private TelegramChatItem? _channelChat;
    private bool _isTelegramChannelLoading;
    private string _telegramChannelStatus = string.Empty;
    public string TelegramChannelTitle => _channelChat?.Title ?? string.Empty;
    public bool IsTelegramChannelLoading { get => _isTelegramChannelLoading; private set { if (_isTelegramChannelLoading == value) return; _isTelegramChannelLoading = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanAddTelegramFiles)); } }
    public string TelegramChannelStatus { get => _telegramChannelStatus; private set { if (_telegramChannelStatus == value) return; _telegramChannelStatus = value; OnPropertyChanged(); } }
    public int TelegramChannelSelectedCount => TelegramChannelFiles.Count(f => f.IsFile && f.IsSelected);
    public bool CanAddTelegramFiles => !_isTelegramChannelLoading && TelegramChannelSelectedCount > 0;
    public string TelegramChannelSelectionLabel => TelegramChannelSelectedCount == 0 ? "Tap files to select them" : $"{TelegramChannelSelectedCount} selected";

    private void RaiseChannelSelection()
    {
        OnPropertyChanged(nameof(TelegramChannelSelectedCount));
        OnPropertyChanged(nameof(CanAddTelegramFiles));
        OnPropertyChanged(nameof(TelegramChannelSelectionLabel));
        OnPropertyChanged(nameof(HasTelegramSelection));
    }

    private long _channelAfterId;
    private bool _channelHasMore;
    private int _channelGeneration;
    public bool HasTelegramSelection => TelegramChannelSelectedCount > 0;

    public async Task OpenTelegramChannelAsync(TelegramChatItem chat, TelegramFileHitRow? focusedHit = null)
    {
        if (_telegramCatalogue is null) return;
        _channelChat = chat;
        _libraryPage = LibraryPage.TelegramChannel;
        _channelGeneration++;
        FocusedTelegramSearchHit = focusedHit;
        _channelAfterId = focusedHit is { MessageId: > 0 } ? focusedHit.MessageId - 1 : 0;
        _channelHasMore = true;
        TelegramChannelFiles.Clear();
        OnPropertyChanged(nameof(TelegramChannelTitle));
        RaiseChannelSelection();
        RaiseNavigationState();
        if (focusedHit is null || focusedHit.Kind == TelegramSearchHitKind.Audio)
            await LoadMoreTelegramFilesAsync(20);
        else
            TelegramChannelStatus = $"Showing message #{focusedHit.MessageId} from {chat.Title}.";
    }

    /// <summary>Reads the chat in upload order a page at a time; called again as the list is scrolled.</summary>
    public async Task LoadMoreTelegramFilesAsync(int limit = 40)
    {
        if (_telegramCatalogue is null || _channelChat is not { } chat || _isTelegramChannelLoading || !_channelHasMore) return;
        var generation = _channelGeneration;
        IsTelegramChannelLoading = true;
        TelegramChannelStatus = TelegramChannelFiles.Count == 0 ? "Loading…" : string.Empty;
        try
        {
            var page = await Task.Run(() => _telegramCatalogue.LoadChatMessagesPageAsync(chat.Id, chat.Title, chat.Kind, _channelAfterId, limit));
            if (generation != _channelGeneration) return;
            _channelAfterId = Math.Max(_channelAfterId, page.NewestId);
            _channelHasMore = page.Read >= limit && page.NewestId > 0;
            var group = chat.Kind != "Chat" && chat.Kind != "Saved Messages" && chat.Kind != "Bot";
            foreach (var message in page.Messages) TelegramChannelFiles.Add(new TelegramMessageRow(message, group));
            TelegramChannelStatus = TelegramChannelFiles.Count == 0 ? "No messages here yet." : string.Empty;
        }
        catch (TelegramFloodWaitException flood)
        {
            TelegramChannelStatus = $"Telegram asked to wait {flood.Seconds} seconds. Scroll again shortly.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
        finally { if (generation == _channelGeneration) IsTelegramChannelLoading = false; }
    }

    // Plain text only: no files, forwards or anything else can be sent from the chat view.
    private string _telegramCompose = string.Empty;
    private long _localMessageId;
    public string TelegramCompose { get => _telegramCompose; set { if (_telegramCompose == value) return; _telegramCompose = value ?? string.Empty; OnPropertyChanged(); } }

    public async Task SendTelegramTextAsync()
    {
        var text = _telegramCompose.Trim();
        if (_telegramCatalogue is null || _channelChat is not { } chat || text.Length == 0) return;
        TelegramCompose = string.Empty;
        try
        {
            await Task.Run(() => _telegramCatalogue.SendTextAsync(chat.Id, text));
            // Shown at the end straight away; if older messages are still unread it will arrive in its place as you scroll.
            if (!_channelHasMore)
                TelegramChannelFiles.Add(new TelegramMessageRow(new TelegramChatMessage(--_localMessageId, DateTimeOffset.Now, true, string.Empty, text, null), false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramCompose = text;
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
    }

    public void ToggleTelegramFile(TelegramMessageRow row)
    {
        if (!row.IsFile) return;
        row.IsSelected = !row.IsSelected;
        RaiseChannelSelection();
    }

    public void SelectAllTelegramFiles()
    {
        var all = TelegramChannelFiles.Any(f => f.IsFile) && TelegramChannelFiles.Where(f => f.IsFile).All(f => f.IsSelected);
        foreach (var row in TelegramChannelFiles.Where(r => r.IsFile)) row.IsSelected = !all;
        RaiseChannelSelection();
    }

    /// <summary>Adds the ticked files to the library: all as one audiobook, or each as its own.</summary>
    public async Task AddTelegramFilesAsync(bool asOneBook)
    {
        if (_telegramCatalogue is null || _channelChat is null || !CanAddTelegramFiles) return;
        var ids = TelegramChannelFiles.Where(f => f.IsFile && f.IsSelected).Select(f => f.MessageId).ToList();
        var chatId = _channelChat.Id;
        IsTelegramChannelLoading = true;
        try
        {
            var added = await Task.Run(() => _telegramCatalogue.AddFilesAsync(chatId, ids, asOneBook));
            try { await CreateReconciler().RunAsync(CancellationToken.None, [AudiobookSource.Telegram]); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            await ReloadAsync();
            TelegramScanStatus = added == 1 ? "Added 1 audiobook to your Telegram library." : $"Added {added} audiobooks to your Telegram library.";
            _libraryPage = LibraryPage.None;
            RaiseNavigationState();
            RaiseTelegramScanState();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
        finally { IsTelegramChannelLoading = false; }
    }

    // ---- Audible catalogue search ------------------------------------------------------------------------------

    public ObservableCollection<AudibleSearchItem> AudibleSearchResults { get; } = [];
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
        _audibleSearchCts?.Cancel();
        var cts = _audibleSearchCts = new CancellationTokenSource();
        _audibleQuery = _catalogueSearchText.Trim();
        _audiblePage = 0;
        _audibleMarket = -1;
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
                var item = new AudibleSearchItem(r, have.Contains(AudiobookIds.ForAudible(r.Asin)));
                AudibleSearchResults.Add(item); // each card appears as soon as it is parsed…
                _ = LoadAudibleSearchCoverAsync(item, token); // …and its cover loads on its own, not after the whole batch
                if (string.IsNullOrWhiteSpace(r.Description)) _ = EnrichSearchItemAsync(item, token);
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
                else Avalonia.Threading.Dispatcher.UIThread.Post(() => item.Update(item.Result with { Description = "Audible has no description for this title." }));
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
        if (!item.CanAdd || AudibleLibraryAddPage is not { } addPage) return;
        var result = item.Result;
        var id = AudiobookIds.ForAudible(result.Asin);
        item.IsAdding = true;
        try
        {
            AudibleSearchStatus = $"Opening Audible's page for “{result.Title}”…";
            var returned = await addPage.OpenAsync(result.Asin, result.Title);
            if (!returned)
            {
                AudibleSearchStatus = $"Audible's page was closed. “{result.Title}” has not been marked Added.";
                return;
            }

            AudibleSearchStatus = $"Checking whether “{result.Title}” is now in your Audible library…";
            var previousSuccessfulSync = LastSuccessfulSync;
            await SyncLibraryAsync();

            // SyncLibraryAsync preserves the existing local catalogue when the remote
            // request fails. A stale local row must never be treated as proof that
            // Audible accepted the new library addition.
            if (LastSuccessfulSync is null || LastSuccessfulSync == previousSuccessfulSync)
            {
                AudibleSearchStatus = "Audible was not able to confirm a fresh library sync. The title has not been marked Added; check your connection and sync again.";
                return;
            }

            if (!_allBooks.Any(book => string.Equals(book.Id, id, StringComparison.Ordinal)))
            {
                AudibleSearchStatus = $"Returned from Audible, but “{result.Title}” was not found in the connected account's library. Check that you used the same Audible account, finish Add to Library on Audible, then sync again.";
                return;
            }

            item.IsAdded = true;
            AudibleSearchStatus = $"Verified: “{result.Title}” is in your Audible library.";
            _ = ClassifyPodcastsAsync();
        }
        catch (OperationCanceledException)
        {
            AudibleSearchStatus = "Audible library addition was cancelled.";
        }
        catch (Exception)
        {
            AudibleSearchStatus = "Could not open or verify the Audible title page. Your library has not been marked Added.";
        }
        finally
        {
            item.IsAdding = false;
        }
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
        if (TelegramUploader is not { } uploader || _uploadBook is not { } book) return Task.CompletedTask;
        var paths = book.Tracks.Count > 0 ? book.Tracks.Select(t => t.Path).ToList() : [book.AudioFilePath!];
        var cover = !string.IsNullOrWhiteSpace(book.CoverImagePath) && AudioPath.Exists(book.CoverImagePath) ? book.CoverImagePath : null;
        var request = new TelegramUploadRequest(book.Title, book.Author, book.Narrator, book.Length, book.FileSizeLabel,
            book.Description, cover, paths);
        var id = ++_uploadNotificationCounter;
        var title = book.Title;
        var destination = chat.Title;
        var notify = Views.MainView.PlatformUploadNotificationAction;

        _isTelegramUploadVisible = false;
        _uploadBook = null;
        SelectTab(0);
        RaiseNavigationState();
        notify?.Invoke(id, title, $"Uploading to {destination}…", true);

        _ = Task.Run(async () =>
        {
            try
            {
                // Progress<T> posts asynchronously, so a late "100%" could overwrite the final "Uploaded"
                // notification and leave it spinning. Report synchronously and stop once finished.
                var finished = false;
                var gate = new object();
                void Report(string text, bool ongoing)
                {
                    lock (gate)
                    {
                        if (finished) return;
                        if (!ongoing) finished = true;
                        notify?.Invoke(id, title, text, ongoing);
                    }
                }
                try
                {
                    await uploader.UploadAsync(chat.Id, request, new DirectProgress(text => Report(text, true)), CancellationToken.None);
                    Report($"Uploaded to {destination}.", false);
                }
                catch (Exception ex)
                {
                    Report("Upload failed: " + TelegramErrorMessages.Describe(ex.Message), false);
                }
            }
            catch (Exception) { }
        });
        return Task.CompletedTask;
    }
}

/// <summary>Reports on the calling thread, so progress can never arrive after the operation has completed.</summary>
internal sealed class DirectProgress(Action<string> report) : IProgress<string>
{
    public void Report(string value) => report(value);
}
