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

    public void OpenAudiobookBaySearchPage()
    {
        if (!_audiobookBayConnected) return;
        AudiobookBaySearchText = string.Empty;
        AudiobookBaySearchResults.Clear();
        _audiobookBaySearchStatus = string.Empty;
        OnPropertyChanged(nameof(AudiobookBaySearchStatus));
        _libraryPage = LibraryPage.AudiobookBaySearch;
        RaiseNavigationState();
    }

    public async Task OpenAudiobookBayLatestPageAsync()
    {
        if (!_audiobookBayConnected) return;
        _libraryPage = LibraryPage.AudiobookBayLatest;
        RaiseNavigationState();
        await LoadAudiobookBayResultsAsync(string.Empty, CancellationToken.None);
    }

    public void CloseLibraryPage()
    {
        _libraryPage = _libraryPage switch
        {
            LibraryPage.TelegramChannel => LibraryPage.TelegramManage,
            LibraryPage.AudiobookBayDetails => _audiobookBayReturnPage,
            LibraryPage.AudiobookBaySearch or LibraryPage.AudiobookBayLatest => LibraryPage.TorrentAdd,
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
    public bool IsDetailTorrentBook => _detailBook?.Source == AudiobookSource.Torrent;
    public bool IsDetailNotTorrentBook => !IsDetailTorrentBook;
    public bool HasNoDetailTorrentFiles => DetailTorrentFiles.Count == 0;

    private async Task LoadDetailTorrentFilesAsync()
    {
        DetailTorrentFiles.Clear();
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
            if (_detailBook?.Id != book.Id) return;
            foreach (var f in files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)) DetailTorrentFiles.Add(new TorrentFileRow(f));
        }
        catch (Exception) { }
        OnPropertyChanged(nameof(HasNoDetailTorrentFiles));
    }

    // ---- Telegram channel and group list (search) ------------------------------------------------------------

    public ObservableCollection<TelegramChatItem> VisibleTelegramChats { get; } = [];
    private string _telegramChatSearch = string.Empty;
    public string TelegramChatSearch
    {
        get => _telegramChatSearch;
        set { if (_telegramChatSearch == value) return; _telegramChatSearch = value ?? string.Empty; OnPropertyChanged(); RefreshVisibleTelegramChats(); }
    }

    private void RefreshVisibleTelegramChats()
    {
        var query = _telegramChatSearch.Trim();
        var matches = TelegramChats
            .Where(c => query.Length == 0 || c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Where(c => _isTelegramUploadVisible ? c.CanPost : (c.HasAudio || c.IsSelected))
            .ToList();
        VisibleTelegramChats.Clear();
        foreach (var chat in matches) VisibleTelegramChats.Add(chat);
        OnPropertyChanged(nameof(HasNoVisibleTelegramChats));
    }
    public bool HasNoVisibleTelegramChats => VisibleTelegramChats.Count == 0 && !string.IsNullOrWhiteSpace(_telegramChatSearch);

    // ---- Browsing one channel or group and adding files by hand ----------------------------------------------

    public ObservableCollection<TelegramFileRow> TelegramChannelFiles { get; } = [];
    private TelegramChatItem? _channelChat;
    private bool _isTelegramChannelLoading;
    private string _telegramChannelStatus = string.Empty;
    public string TelegramChannelTitle => _channelChat?.Title ?? string.Empty;
    public bool IsTelegramChannelLoading { get => _isTelegramChannelLoading; private set { if (_isTelegramChannelLoading == value) return; _isTelegramChannelLoading = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanAddTelegramFiles)); } }
    public string TelegramChannelStatus { get => _telegramChannelStatus; private set { if (_telegramChannelStatus == value) return; _telegramChannelStatus = value; OnPropertyChanged(); } }
    public int TelegramChannelSelectedCount => TelegramChannelFiles.Count(f => f.IsSelected);
    public bool CanAddTelegramFiles => !_isTelegramChannelLoading && TelegramChannelSelectedCount > 0;
    public string TelegramChannelSelectionLabel => TelegramChannelSelectedCount == 0 ? "Tap files to select them" : $"{TelegramChannelSelectedCount} selected";

    private void RaiseChannelSelection()
    {
        OnPropertyChanged(nameof(TelegramChannelSelectedCount));
        OnPropertyChanged(nameof(CanAddTelegramFiles));
        OnPropertyChanged(nameof(TelegramChannelSelectionLabel));
    }

    public async Task OpenTelegramChannelAsync(TelegramChatItem chat)
    {
        if (_telegramCatalogue is null) return;
        _channelChat = chat;
        _libraryPage = LibraryPage.TelegramChannel;
        TelegramChannelFiles.Clear();
        OnPropertyChanged(nameof(TelegramChannelTitle));
        RaiseChannelSelection();
        RaiseNavigationState();
        IsTelegramChannelLoading = true;
        TelegramChannelStatus = "Reading this channel…";
        try
        {
            var progress = new Progress<TelegramScanProgress>(p => TelegramChannelStatus = p.Note
                ?? $"Reading this channel… {p.MessagesScanned:N0} messages");
            var items = await Task.Run(() => _telegramCatalogue.LoadChatFilesAsync(chat.Id, chat.Title, chat.Kind, progress));
            foreach (var item in items) TelegramChannelFiles.Add(new TelegramFileRow(item));
            TelegramChannelStatus = items.Count == 0
                ? "No audio files found in this channel or group."
                : $"{items.Count} audio file{(items.Count == 1 ? "" : "s")}";
        }
        catch (TelegramFloodWaitException flood)
        {
            TelegramChannelStatus = $"Telegram asked to wait {flood.Seconds} seconds. Try again shortly.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TelegramChannelStatus = TelegramErrorMessages.Describe(ex.Message);
        }
        finally { IsTelegramChannelLoading = false; }
    }

    public void ToggleTelegramFile(TelegramFileRow row)
    {
        row.IsSelected = !row.IsSelected;
        RaiseChannelSelection();
    }

    public void SelectAllTelegramFiles()
    {
        var all = TelegramChannelFiles.Count > 0 && TelegramChannelFiles.All(f => f.IsSelected);
        foreach (var row in TelegramChannelFiles) row.IsSelected = !all;
        RaiseChannelSelection();
    }

    /// <summary>Adds the ticked files to the library: all as one audiobook, or each as its own.</summary>
    public async Task AddTelegramFilesAsync(bool asOneBook)
    {
        if (_telegramCatalogue is null || _channelChat is null || !CanAddTelegramFiles) return;
        var ids = TelegramChannelFiles.Where(f => f.IsSelected).Select(f => f.MessageId).ToList();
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
            var added = new List<AudibleSearchItem>();
            foreach (var r in page.Results)
            {
                if (!known.Add(r.Asin)) continue;
                var item = new AudibleSearchItem(r, have.Contains(AudiobookIds.ForAudible(r.Asin)));
                AudibleSearchResults.Add(item); // each card appears as soon as it is parsed…
                added.Add(item);
                _ = LoadAudibleSearchCoverAsync(item, token); // …and its cover loads on its own, not after the whole batch
                if (string.IsNullOrWhiteSpace(r.Description)) _ = EnrichSearchItemAsync(item, token);
            }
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

    /// <summary>Puts a found audiobook into the library as a metadata card.</summary>
    public IAudibleLibraryAdder? AudibleLibraryAdder { get; set; }

    public async Task AddAudibleResultAsync(AudibleSearchItem item)
    {
        if (!item.CanAdd) return;
        var r = item.Result;
        var id = AudiobookIds.ForAudible(r.Asin);
        try
        {
            if (AudibleLibraryAdder is { } adder)
            {
                AudibleSearchStatus = $"Adding “{r.Title}” to your Audible library…";
                var failure = await adder.AddAsync(r.Asin);
                if (failure is not null)
                {
                    AudibleSearchStatus = "Audible would not add that title to your library. " + failure;
                    return;
                }
            }
            if (_allBooks.All(b => b.Id != id))
            {
                var book = new Audiobook(id, r.Title, r.Author, r.Narrator, r.Length, "Added from Audible search")
                {
                    Series = r.Series,
                    Description = r.Description,
                    CoverImageUrl = r.CoverUrl
                };
                if (item.CoverPath is { } cover && File.Exists(cover) && _coverArtImportService is not null)
                {
                    await using var stream = File.OpenRead(cover);
                    book = book with { CoverImagePath = await _coverArtImportService.ImportAsync(id, "cover.jpg", stream) };
                }
                await _repository.UpsertAsync(book);
                await ReloadAsync();
            }
            item.IsAdded = true;
            AudibleSearchStatus = $"Added “{r.Title}” to your Audible library and VØRATH.";
            _ = ClassifyPodcastsAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AudibleSearchStatus = "Could not add that audiobook: " + ex.Message;
        }
    }

    // ---- Upload a downloaded book to Telegram -----------------------------------------------------------------

    public ITelegramUploader? TelegramUploader { get; set; }
    private bool _isTelegramUploadVisible;
    private Audiobook? _uploadBook;
    private bool _isUploading;
    private string _telegramUploadStatus = string.Empty;
    private CancellationTokenSource? _uploadCts;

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
                var status = new Progress<string>(text => notify?.Invoke(id, title, text, true));
                await uploader.UploadAsync(chat.Id, request, status, CancellationToken.None);
                notify?.Invoke(id, title, $"Uploaded to {destination}.", false);
            }
            catch (Exception ex)
            {
                notify?.Invoke(id, title, "Upload failed: " + TelegramErrorMessages.Describe(ex.Message), false);
            }
        });
        return Task.CompletedTask;
    }
}
