using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly LibriVoxCatalogueService LibriVoxCatalogue = new();
    private string _librivoxSearchText = string.Empty;
    private string _librivoxStatus = string.Empty;
    private bool _isLibriVoxBusy;

    public ObservableCollection<LibriVoxBook> LibriVoxResults { get; } = [];
    public string LibriVoxSearchText
    {
        get => _librivoxSearchText;
        set { if (_librivoxSearchText == value) return; _librivoxSearchText = value ?? string.Empty; OnPropertyChanged(); }
    }
    public string LibriVoxStatus
    {
        get => _librivoxStatus;
        private set { if (_librivoxStatus == value) return; _librivoxStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasLibriVoxStatus)); }
    }
    public bool HasLibriVoxStatus => !string.IsNullOrWhiteSpace(LibriVoxStatus);
    public bool IsLibriVoxBusy
    {
        get => _isLibriVoxBusy;
        private set { if (_isLibriVoxBusy == value) return; _isLibriVoxBusy = value; OnPropertyChanged(); }
    }

    public Task SearchLibriVoxAsync(CancellationToken cancellationToken = default)
        => LoadLibriVoxAsync(LibriVoxSearchText, cancellationToken);

    public Task LoadLatestLibriVoxAsync(CancellationToken cancellationToken = default)
        => LoadLibriVoxAsync(string.Empty, cancellationToken);

    private async Task LoadLibriVoxAsync(string query, CancellationToken cancellationToken)
    {
        if (IsLibriVoxBusy) return;
        IsLibriVoxBusy = true;
        LibriVoxStatus = string.IsNullOrWhiteSpace(query) ? "Loading latest LibriVox releases…" : "Searching LibriVox…";
        try
        {
            var results = string.IsNullOrWhiteSpace(query)
                ? await LibriVoxCatalogue.GetLatestAsync(cancellationToken: cancellationToken)
                : await LibriVoxCatalogue.SearchAsync(query.Trim(), cancellationToken: cancellationToken);
            OnUi(() =>
            {
                LibriVoxResults.Clear();
                foreach (var result in results) LibriVoxResults.Add(result);
            });
            LibriVoxStatus = results.Count == 0 ? "No LibriVox audiobooks were found."
                : $"{results.Count} LibriVox audiobooks loaded. Select Add to save one to Free Library and queue its chapters.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException) { LibriVoxStatus = "Could not reach LibriVox. Check your internet connection and try again."; }
        catch (Exception) { LibriVoxStatus = "LibriVox returned an unexpected response. Try again later."; }
        finally { IsLibriVoxBusy = false; }
    }

    public async Task AddLibriVoxBookAsync(LibriVoxBook result, CancellationToken cancellationToken = default)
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
            await EnqueueSourceDownloadAsync(book, cancellationToken);
            LibriVoxStatus = $"Added “{result.Title}” to Free Library and the download queue.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { LibriVoxStatus = "Could not add this LibriVox audiobook. Please try again."; }
    }
}
