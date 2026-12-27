using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed record BookPropertyRow(string Label, string Value);

public sealed partial class MainViewModel
{
    private bool _isDetailMenuVisible;
    private bool _isPropertiesVisible;
    public bool IsDetailMenuVisible => _isDetailMenuVisible;
    public bool IsPropertiesVisible => _isPropertiesVisible;
    public ObservableCollection<BookPropertyRow> PropertyRows { get; } = new();

    public void ToggleDetailMenu()
    {
        _isDetailMenuVisible = !_isDetailMenuVisible;
        OnPropertyChanged(nameof(IsDetailMenuVisible));
    }

    public void CloseDetailMenu()
    {
        if (!_isDetailMenuVisible) return;
        _isDetailMenuVisible = false;
        OnPropertyChanged(nameof(IsDetailMenuVisible));
    }

    public void CloseProperties()
    {
        _isPropertiesVisible = false;
        OnPropertyChanged(nameof(IsPropertiesVisible));
    }

    public void ShareDetailBook()
    {
        CloseDetailMenu();
        if (_detailBook is not { } book) return;
        var text = string.IsNullOrWhiteSpace(book.Author) ? book.Title : $"{book.Title}\nby {book.Author}";
        if (!string.IsNullOrWhiteSpace(book.Narrator)) text += $"\nNarrated by {book.Narrator}";
        if (!string.IsNullOrWhiteSpace(book.Length)) text += $"\nLength: {book.Length}";
        try
        {
            if (PlatformActions.ShareText is null) { AudioImportStatus = "Sharing is not available here."; return; }
            PlatformActions.ShareText(book.Title, text);
        }
        catch (Exception) { AudioImportStatus = "Could not open the share sheet."; }
    }

    public void OpenDetailFileLocation()
    {
        CloseDetailMenu();
        if (_detailBook is not { } book || string.IsNullOrWhiteSpace(book.AudioFilePath))
        {
            AudioImportStatus = "This audiobook has no file on your phone.";
            return;
        }
        var shown = AudioPath.IsReference(book.AudioFilePath)
            ? (AudioPath.ReferenceNameResolver?.Invoke(book.AudioFilePath) ?? book.AudioFilePath)
            : book.AudioFilePath;
        bool opened;
        try { opened = PlatformActions.OpenFileLocation?.Invoke(book.AudioFilePath) ?? false; }
        catch (Exception) { opened = false; }
        if (!opened) AudioImportStatus = "Could not open the folder. File: " + shown;
    }

    public void DeleteDetailBook()
    {
        CloseDetailMenu();
        if (_detailBook is { } book) RequestRemoveBook(book.Id);
    }

    public void ShowDetailProperties()
    {
        CloseDetailMenu();
        if (_detailBook is not { } book) return;
        PropertyRows.Clear();
        void Row(string label, string? value) { if (!string.IsNullOrWhiteSpace(value)) PropertyRows.Add(new BookPropertyRow(label, value)); }

        var path = book.AudioFilePath;
        var name = string.IsNullOrWhiteSpace(path) ? null
            : AudioPath.IsReference(path) ? AudioPath.ReferenceNameResolver?.Invoke(path) : System.IO.Path.GetFileName(path);
        var ext = string.IsNullOrWhiteSpace(name) ? null : System.IO.Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
        Row("Title", book.Title);
        Row("File name", name);
        Row("File type", string.IsNullOrWhiteSpace(ext) ? null : ext + " audio");
        Row("Size", DetailFileSizeLabel);
        Row("Duration", string.IsNullOrWhiteSpace(book.Length) ? null : book.Length);
        Row("Chapters", book.Chapters.Count > 0 ? book.Chapters.Count.ToString() : "None found in the file");
        Row("Tracks", book.Tracks.Count > 1 ? book.Tracks.Count.ToString() : "1 file");
        Row("Location", path is null ? null : (AudioPath.IsReference(path) ? "Original location (not copied): " + path : path));
        _isPropertiesVisible = true;
        OnPropertyChanged(nameof(IsPropertiesVisible));
    }

    public async Task RemoveDetailCoverAsync()
    {
        if (_detailBook is not { } book) return;
        try
        {
            var current = _allBooks.FirstOrDefault(x => x.Id == book.Id) ?? book;
            await _repository.UpsertAsync(current with { CoverImagePath = null, CoverImageUrl = string.Empty });
            _allBooks = await _repository.GetBooksAsync();
            ApplyFilter(_allBooks);
            _detailBook = _allBooks.FirstOrDefault(x => x.Id == book.Id);
            OnPropertyChanged(nameof(DetailBook));
            AudioImportStatus = "Cover removed.";
        }
        catch (Exception) { AudioImportStatus = "Could not remove the cover."; }
    }

    public ObservableCollection<BookPropertyRow> EditTrackRows { get; } = new();

    public void RefreshEditTracks()
    {
        EditTrackRows.Clear();
        if (_detailBook is not { } book) return;
        if (book.Tracks.Count > 0)
            foreach (var t in book.Tracks)
                EditTrackRows.Add(new BookPropertyRow(string.IsNullOrWhiteSpace(t.Title) ? System.IO.Path.GetFileNameWithoutExtension(t.Path) : t.Title, ".../" + System.IO.Path.GetFileName(t.Path)));
        else if (!string.IsNullOrWhiteSpace(book.AudioFilePath))
            EditTrackRows.Add(new BookPropertyRow(book.Title, ".../" + (AudioPath.IsReference(book.AudioFilePath) ? AudioPath.ReferenceNameResolver?.Invoke(book.AudioFilePath) ?? "audio" : System.IO.Path.GetFileName(book.AudioFilePath))));
    }
    public string EditTracksHeader => $"Tracks ({Math.Max(EditTrackRows.Count, 0)})";
}
