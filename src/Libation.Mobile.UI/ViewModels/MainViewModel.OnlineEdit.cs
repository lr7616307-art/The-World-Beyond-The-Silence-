using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed record OnlineBookResult(string Source, string Title, string Author, string Narrator, string Date,
    string Description, string Series, string CoverUrl, string Asin);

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

    public bool IsOnlinePageVisible => _onlinePage.Length > 0;
    public bool IsAudibleImportPage => _onlinePage == "audible";
    public bool IsCoverSearchPage => _onlinePage == "cover";
    public string OnlinePageTitle => _onlinePage == "audible" ? "Import from Audible" : "Find cover";
    public string OnlineQuery { get => _onlineQuery; set => SetField(ref _onlineQuery, value); }
    public string OnlineStatus { get => _onlineStatus; private set { SetField(ref _onlineStatus, value); OnPropertyChanged(nameof(HasOnlineStatus)); } }
    public bool HasOnlineStatus => !string.IsNullOrWhiteSpace(_onlineStatus);
    public bool OnlineBusy { get => _onlineBusy; private set { if (_onlineBusy == value) return; _onlineBusy = value; OnPropertyChanged(); } }

    private void RaiseOnlinePage()
    {
        OnPropertyChanged(nameof(IsOnlinePageVisible));
        OnPropertyChanged(nameof(IsAudibleImportPage));
        OnPropertyChanged(nameof(IsCoverSearchPage));
        OnPropertyChanged(nameof(OnlinePageTitle));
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
                OnlineResults.Add(new OnlineBookResult("Audible", r.Title, r.Author, r.Narrator, string.Empty, r.Description, r.Series, r.CoverUrl, r.Asin));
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

    private async Task ReloadAfterEditAsync(string bookId)
    {
        _allBooks = await _repository.GetBooksAsync();
        ApplyFilter(_allBooks);
        _detailBook = _allBooks.FirstOrDefault(b => b.Id == bookId);
        OnPropertyChanged(nameof(DetailBook));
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
            if (!string.IsNullOrWhiteSpace(r.Asin)) await ImportChaptersForDetailBookAsync();
        }
        catch (Exception) { OnlineStatus = "Import failed. Try again."; }
        finally { OnlineBusy = false; }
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
