using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private readonly HashSet<string> _notFoundBookIds = new();
    private bool _isScanningFile;

    public bool MenuAudioMissing => IsAudioMissing(_menuBook);
    public bool MenuAudioPresent => !MenuAudioMissing;
    public bool IsScanningFile { get => _isScanningFile; private set { _isScanningFile = value; OnPropertyChanged(nameof(IsScanningFile)); OnPropertyChanged(nameof(DetailFileNotFound)); } }
    /// <summary>Shown on the Details page after a scan found nothing.</summary>
    public bool DetailFileNotFound => _detailBook is not null && _notFoundBookIds.Contains(_detailBook.Id) && IsAudioMissing(_detailBook);

    private static bool IsAudioMissing(Audiobook? b)
    {
        if (b is null || b.IsProviderCatalogueEntry && string.IsNullOrWhiteSpace(b.AudioFilePath)) return false;
        if (b.Tracks.Count > 0) return b.Tracks.Any(t => !AudioPath.CanRead(t.Path));
        return !string.IsNullOrWhiteSpace(b.AudioFilePath) && !AudioPath.CanRead(b.AudioFilePath);
    }

    private static string GuessName(string path)
    {
        string name;
        try { name = AudioPath.FileName(path, string.Empty); } catch (Exception) { name = string.Empty; }
        if (!string.IsNullOrWhiteSpace(name)) return name;
        if (!AudioPath.IsReference(path)) return Path.GetFileName(path);
        var decoded = Uri.UnescapeDataString(path);
        var cut = decoded.LastIndexOfAny(new[] { '/', ':' });
        return cut >= 0 ? decoded[(cut + 1)..] : decoded;
    }

    /// <summary>Looks through the device for the missing audio file and reconnects the book to it.</summary>
    public async Task ScanMissingFileAsync(string audiobookId)
    {
        var book = _allBooks.FirstOrDefault(b => b.Id == audiobookId);
        if (book is null || IsScanningFile || !IsAudioMissing(book)) return;
        var find = PlatformActions.FindAudioFiles;
        if (find is null) { AudioImportStatus = "Scanning files is not available here."; return; }
        if (PlatformActions.EnsureStorageAccess?.Invoke() == false)
        {
            AudioImportStatus = "Allow access to audio files, then tap Scan again.";
            return;
        }
        IsScanningFile = true;
        AudioImportStatus = "Scanning for " + book.Title + "…";
        try
        {
            var missingPaths = book.Tracks.Count > 0
                ? book.Tracks.Where(t => !AudioPath.CanRead(t.Path)).Select(t => t.Path).ToList()
                : new List<string> { book.AudioFilePath! };
            var replacements = new Dictionary<string, string>();
            foreach (var old in missingPaths)
            {
                var name = GuessName(old);
                var names = new List<string>();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                if (book.Tracks.Count == 0 && !string.IsNullOrWhiteSpace(book.Title))
                {
                    var ext = string.IsNullOrEmpty(Path.GetExtension(name)) ? ".m4b" : Path.GetExtension(name);
                    names.Add(book.Title + ext);
                    names.Add(book.Title + ".mp3"); names.Add(book.Title + ".m4b"); names.Add(book.Title + ".m4a");
                }
                var size = book.Tracks.Count == 0 ? book.FileSizeBytes : 0;
                var hits = await find(names, size, CancellationToken.None);
                string? chosen = null;
                foreach (var hit in hits)
                {
                    try { AudioPath.ReferencePersister?.Invoke(hit); } catch (Exception) { }
                    if (AudioPath.CanRead(hit)) { chosen = hit; break; }
                }
                if (chosen is null) { replacements.Clear(); break; }
                replacements[old] = chosen;
            }
            if (replacements.Count == 0 || replacements.Count != missingPaths.Count)
            {
                _notFoundBookIds.Add(book.Id);
                AudioImportStatus = "Audiobook not found on this device.";
            }
            else
            {
                var updated = book;
                if (book.Tracks.Count > 0)
                {
                    var tracks = book.Tracks.Select(t => replacements.TryGetValue(t.Path, out var n) ? t with { Path = n } : t).ToList();
                    updated = book with { Tracks = tracks, AudioFilePath = tracks[0].Path };
                }
                else updated = book with { AudioFilePath = replacements[book.AudioFilePath!] };
                await _repository.UpsertAsync(updated);
                _notFoundBookIds.Remove(book.Id);
                _allBooks = await _repository.GetBooksAsync();
                ApplyFilter(_allBooks);
                var fresh = _allBooks.FirstOrDefault(b => b.Id == book.Id);
                if (fresh is not null)
                {
                    if (_detailBook?.Id == book.Id) _detailBook = fresh;
                    if (_selectedBook?.Id == book.Id) _selectedBook = fresh;
                    if (_nowPlayingBook?.Id == book.Id) _nowPlayingBook = fresh;
                    if (_menuBook?.Id == book.Id) _menuBook = fresh;
                    DiagnosticLog.Write($"scan: relinked {book.Title} -> {fresh.AudioFilePath} readable={fresh.IsAudioFileAvailable}");
                }
                AudioImportStatus = "Found it. " + book.Title + " can play again.";
            }
        }
        catch (Exception) { AudioImportStatus = "Scan could not finish. Try again."; }
        finally
        {
            IsScanningFile = false;
            OnPropertyChanged(nameof(DetailBook)); OnPropertyChanged(nameof(DetailFileNotFound));
            OnPropertyChanged(nameof(DetailAudioFileMissing)); OnPropertyChanged(nameof(DetailCanPlay));
            OnPropertyChanged(nameof(MenuAudioMissing)); OnPropertyChanged(nameof(MenuAudioPresent));
            OnPropertyChanged(nameof(SelectedBook)); OnPropertyChanged(nameof(MenuBook));
        }
    }
}
