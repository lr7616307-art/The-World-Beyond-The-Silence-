using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private string _freeLibrarySearchText = string.Empty;

    /// <summary>Telegram and Audiobook Bay imports presented as one user-facing library.</summary>
    public ObservableCollection<Audiobook> FreeLibraryBooks { get; } = [];

    public bool HasNoFreeLibraryBooks => FreeLibraryBooks.Count == 0;

    public string FreeLibraryEmptyMessage => string.IsNullOrWhiteSpace(_freeLibrarySearchText)
        ? "Your Free Library is empty. Import from Telegram or discover free audiobooks online."
        : "No free-library audiobooks match your search.";

    private void RefreshFreeLibraryBooks(IReadOnlyList<Audiobook> source)
    {
        var query = _freeLibrarySearchText.Trim();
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
                OnPropertyChanged(nameof(HasNoFreeLibraryBooks));
            }
            // The empty-state message also depends on the search text, even when the result set is unchanged.
            OnPropertyChanged(nameof(FreeLibraryEmptyMessage));
        });
    }
}
