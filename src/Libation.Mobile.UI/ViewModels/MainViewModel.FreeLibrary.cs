using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private string _freeLibrarySearchText = string.Empty;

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
            var same = FreeLibraryBooks.Count == wanted.Length
                && FreeLibraryBooks.Select((book, index) => book == wanted[index]).All(equal => equal);
            if (!same)
            {
                FreeLibraryBooks.Clear();
                foreach (var book in wanted) FreeLibraryBooks.Add(book);
            }

            var visible = wanted.Take(_freeLibraryShown).ToArray();
            var visibleSame = VisibleFreeLibraryBooks.Count == visible.Length
                && VisibleFreeLibraryBooks.Select((book, index) => book == visible[index]).All(equal => equal);
            if (!visibleSame && VisibleFreeLibraryBooks is RangeObservableCollection<Audiobook> batched)
                batched.ReplaceAll(visible);
            else if (!visibleSame)
            {
                VisibleFreeLibraryBooks.Clear();
                foreach (var book in visible) VisibleFreeLibraryBooks.Add(book);
            }

            OnPropertyChanged(nameof(HasNoFreeLibraryBooks));
            OnPropertyChanged(nameof(HasMoreFreeLibraryBooks));
            OnPropertyChanged(nameof(ShowMoreFreeLibraryLabel));
            OnPropertyChanged(nameof(FreeLibraryEmptyMessage));
        });
    }
}
