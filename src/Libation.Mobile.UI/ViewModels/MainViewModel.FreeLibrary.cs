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
        ? "Your Free Library is empty. Import from Telegram or find free audiobooks online."
        : "No free-library audiobooks match your search.";

    private void RefreshFreeLibraryBooks(IReadOnlyList<Audiobook> source)
    {
        var query = _freeLibrarySearchText.Trim();
        var wanted = source
            .Where(book => book.Source is AudiobookSource.Telegram or AudiobookSource.Torrent or AudiobookSource.LibriVox)
            .Where(book => query.Length == 0
                || book.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || book.Author.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(book => book.Title, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(book => book.Id)
            .ToArray();

        OnUi(() =>
        {
            if (FreeLibraryBooks.Count == wanted.Length
                && FreeLibraryBooks.Select((book, index) => book == wanted[index]).All(same => same))
                return;

            FreeLibraryBooks.Clear();
            foreach (var book in wanted) FreeLibraryBooks.Add(book);
            OnPropertyChanged(nameof(HasNoFreeLibraryBooks));
            OnPropertyChanged(nameof(FreeLibraryEmptyMessage));
        });
    }
}
