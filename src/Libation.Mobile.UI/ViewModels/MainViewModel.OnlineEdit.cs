using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed record OnlineBookResult(string Source, string Title, string Author, string Narrator, string Date,
    string Description, string Series, string CoverUrl, string Asin, string Length = "")
{
    public bool IsHeader => Source == "#header";
    public bool IsCard => Source != "#header";
    public bool HasAsin => Asin.Length > 0 && !IsHeader;
    public bool HasLength => Length.Length > 0;
    public string LengthLabel => "Duration: " + Length;
}

public sealed partial class MainViewModel
{
    private static readonly HttpClient OnlineHttp = new() { Timeout = TimeSpan.FromSeconds(25) };

    private string _onlinePage = string.Empty; // "", "audible", "cover"
    private string _onlineQuery = string.Empty;
    private string _onlineStatus = string.Empty;
    private bool _onlineBusy;
    private CancellationTokenSource? _onlineCts;

    public ObservableCollection<OnlineBookResult> OnlineResults { get; } = new();
    public ObservableCollection<ImageHit> ImageResults { get; } = new();

    public string OnlineLocalDuration
    {
        get
        {
            var book = _detailBook is null ? null : _allBooks.FirstOrDefault(b => b.Id == _detailBook.Id) ?? _detailBook;
            var ms = book is null ? 0 : ChapterImportRules.LocalDurationMs(book);
            if (ms <= 0) return string.Empty;
            var t = TimeSpan.FromMilliseconds(ms);
            return $"Your file: {(int)t.TotalHours}h {t.Minutes}m {t.Seconds}s";
        }
    }
    public bool IsAudibleResults => _onlinePage == "audible";
    public bool IsOnlinePageVisible => _onlinePage.Length > 0;
    public bool IsAudibleImportPage => _onlinePage == "audible";
    public bool IsBookResultsPage => _onlinePage is "audible" or "play";
    public bool IsCoverSearchPage => _onlinePage == "cover";
    public string OnlinePageTitle => _onlinePage switch { "audible" => "Import from Audible", "play" => "Sources", _ => "Find cover" };
    public string OnlineQuery { get => _onlineQuery; set => SetField(ref _onlineQuery, value); }
    public string OnlineStatus { get => _onlineStatus; private set { SetField(ref _onlineStatus, value); OnPropertyChanged(nameof(HasOnlineStatus)); } }
    public bool HasOnlineStatus => !string.IsNullOrWhiteSpace(_onlineStatus);
    public bool OnlineBusy { get => _onlineBusy; private set { if (_onlineBusy == value) return; _onlineBusy = value; OnPropertyChanged(); } }

    private void RaiseOnlinePage()
    {
        OnPropertyChanged(nameof(IsOnlinePageVisible));
        OnPropertyChanged(nameof(IsAudibleImportPage));
        OnPropertyChanged(nameof(IsBookResultsPage));
        OnPropertyChanged(nameof(IsCoverSearchPage));
        OnPropertyChanged(nameof(OnlinePageTitle)); OnPropertyChanged(nameof(OnlineLocalDuration)); OnPropertyChanged(nameof(IsAudibleResults));
    }

    public async Task OpenAudibleImportAsync()
    {
        if (_detailBook is null) return;
        _onlinePage = "audible";
        OnlineQuery = BuildSearchText(_detailBook);
        OnlineResults.Clear(); ImageResults.Clear(); OnlineStatus = string.Empty;
        RaiseOnlinePage();
        await SearchAudibleForEditAsync();
    }

    public async Task OpenPlayScanAsync()
    {
        if (_detailBook is null) return;
        _onlinePage = "play";
        OnlineQuery = BuildSearchText(_detailBook);
        OnlineResults.Clear(); ImageResults.Clear(); OnlineStatus = string.Empty;
        RaiseOnlinePage();
        await SearchOnlineAsync();
    }

    /// <summary>Runs the search for whichever online page is open.</summary>
    public Task SearchOnlineAsync() => _onlinePage switch
    {
        "cover" => SearchCoverImagesAsync(),
        "play" => SearchPlayBooksAsync(),
        _ => SearchAudibleForEditAsync()
    };

    private static OnlineBookResult Header(string text) => new("#header", text, "", "", "", "", "", "", "");

    public async Task SearchPlayBooksAsync()
    {
        var query = OnlineQuery.Trim();
        if (query.Length == 0) return;
        var ct = NewOnlineToken();
        OnlineBusy = true; OnlineStatus = "Searching Google, Apple Books and Open Library…"; OnlineResults.Clear();
        try
        {
            var play = new PlayStoreLookup(OnlineHttp);
            var lookup = new GoogleBooksLookup(OnlineHttp);
            async Task<List<GoogleBookResult>> Safe(Func<Task<List<GoogleBookResult>>> f)
            {
                try { return await f(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { return new List<GoogleBookResult>(); }
            }
            var books = Safe(() => play.SearchAsync(query, "books", ct));
            var audio = Safe(() => play.SearchAsync(query, "audiobooks", ct));
            var apple = Safe(() => lookup.SearchAppleAsync(query, ct));
            var open = Safe(() => lookup.SearchOpenLibraryAsync(query, ct));
            await Task.WhenAll(books, audio, apple, open);
            void Add(string source, string kind, List<GoogleBookResult> list)
            {
                foreach (var r in list)
                    OnlineResults.Add(new OnlineBookResult(source, r.Title, r.Author, kind, r.Date, r.Description, string.Empty, r.CoverUrl, string.Empty));
            }
            var google = books.Result.Count + audio.Result.Count;
            if (google > 0)
            {
                OnlineResults.Add(Header("Google Play"));
                Add("Google Play Books", "Audiobook", audio.Result);
                Add("Google Play Books", "Ebook", books.Result);
            }
            if (apple.Result.Count > 0) { OnlineResults.Add(Header("Apple Books")); Add("Apple Books", string.Empty, apple.Result); }
            if (open.Result.Count > 0) { OnlineResults.Add(Header("Open Library")); Add("Open Library", string.Empty, open.Result); }
            OnlineStatus = OnlineResults.Count == 0 ? "No results. Edit the search and try again." : string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { OnlineStatus = "Could not search. Check your connection."; }
        finally { OnlineBusy = false; }
    }

    public Task ApplyOnlineResultAsync(OnlineBookResult r) => r.Source == "Audible" ? ApplyAudibleResultAsync(r) : ApplyPlayResultAsync(r);

    private async Task ApplyPlayResultAsync(OnlineBookResult r)
    {
        if (_detailBook is not { } book) return;
        OnlineBusy = true; OnlineStatus = "Importing from " + r.Source + "…";
        try
        {
            var current = _allBooks.FirstOrDefault(b => b.Id == book.Id) ?? book;
            var updated = current with
            {
                Title = string.IsNullOrWhiteSpace(r.Title) ? current.Title : r.Title,
                Author = string.IsNullOrWhiteSpace(r.Author) ? current.Author : r.Author,
                Description = string.IsNullOrWhiteSpace(r.Description) ? current.Description : r.Description,
                ReleaseDate = string.IsNullOrWhiteSpace(r.Date) ? current.ReleaseDate : r.Date
            };
            var cover = await DownloadCoverAsync(book.Id, r.CoverUrl);
            if (cover is not null) updated = updated with { CoverImagePath = cover };
            await _repository.UpsertAsync(updated);
            await ReloadAfterEditAsync(book.Id);
            CloseOnlinePage();
            AudioImportStatus = "Imported from " + r.Source + ": " + updated.Title;
        }
        catch (Exception) { OnlineStatus = "Import failed. Try again."; }
        finally { OnlineBusy = false; }
    }

    public async Task OpenCoverSearchAsync()
    {
        if (_detailBook is null) return;
        _onlinePage = "cover";
        OnlineQuery = BuildSearchText(_detailBook);
        OnlineResults.Clear(); ImageResults.Clear(); OnlineStatus = string.Empty;
        RaiseOnlinePage();
        await SearchCoverImagesAsync();
    }

    public void CloseOnlinePage()
    {
        _onlineCts?.Cancel();
        _onlinePage = string.Empty;
        OnlineBusy = false;
        RaiseOnlinePage();
    }

    private static string BuildSearchText(Audiobook book)
        => string.IsNullOrWhiteSpace(book.Author) ? book.Title : book.Title + " " + book.Author;

    private CancellationToken NewOnlineToken()
    {
        _onlineCts?.Cancel();
        _onlineCts = new CancellationTokenSource();
        return _onlineCts.Token;
    }

    public async Task SearchAudibleForEditAsync()
    {
        var query = OnlineQuery.Trim();
        if (query.Length == 0) return;
        var ct = NewOnlineToken();
        OnlineBusy = true; OnlineStatus = "Searching Audible…"; OnlineResults.Clear();
        try
        {
            var found = await new AudibleCatalogLookup(OnlineHttp).SearchAsync(query, ct);
            foreach (var r in found.Take(25))
                OnlineResults.Add(new OnlineBookResult("Audible", r.Title, r.Author, r.Narrator, string.Empty, r.Description, r.Series, r.CoverUrl, r.Asin, r.Length));
            OnlineStatus = OnlineResults.Count == 0 ? "No results. Edit the search and try again." : string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { OnlineStatus = "Could not reach Audible. Check your connection."; }
        finally { OnlineBusy = false; }
    }

    public async Task SearchCoverImagesAsync()
    {
        var query = OnlineQuery.Trim();
        if (query.Length == 0) return;
        var ct = NewOnlineToken();
        OnlineBusy = true; OnlineStatus = "Searching images…"; ImageResults.Clear();
        try
        {
            var hits = await new CoverImageSearch(OnlineHttp).SearchAsync(query, ct);
            foreach (var h in hits) ImageResults.Add(h);
            OnlineStatus = ImageResults.Count == 0
                ? "No images came back (the search page may have changed or blocked this request). Try other words, or use Change Cover."
                : string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { OnlineStatus = "Could not load image results. Check your connection."; }
        finally { OnlineBusy = false; }
    }

    private async Task<string?> DownloadCoverAsync(string bookId, params string[] urls)
    {
        foreach (var url in urls.Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            try
            {
                var bytes = await OnlineHttp.GetByteArrayAsync(url);
                if (bytes.Length < 1024 || _coverArtImportService is null) continue;
                using var ms = new MemoryStream(bytes);
                return await _coverArtImportService.ImportAsync(bookId, "cover.jpg", ms);
            }
            catch (Exception) { /* try the next address */ }
        }
        return null;
    }

    private static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private async Task ReloadAfterEditAsync(string bookId)
    {
        _allBooks = await _repository.GetBooksAsync();
        ApplyFilter(_allBooks);
        _detailBook = _allBooks.FirstOrDefault(b => b.Id == bookId);
        OnPropertyChanged(nameof(DetailBook));
        if (_nowPlayingBook?.Id == bookId && _detailBook is not null)
        {
            NowPlayingBook = _detailBook; // keep the playing copy (chapter sheet, mini player) in step with the edit
            _currentChapterStartMs = -2;
            OnPropertyChanged(nameof(NowPlayingChapterRows));
        }
        BeginEdit(bookId); // refresh the editor fields from what was just saved
        RefreshEditTracks();
    }

    public async Task UseCoverImageAsync(ImageHit hit)
    {
        if (_detailBook is not { } book) return;
        OnlineBusy = true; OnlineStatus = "Downloading cover…";
        var path = await DownloadCoverAsync(book.Id, hit.FullUrl, hit.ThumbUrl);
        OnlineBusy = false;
        if (path is null) { OnlineStatus = "That image could not be downloaded. Pick another."; return; }
        var current = _allBooks.FirstOrDefault(b => b.Id == book.Id) ?? book;
        await _repository.UpsertAsync(current with { CoverImagePath = path });
        await ReloadAfterEditAsync(book.Id);
        CloseOnlinePage();
        AudioImportStatus = "Cover updated.";
    }

    /// <summary>Audible import: fills cover, title, author, narrator, series and description from the chosen result.</summary>
    public async Task ApplyAudibleResultAsync(OnlineBookResult r)
    {
        if (_detailBook is not { } book) return;
        OnlineBusy = true; OnlineStatus = "Importing from Audible…";
        try
        {
            var detail = string.IsNullOrWhiteSpace(r.Asin) ? null : await new AudibleCatalogLookup(OnlineHttp).GetByAsinAsync(r.Asin);
            var description = !string.IsNullOrWhiteSpace(detail?.Description) ? detail!.Description : r.Description;
            var current = _allBooks.FirstOrDefault(b => b.Id == book.Id) ?? book;
            var updated = current with
            {
                Title = string.IsNullOrWhiteSpace(r.Title) ? current.Title : r.Title,
                Author = string.IsNullOrWhiteSpace(r.Author) ? current.Author : r.Author,
                Narrator = string.IsNullOrWhiteSpace(r.Narrator) ? current.Narrator : r.Narrator,
                Series = string.IsNullOrWhiteSpace(r.Series) ? current.Series : r.Series,
                Description = string.IsNullOrWhiteSpace(description) ? current.Description : description
            };
            var cover = await DownloadCoverAsync(book.Id, r.CoverUrl);
            if (cover is not null) updated = updated with { CoverImagePath = cover };
            await _repository.UpsertAsync(updated);
            await ReloadAfterEditAsync(book.Id);
            CloseOnlinePage();
            AudioImportStatus = "Imported from Audible: " + updated.Title;
        }
        catch (Exception) { OnlineStatus = "Import failed. Try again."; }
        finally { OnlineBusy = false; }
    }

    /// <summary>Chapters card: forcefully replaces this book's chapters with the picked Audible title's chapters.</summary>
    public async Task ImportChaptersOnlyAsync(OnlineBookResult r)
    {
        if (_detailBook is not { } book || string.IsNullOrWhiteSpace(r.Asin)) return;
        OnlineBusy = true; OnlineStatus = "Importing chapters from Audible…";
        try
        {
            await ImportChaptersForAsinAsync(book.Id, r.Asin);
            if (ChapterImportStatus.StartsWith("Imported", StringComparison.Ordinal)) CloseOnlinePage();
            else OnlineStatus = ChapterImportStatus;
        }
        catch (Exception) { OnlineStatus = "Chapter import failed. Try again."; }
        finally { OnlineBusy = false; }
    }

    /// <summary>
    /// Applies the chapters of the exact Audible title the user picked. Start times snap to the file boundaries
    /// of multi-file books when within a few seconds, so seeking lands on the real start of a file.
    /// </summary>
    private async Task ImportChaptersForAsinAsync(string bookId, string asin)
    {
        var book = _allBooks.FirstOrDefault(b => b.Id == bookId);
        if (book is null) return;
        // Audible's public catalogue (what the Audible app shows) first, then the signed-in account's metadata.
        string source = "Audible catalogue";
        var chapters = new List<AudiobookChapter>();
        long audibleRuntime = 0;
        try
        {
            var (pub, runtime, region) = await new AudnexChapters(OnlineHttp).GetAsync(asin);
            chapters = AudiobookChapterService.Normalize(pub).ToList();
            audibleRuntime = runtime;
            source = "Audible catalogue (" + region + ")";
        }
        catch (Exception) { chapters = new List<AudiobookChapter>(); }
        if (chapters.Count == 0 && _audiobookDetailsProvider is not null)
        {
            try
            {
                var details = await _audiobookDetailsProvider.GetDetailsAsync(asin, CancellationToken.None);
                chapters = AudiobookChapterService.Normalize(details?.Chapters).ToList();
                audibleRuntime = details?.RuntimeLengthMilliseconds ?? 0;
                source = "your Audible account";
            }
            catch (Exception) { /* nothing from the account either */ }
        }
        if (chapters.Count == 0) { ChapterImportStatus = "Audible has no chapter list for this title."; return; }

        var local = ChapterImportRules.LocalDurationMs(book);
        if (local > 0) chapters = chapters.Where(c => c.StartPositionMilliseconds < local).ToList();
        if (chapters.Count == 0) { ChapterImportStatus = "Chapters not imported: they all start after the end of this file."; return; }

        if (book.Tracks.Count > 1)
        {
            var starts = new List<long>(); long offset = 0;
            foreach (var t in book.Tracks) { starts.Add(offset); offset += t.SafeDuration; }
            for (var i = 0; i < chapters.Count; i++)
            {
                var near = starts.Where(st => Math.Abs(st - chapters[i].StartPositionMilliseconds) <= 6_000)
                    .OrderBy(st => Math.Abs(st - chapters[i].StartPositionMilliseconds)).FirstOrDefault(-1);
                if (near >= 0) chapters[i] = new AudiobookChapter(chapters[i].Title, near);
            }
            chapters = chapters.GroupBy(c => c.StartPositionMilliseconds).Select(g => g.First()).OrderBy(c => c.StartPositionMilliseconds).ToList();
        }

        await _repository.UpsertAsync(book with { Chapters = chapters });
        await ReloadAfterEditAsync(bookId);
        var gap = audibleRuntime <= 0 || local <= 0 ? 0 : Math.Abs(local - audibleRuntime);
        ChapterImportStatus = gap > ChapterImportRules.ToleranceMilliseconds
            ? $"Imported {chapters.Count} chapters from {source}. This file differs from the Audible version by about {Math.Round(gap / 60000d)} min, so later chapters may be slightly off."
            : $"Imported {chapters.Count} chapters from {source}: {chapters[0].Title} at {Clock(chapters[0].StartPositionMilliseconds)}, then {(chapters.Count > 1 ? chapters[1].Title + " at " + Clock(chapters[1].StartPositionMilliseconds) : "")}.";
    }

    /// <summary>Scan: looks the book up on Google Play Books and fills only what is still empty.</summary>
    public async Task ScanGooglePlayAsync()
    {
        if (_detailBook is not { } book) return;
        IsScanningInfo = false;
        AudioImportStatus = "Scanning Google Play Books…";
        try
        {
            var results = await new GoogleBooksLookup(OnlineHttp).SearchAsync(book.Title, book.Author);
            var best = results
                .Select(x => (Item: x, Score: AudibleCatalogLookup.TitleScore(book.Title, x.Title)
                    + (AudibleCatalogLookup.AuthorMatches(book.Author, x.Author) ? 0.05 : 0)))
                .Where(x => x.Score >= 0.6).OrderByDescending(x => x.Score).FirstOrDefault();
            if (best.Item is null) { AudioImportStatus = "No clear match on Google Play Books. Nothing was changed."; return; }
            var m = best.Item;
            var current = _allBooks.FirstOrDefault(b => b.Id == book.Id) ?? book;
            var updated = current with
            {
                Author = string.IsNullOrWhiteSpace(current.Author) ? m.Author : current.Author,
                Description = string.IsNullOrWhiteSpace(current.Description) ? m.Description : current.Description,
                ReleaseDate = string.IsNullOrWhiteSpace(current.ReleaseDate) ? m.Date : current.ReleaseDate
            };
            if (string.IsNullOrWhiteSpace(current.CoverImagePath) && m.CoverUrl.Length > 0)
            {
                var cover = await DownloadCoverAsync(book.Id, m.CoverUrl);
                if (cover is not null) updated = updated with { CoverImagePath = cover };
            }
            await _repository.UpsertAsync(updated);
            await ReloadAfterEditAsync(book.Id);
            AudioImportStatus = "Scan finished: filled in the missing details from Google Play Books.";
        }
        catch (Exception) { AudioImportStatus = "Could not reach Google Play Books. Check your connection."; }
    }
}
