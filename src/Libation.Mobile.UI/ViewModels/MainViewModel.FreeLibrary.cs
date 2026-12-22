using System.Collections.ObjectModel;
using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private string _freeLibrarySearchText = string.Empty;
    private CancellationTokenSource? _freeLibrarySearchDebounceCancellation;

    /// <summary>Telegram and Audiobook Bay imports presented as one user-facing library.</summary>
    public ObservableCollection<Audiobook> FreeLibraryBooks { get; } = [];
    public ObservableCollection<Audiobook> VisibleFreeLibraryBooks { get; } = new RangeObservableCollection<Audiobook>();
    private const int FreeLibraryPageSize = 30;
    private const int FreeLibraryPageIncrement = 24;
    private int _freeLibraryShown = FreeLibraryPageSize;
    private string _lastFreeLibraryQuery = string.Empty;

    public bool HasMoreFreeLibraryBooks => FreeLibraryBooks.Count > VisibleFreeLibraryBooks.Count;
    public string ShowMoreFreeLibraryLabel => $"Show more ({Math.Max(0, FreeLibraryBooks.Count - VisibleFreeLibraryBooks.Count)} left)";
    public bool HasNoFreeLibraryBooks => FreeLibraryBooks.Count == 0;

    public void LoadMoreFreeLibraryBooks()
    {
        var start = VisibleFreeLibraryBooks.Count;
        if (start >= FreeLibraryBooks.Count) return;
        var next = FreeLibraryBooks.Skip(start).Take(FreeLibraryPageIncrement).ToArray();
        _freeLibraryShown += next.Length;
        if (VisibleFreeLibraryBooks is RangeObservableCollection<Audiobook> batched) batched.AddRange(next);
        else foreach (var book in next) VisibleFreeLibraryBooks.Add(book);
        OnPropertyChanged(nameof(HasMoreFreeLibraryBooks));
        OnPropertyChanged(nameof(ShowMoreFreeLibraryLabel));
    }

    public string FreeLibraryEmptyMessage => string.IsNullOrWhiteSpace(_freeLibrarySearchText)
        ? "Your Free Library is empty. Import from Telegram or discover free audiobooks online."
        : "No free-library audiobooks match your search.";

    private async Task ApplyDebouncedFreeLibrarySearchAsync(string query)
    {
        var owner = new CancellationTokenSource();
        var token = owner.Token;
        var previous = Interlocked.Exchange(ref _freeLibrarySearchDebounceCancellation, owner);
        previous?.Cancel();
        previous?.Dispose();

        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(160), token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested
                    || !string.Equals(query, _freeLibrarySearchText, StringComparison.Ordinal)) return;
                Interlocked.CompareExchange(ref _freeLibrarySearchDebounceCancellation, null, owner);
                RefreshFreeLibraryBooks(_allBooks);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("debounced Free Library search failed: " + ex.GetType().Name);
        }
        finally
        {
            Interlocked.CompareExchange(ref _freeLibrarySearchDebounceCancellation, null, owner);
            owner.Dispose();
        }
    }

    private void RefreshFreeLibraryBooks(IReadOnlyList<Audiobook> source)
    {
        var query = _freeLibrarySearchText.Trim();
        if (!string.Equals(_lastFreeLibraryQuery, query, StringComparison.Ordinal))
        {
            _lastFreeLibraryQuery = query;
            _freeLibraryShown = FreeLibraryPageSize;
        }
        var wanted = source
            .Where(book => book.Source is AudiobookSource.Telegram or AudiobookSource.Torrent or AudiobookSource.LibriVox or AudiobookSource.ArchiveOrg)
            .Where(book => query.Length == 0
                || book.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || book.Author.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(book => book.Id)
            .ToArray();

        OnUi(() =>
        {
            ReplaceCollection(FreeLibraryBooks, wanted);

            var visible = wanted.Take(_freeLibraryShown).ToArray();
            ReplaceCollection(VisibleFreeLibraryBooks, visible);

            OnPropertyChanged(nameof(HasNoFreeLibraryBooks));
            OnPropertyChanged(nameof(HasMoreFreeLibraryBooks));
            OnPropertyChanged(nameof(ShowMoreFreeLibraryLabel));
            OnPropertyChanged(nameof(FreeLibraryEmptyMessage));
        });
    }
}
