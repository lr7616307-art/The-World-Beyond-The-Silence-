using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly HttpClient UniversalSearchCoverHttp = new() { Timeout = TimeSpan.FromSeconds(18) };
    private static readonly SemaphoreSlim UniversalSearchCoverGate = new(3, 3);
    private CancellationTokenSource? _universalSearchCts;
    private int _universalSearchGeneration;
    private string _universalSearchQuery = string.Empty;
    private string _universalSearchFilter = "All";
    private bool _isUniversalSearchBusy;
    private string _universalSearchStatus = string.Empty;

    public ObservableCollection<UniversalSearchResult> UniversalSearchResults { get; } = [];
    public ObservableCollection<UniversalSearchResult> VisibleUniversalSearchResults { get; } = [];

    /// <summary>Archive.org uses its existing search/rights-aware ViewModel, supplied by MainView.</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<UniversalSearchResult>>>? UniversalArchiveSearchProvider { get; set; }

    public string UniversalSearchQuery
    {
        get => _universalSearchQuery;
        set
        {
            var next = value ?? string.Empty;
            if (_universalSearchQuery == next) return;
            _universalSearchQuery = next;
            OnPropertyChanged();
            UniversalSearchResults.Clear();
            VisibleUniversalSearchResults.Clear();
            IsUniversalSearchBusy = false;
            UniversalSearchStatus = string.Empty;
            OnPropertyChanged(nameof(HasNoUniversalSearchResults));
            _ = DebounceUniversalSearchAsync(next);
        }
    }

    public bool IsUniversalSearchBusy
    {
        get => _isUniversalSearchBusy;
        private set
        {
            if (_isUniversalSearchBusy == value) return;
            _isUniversalSearchBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasUniversalSearchStatus));
            OnPropertyChanged(nameof(HasNoUniversalSearchResults));
        }
    }

    public string UniversalSearchStatus
    {
        get => _universalSearchStatus;
        private set
        {
            if (_universalSearchStatus == value) return;
            _universalSearchStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasUniversalSearchStatus));
        }
    }

    public bool HasUniversalSearchStatus => !string.IsNullOrWhiteSpace(UniversalSearchStatus);
    public bool HasNoUniversalSearchResults => !IsUniversalSearchBusy
        && UniversalSearchQuery.Trim().Length >= 2
        && VisibleUniversalSearchResults.Count == 0;

    public void SetUniversalSearchSourceFilter(string source)
    {
        var next = string.IsNullOrWhiteSpace(source) ? "All" : source.Trim();
        if (_universalSearchFilter == next) return;
        _universalSearchFilter = next;
        RefreshVisibleUniversalSearchResults();
    }

    public void CancelUniversalSearch()
    {
        var previous = Interlocked.Exchange(ref _universalSearchCts, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        IsUniversalSearchBusy = false;
        UniversalSearchStatus = string.Empty;
    }

    private async Task DebounceUniversalSearchAsync(string query)
    {
        var owner = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _universalSearchCts, owner);
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
            previous.Dispose();
        }

        var generation = Interlocked.Increment(ref _universalSearchGeneration);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(420), owner.Token);
            if (owner.IsCancellationRequested || generation != Volatile.Read(ref _universalSearchGeneration)) return;
            var trimmed = query.Trim();
            if (trimmed.Length < 2)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (generation != Volatile.Read(ref _universalSearchGeneration)) return;
                    UniversalSearchResults.Clear();
                    VisibleUniversalSearchResults.Clear();
                    UniversalSearchStatus = string.Empty;
                    OnPropertyChanged(nameof(HasNoUniversalSearchResults));
                });
                return;
            }

            await SearchUniversalSourcesAsync(trimmed, owner.Token, generation);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        finally
        {
            Interlocked.CompareExchange(ref _universalSearchCts, null, owner);
            owner.Dispose();
        }
    }

    private async Task SearchUniversalSourcesAsync(string query, CancellationToken token, int generation)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != Volatile.Read(ref _universalSearchGeneration)) return;
            UniversalSearchResults.Clear();
            VisibleUniversalSearchResults.Clear();
            UniversalSearchStatus = "Searching all audiobook sources…";
            IsUniversalSearchBusy = true;
        });

        var failures = new ConcurrentBag<string>();
        var tasks = new[]
        {
            RunUniversalSourceAsync("Audible", SearchUniversalAudibleAsync, query, token, generation, failures),
            RunUniversalSourceAsync("Audiobook Bay", SearchUniversalAudiobookBayAsync, query, token, generation, failures),
            RunUniversalSourceAsync("LibriVox", SearchUniversalLibriVoxAsync, query, token, generation, failures),
            RunUniversalSourceAsync("Telegram", SearchUniversalTelegramAsync, query, token, generation, failures),
            RunUniversalSourceAsync("Archive.org", SearchUniversalArchiveOrgAsync, query, token, generation, failures)
        };

        await Task.WhenAll(tasks);
        token.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != Volatile.Read(ref _universalSearchGeneration)) return;
            IsUniversalSearchBusy = false;
            if (UniversalSearchResults.Count == 0)
                UniversalSearchStatus = failures.Count == 0
                    ? "No matching audiobooks found. Try another title, author or narrator."
                    : "No results are available. " + string.Join(" · ", failures.Distinct(StringComparer.Ordinal).OrderBy(x => x));
            else
                UniversalSearchStatus = failures.Count == 0
                    ? string.Empty
                    : "Some sources could not be searched: " + string.Join(", ", failures.Distinct(StringComparer.Ordinal).OrderBy(x => x));
            OnPropertyChanged(nameof(HasNoUniversalSearchResults));
        });
    }

    private async Task RunUniversalSourceAsync(
        string source,
        Func<string, CancellationToken, Task<IReadOnlyList<UniversalSearchResult>>> search,
        string query,
        CancellationToken token,
        int generation,
        ConcurrentBag<string> failures)
    {
        try
        {
            var found = await search(query, token);
            token.ThrowIfCancellationRequested();
            if (found.Count == 0) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != Volatile.Read(ref _universalSearchGeneration) || token.IsCancellationRequested) return;
                var seen = UniversalSearchResults.Select(item => item.Source + "|" + item.CacheKey)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var item in found)
                {
                    var key = item.Source + "|" + item.CacheKey;
                    if (!seen.Add(key)) continue;
                    UniversalSearchResults.Add(item);
                }

                var ordered = UniversalSearchResults
                    .OrderBy(item => UniversalSearchSourceOrder(item.Source))
                    .ToArray();
                UniversalSearchResults.Clear();
                foreach (var item in ordered) UniversalSearchResults.Add(item);
                RefreshVisibleUniversalSearchResults();
            });

            foreach (var item in found)
            {
                if (string.IsNullOrWhiteSpace(item.CoverPath)
                    && (!string.IsNullOrWhiteSpace(item.CoverImageUrl) || item.IsTelegram))
                {
                    item.BeginCoverLoad();
                    _ = CacheUniversalSearchCoverAsync(item, token, generation);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
            {
                DiagnosticLog.Write("Universal Search " + source + " failed: " + exception.GetType().Name);
                failures.Add(source);
            }
        }
    }

    private static int UniversalSearchSourceOrder(string source) => source switch
    {
        "Audible" => 0,
        "Archive.org" => 1,
        "LibriVox" => 2,
        "Telegram" => 3,
        "Audiobook Bay" => 4,
        _ => 5
    };

    private void RefreshVisibleUniversalSearchResults()
    {
        var filtered = UniversalSearchResults
            .Where(item => item.MatchesSourceFilter(_universalSearchFilter))
            .ToArray();
        VisibleUniversalSearchResults.Clear();
        foreach (var item in filtered) VisibleUniversalSearchResults.Add(item);
        OnPropertyChanged(nameof(HasNoUniversalSearchResults));
    }

    private async Task<IReadOnlyList<UniversalSearchResult>> SearchUniversalAudibleAsync(string query, CancellationToken token)
    {
        var market = AudibleCatalogLookup.GetMarketIndex(AudibleMarketplaceProvider?.Invoke() ?? "in");
        var page = await new AudibleCatalogLookup(ScanHttp).SearchPageAsync(query, 0, market, token);
        return page.Results.Select(item => new UniversalSearchResult(
            "Audible", item.Asin, item.Title, item.Author, item.Narrator, item.Length, string.Empty, string.Empty,
            item.CoverUrl, new AudibleSearchItem(item, isAdded: false))).ToArray();
    }

    private async Task<IReadOnlyList<UniversalSearchResult>> SearchUniversalAudiobookBayAsync(string query, CancellationToken token)
    {
        if (_audiobookBayCatalogue is null)
            throw new InvalidOperationException("Audiobook Bay search is unavailable on this device.");
        if (!await EnsureAudiobookBayConnectedAsync())
            throw new InvalidOperationException("Connect Audiobook Bay in Account before searching.");

        var page = await _audiobookBayCatalogue.SearchPageAsync(query, 1, token);
        return page.Books.Select(item => new UniversalSearchResult(
            "Audiobook Bay", item.Id, item.Title, item.Author, item.Narrator, string.Empty,
            item.Format, item.Posted, item.CoverImageUrl, item)).ToArray();
    }

    private static async Task<IReadOnlyList<UniversalSearchResult>> SearchUniversalLibriVoxAsync(string query, CancellationToken token)
    {
        var catalogue = new LibriVoxCatalogueService();
        var books = await catalogue.SearchAsync(query, limit: 18, cancellationToken: token);
        return books.Select(item => new UniversalSearchResult(
            "LibriVox", item.Id, item.Title, item.AuthorsLabel, string.Empty, item.LengthLabel, "MP3",
            item.Language, item.CoverImageUrl, item)).ToArray();
    }

    private async Task<IReadOnlyList<UniversalSearchResult>> SearchUniversalTelegramAsync(string query, CancellationToken token)
    {
        if (_telegramCatalogue is null || !IsTelegramSignedIn)
            throw new InvalidOperationException("Connect Telegram in Account before searching.");
        var hits = await _telegramCatalogue.SearchMessagesAsync(query, 30, token);
        return hits
            .Where(hit => hit.Kind is TelegramSearchHitKind.Audio or TelegramSearchHitKind.AudiobookCover)
            .Select(hit => new UniversalSearchResult(
                "Telegram",
                hit.ChatId + "-" + hit.MessageId,
                hit.Title,
                hit.ChatTitle,
                string.Empty,
                string.Empty,
                Path.GetExtension(hit.Title).TrimStart('.').ToUpperInvariant(),
                hit.ChatKind + " · " + hit.Date.LocalDateTime.ToString("dd MMM yyyy"),
                string.Empty,
                hit))
            .ToArray();
    }

    private async Task<IReadOnlyList<UniversalSearchResult>> SearchUniversalArchiveOrgAsync(string query, CancellationToken token)
    {
        if (UniversalArchiveSearchProvider is null)
            throw new InvalidOperationException("Archive.org search is not initialized.");
        return await UniversalArchiveSearchProvider(query, token);
    }

    private async Task CacheUniversalSearchCoverAsync(UniversalSearchResult result, CancellationToken token, int generation)
    {
        var entered = false;
        try
        {
            await UniversalSearchCoverGate.WaitAsync(token);
            entered = true;

            var keyText = result.Source + "|" + result.CacheKey;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyText))).ToLowerInvariant();
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "universal-search-covers");
            Directory.CreateDirectory(directory);
            var existing = Directory.EnumerateFiles(directory, hash + ".*").FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (generation == Volatile.Read(ref _universalSearchGeneration) && !token.IsCancellationRequested)
                        result.CoverPath = existing;
                });
                return;
            }

            byte[]? bytes = null;
            if (result.ProviderPayload is TelegramSearchHit hit)
            {
                if (_telegramCatalogue is { } telegramCatalogue)
                {
                    var previewPath = await telegramCatalogue.GetMessagePreviewAsync(hit.ChatId, hit.MessageId, directory, token);
                    if (!string.IsNullOrWhiteSpace(previewPath))
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (generation == Volatile.Read(ref _universalSearchGeneration) && !token.IsCancellationRequested)
                                result.CoverPath = previewPath;
                        });
                        return;
                    }
                }
            }
            else if (Uri.TryCreate(result.CoverImageUrl, UriKind.Absolute, out var uri)
                     && uri.Scheme == Uri.UriSchemeHttps)
            {
                using var response = await UniversalSearchCoverHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
                if (!response.IsSuccessStatusCode) return;
                if (response.Content.Headers.ContentLength is > 6 * 1024 * 1024) return;
                bytes = await response.Content.ReadAsByteArrayAsync(token);
            }

            if (bytes is not { Length: > 8 and <= 6 * 1024 * 1024 }) return;
            var extension = DetectImageExtension(bytes);
            if (extension is null) return;
            var path = Path.Combine(directory, hash + extension);
            await File.WriteAllBytesAsync(path, bytes, token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation == Volatile.Read(ref _universalSearchGeneration) && !token.IsCancellationRequested)
                    result.CoverPath = path;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            DiagnosticLog.Write("Universal Search cover failed: " + exception.GetType().Name);
        }
        finally
        {
            if (entered) UniversalSearchCoverGate.Release();
            if (!token.IsCancellationRequested && string.IsNullOrWhiteSpace(result.CoverPath))
                await Dispatcher.UIThread.InvokeAsync(result.FailCoverLoad);
        }
    }

    private static string? DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return ".webp";
        return null;
    }
}
