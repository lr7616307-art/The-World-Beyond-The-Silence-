using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private const int LibriVoxBatchSize = 20;
    private readonly LibriVoxCatalogueService _librivoxCatalogue = new();
    private string _librivoxSearchText = string.Empty;
    private string _librivoxActiveQuery = string.Empty;
    private string _librivoxStatus = string.Empty;
    private string _librivoxDetailsStatus = string.Empty;
    private bool _isLibriVoxBusy;
    private bool _isLibriVoxDetailsBusy;
    private bool _isLibriVoxGridView;
    private bool _librivoxHasMore;
    private int _librivoxNextOffset;
    private int _librivoxGeneration;
    private LibriVoxBook? _selectedLibriVoxBook;

    public ObservableCollection<LibriVoxBook> LibriVoxResults { get; } = [];

    public string LibriVoxSearchText
    {
        get => _librivoxSearchText;
        set
        {
            if (_librivoxSearchText == value) return;
            _librivoxSearchText = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    public string LibriVoxStatus
    {
        get => _librivoxStatus;
        private set
        {
            if (_librivoxStatus == value) return;
            _librivoxStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLibriVoxStatus));
        }
    }

    public string LibriVoxDetailsStatus
    {
        get => _librivoxDetailsStatus;
        private set
        {
            if (_librivoxDetailsStatus == value) return;
            _librivoxDetailsStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLibriVoxDetailsStatus));
        }
    }

    public bool HasLibriVoxStatus => !string.IsNullOrWhiteSpace(LibriVoxStatus);
    public bool HasLibriVoxDetailsStatus => !string.IsNullOrWhiteSpace(LibriVoxDetailsStatus);
    public bool IsLibriVoxBusy
    {
        get => _isLibriVoxBusy;
        private set
        {
            if (_isLibriVoxBusy == value) return;
            _isLibriVoxBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanLoadMoreLibriVox));
            OnPropertyChanged(nameof(IsLibriVoxLoadingMore));
        }
    }
    public bool IsLibriVoxDetailsBusy
    {
        get => _isLibriVoxDetailsBusy;
        private set
        {
            if (_isLibriVoxDetailsBusy == value) return;
            _isLibriVoxDetailsBusy = value;
            OnPropertyChanged();
        }
    }

    public bool CanLoadMoreLibriVox => !IsLibriVoxBusy && _librivoxHasMore;
    public bool IsLibriVoxLoadingMore => IsLibriVoxBusy && LibriVoxResults.Count > 0;
    public bool IsLibriVoxGridView => _isLibriVoxGridView;
    public bool IsLibriVoxListView => !_isLibriVoxGridView;
    public Avalonia.Media.IBrush LibriVoxListButtonBackground => _isLibriVoxGridView
        ? Avalonia.Media.Brushes.Transparent
        : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(ThemeMap.Map("#7045B8")));
    public Avalonia.Media.IBrush LibriVoxGridButtonBackground => _isLibriVoxGridView
        ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(ThemeMap.Map("#7045B8")))
        : Avalonia.Media.Brushes.Transparent;
    public string LibriVoxResultsHeading => string.IsNullOrWhiteSpace(_librivoxActiveQuery) ? "Latest Audiobooks" : "Search Results";
    public string LibriVoxResultsSubtitle => $"{LibriVoxResults.Count} audiobooks loaded";

    public LibriVoxBook? SelectedLibriVoxBook
    {
        get => _selectedLibriVoxBook;
        private set
        {
            if (_selectedLibriVoxBook == value) return;
            _selectedLibriVoxBook = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedLibriVoxBook));
        }
    }
    public bool HasSelectedLibriVoxBook => SelectedLibriVoxBook is not null;

    public void SetLibriVoxGridView(bool grid)
    {
        if (_isLibriVoxGridView == grid) return;
        _isLibriVoxGridView = grid;
        OnPropertyChanged(nameof(IsLibriVoxGridView));
        OnPropertyChanged(nameof(IsLibriVoxListView));
        OnPropertyChanged(nameof(LibriVoxListButtonBackground));
        OnPropertyChanged(nameof(LibriVoxGridButtonBackground));
    }

    public Task SearchLibriVoxAsync(CancellationToken cancellationToken = default)
        => LoadLibriVoxAsync(LibriVoxSearchText, reset: true, cancellationToken);

    public Task LoadLatestLibriVoxAsync(CancellationToken cancellationToken = default)
    {
        LibriVoxSearchText = string.Empty;
        return LoadLibriVoxAsync(string.Empty, reset: true, cancellationToken);
    }

    public Task LoadMoreLibriVoxAsync(CancellationToken cancellationToken = default)
    {
        if (!CanLoadMoreLibriVox) return Task.CompletedTask;
        return LoadLibriVoxAsync(_librivoxActiveQuery, reset: false, cancellationToken);
    }

    private async Task LoadLibriVoxAsync(string query, bool reset, CancellationToken cancellationToken)
    {
        if (IsLibriVoxBusy) return;
        var generation = reset ? Interlocked.Increment(ref _librivoxGeneration) : Volatile.Read(ref _librivoxGeneration);
        if (reset)
        {
            _librivoxActiveQuery = (query ?? string.Empty).Trim();
            _librivoxNextOffset = 0;
            _librivoxHasMore = false;
            LibriVoxResults.Clear();
            LibriVoxStatus = string.Empty;
            OnPropertyChanged(nameof(LibriVoxResultsHeading));
            OnPropertyChanged(nameof(LibriVoxResultsSubtitle));
            OnPropertyChanged(nameof(CanLoadMoreLibriVox));
        }

        IsLibriVoxBusy = true;
        LibriVoxStatus = reset
            ? string.IsNullOrWhiteSpace(_librivoxActiveQuery) ? "Loading latest LibriVox releases…" : "Searching LibriVox…"
            : "Loading more audiobooks…";
        try
        {
            var page = string.IsNullOrWhiteSpace(_librivoxActiveQuery)
                ? await _librivoxCatalogue.GetLatestAsync(_librivoxNextOffset, LibriVoxBatchSize, cancellationToken)
                : await _librivoxCatalogue.SearchAsync(_librivoxActiveQuery, _librivoxNextOffset, LibriVoxBatchSize, cancellationToken);

            if (generation != Volatile.Read(ref _librivoxGeneration)) return;
            var known = LibriVoxResults.Select(book => book.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            OnUi(() =>
            {
                foreach (var result in page)
                {
                    if (!known.Add(result.Id)) continue;
                    var added = _allBooks.Any(book => book.Id == AudiobookIds.ForLibriVox(result.Id));
                    LibriVoxResults.Add(result with { IsAdded = added });
                }
            });
            _librivoxNextOffset += page.Count;
            _librivoxHasMore = page.Count >= LibriVoxBatchSize;

            LibriVoxStatus = LibriVoxResults.Count == 0
                ? "No LibriVox audiobooks were found."
                : _librivoxHasMore
                    ? string.Empty
                    : $"Showing all {LibriVoxResults.Count} available audiobook(s).";

            OnPropertyChanged(nameof(LibriVoxResultsHeading));
            OnPropertyChanged(nameof(LibriVoxResultsSubtitle));
            OnPropertyChanged(nameof(CanLoadMoreLibriVox));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException)
        {
            LibriVoxStatus = "Could not reach LibriVox. Check your internet connection and try again.";
            _librivoxHasMore = false;
        }
        catch (Exception)
        {
            LibriVoxStatus = "LibriVox returned an unexpected response. Try again later.";
            _librivoxHasMore = false;
        }
        finally
        {
            if (generation == Volatile.Read(ref _librivoxGeneration))
            {
                IsLibriVoxBusy = false;
                OnPropertyChanged(nameof(LibriVoxResultsSubtitle));
                OnPropertyChanged(nameof(CanLoadMoreLibriVox));
                OnPropertyChanged(nameof(IsLibriVoxLoadingMore));
            }
        }
    }

    public async Task OpenLibriVoxDetailsAsync(LibriVoxBook result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        SelectedLibriVoxBook = result;
        LibriVoxDetailsStatus = string.Empty;
        _libriVoxReturnPage = _libraryPage is LibraryPage.UniversalSearch or LibraryPage.LibriVox
            ? _libraryPage : LibraryPage.LibriVox;
        _libraryPage = LibraryPage.LibriVoxDetails;
        RaiseNavigationState();

        IsLibriVoxDetailsBusy = true;
        try
        {
            var details = await _librivoxCatalogue.GetBookAsync(result.Id, cancellationToken);
            SelectedLibriVoxBook = details with
            {
                IsAdded = result.IsAdded,
                CoverImageUrl = string.IsNullOrWhiteSpace(details.CoverImageUrl)
                    ? result.CoverImageUrl
                    : details.CoverImageUrl
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            LibriVoxDetailsStatus = "Some audiobook details could not be loaded. The available catalogue information is shown.";
        }
        finally
        {
            IsLibriVoxDetailsBusy = false;
        }
    }

    public Task SaveLibriVoxBookToLibraryAsync(LibriVoxBook result, CancellationToken cancellationToken = default)
        => SaveLibriVoxBookCoreAsync(result, enqueueDownload: false, cancellationToken);

    public Task AddLibriVoxBookAsync(LibriVoxBook result, CancellationToken cancellationToken = default)
        => SaveLibriVoxBookCoreAsync(result, enqueueDownload: true, cancellationToken);

    private async Task SaveLibriVoxBookCoreAsync(
        LibriVoxBook result,
        bool enqueueDownload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(result.Id) || string.IsNullOrWhiteSpace(result.Title)) return;
        var id = AudiobookIds.ForLibriVox(result.Id);
        var existing = _allBooks.FirstOrDefault(book => book.Id == id);
        var book = existing ?? new Audiobook(id, result.Title, result.AuthorsLabel, string.Empty,
            result.LengthLabel, "LibriVox")
        {
            Description = result.Description,
            Language = result.Language,
            CoverImageUrl = result.CoverImageUrl,
            SourceReferenceId = result.CatalogueUrl
        };

        try
        {
            await _repository.UpsertAsync(book, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            RefreshFreeLibraryBooks(_allBooks);

            var updated = result with { IsAdded = true };
            OnUi(() =>
            {
                for (var i = 0; i < LibriVoxResults.Count; i++)
                    if (string.Equals(LibriVoxResults[i].Id, result.Id, StringComparison.OrdinalIgnoreCase))
                        LibriVoxResults[i] = updated;
            });
            if (SelectedLibriVoxBook?.Id == result.Id)
                SelectedLibriVoxBook = updated with { Sections = SelectedLibriVoxBook.Sections };

            if (enqueueDownload)
            {
                await EnqueueSourceDownloadAsync(book, cancellationToken);
                LibriVoxDetailsStatus = $"Download queued for “{result.Title}”.";
                LibriVoxStatus = $"Added “{result.Title}” to Free Library and the download queue.";
            }
            else
            {
                LibriVoxDetailsStatus = $"“{result.Title}” was added to Free Library.";
                LibriVoxStatus = $"Added “{result.Title}” to Free Library.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            LibriVoxDetailsStatus = "Could not add this LibriVox audiobook. Please try again.";
            LibriVoxStatus = "Could not add this LibriVox audiobook. Please try again.";
        }
    }
}
