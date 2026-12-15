using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private Audiobook? _coverEditorBook;
    private string? _coverEditorPreviewPath;
    private string? _coverEditorDraftFile;
    private string? _coverEditorDraftName;
    private bool _isCoverEditorVisible;
    private string _coverEditorStatus = string.Empty;

    public bool IsCoverEditorVisible => _isCoverEditorVisible;
    public Audiobook? CoverEditorBook => _coverEditorBook;
    public string? CoverEditorPreviewPath => _coverEditorPreviewPath;
    public bool CoverEditorHasPreview => !string.IsNullOrWhiteSpace(_coverEditorPreviewPath);
    public bool CoverEditorHasNoPreview => !CoverEditorHasPreview;
    public string CoverEditorStatus => _coverEditorStatus;

    /// <summary>Opens the cover page. Nothing changes until Save is pressed.</summary>
    public void OpenCoverEditor(Audiobook book)
    {
        DiscardCoverDraft();
        _coverEditorBook = book;
        _coverEditorPreviewPath = book.CoverImagePath;
        _coverEditorStatus = string.Empty;
        _isCoverEditorVisible = true;
        RaiseCoverEditor();
    }

    public void CloseCoverEditor()
    {
        DiscardCoverDraft();
        _isCoverEditorVisible = false;
        _coverEditorBook = null;
        RaiseCoverEditor();
    }

    /// <summary>Keeps the picked image only as a draft, so it can still be abandoned.</summary>
    public async Task SetCoverDraftAsync(string fileName, Stream source)
    {
        try
        {
            DiscardCoverDraft();
            var extension = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(extension)) extension = ".jpg";
            var draft = Path.Combine(Path.GetTempPath(), "cover-draft-" + Guid.NewGuid().ToString("N") + extension);
            await using (var output = File.Create(draft))
                await source.CopyToAsync(output);
            _coverEditorDraftFile = draft;
            _coverEditorDraftName = fileName;
            _coverEditorPreviewPath = draft;
            _coverEditorStatus = "New cover chosen. Press Save to keep it.";
        }
        catch (Exception)
        {
            _coverEditorStatus = "Could not read that image. Choose a JPG, PNG or WebP file.";
        }
        RaiseCoverEditor();
    }

    public void RemoveCoverInEditor()
    {
        DiscardCoverDraft();
        _coverEditorPreviewPath = null;
        _coverEditorStatus = "Cover removed. Press Save to keep this change.";
        RaiseCoverEditor();
    }

    public async Task SaveCoverEditorAsync()
    {
        if (_coverEditorBook is not { } book) { CloseCoverEditor(); return; }
        try
        {
            if (_coverEditorDraftFile is { } draft && File.Exists(draft))
            {
                await using var stream = File.OpenRead(draft);
                await ImportCoverArtAsync(book.Id, _coverEditorDraftName ?? Path.GetFileName(draft), stream);
            }
            else if (string.IsNullOrWhiteSpace(_coverEditorPreviewPath) && !string.IsNullOrWhiteSpace(book.CoverImagePath))
            {
                var current = _allBooks.FirstOrDefault(x => x.Id == book.Id) ?? book;
                await _repository.UpsertAsync(current with { CoverImagePath = null, CoverImageUrl = string.Empty });
                _allBooks = await _repository.GetBooksAsync();
                ApplyFilter(_allBooks);
                if (SelectedBook?.Id == book.Id) SelectBook(book.Id);
                AudioImportStatus = "Cover removed for: " + book.Title;
            }
        }
        catch (Exception)
        {
            _coverEditorStatus = "Could not save the cover. Try again.";
            RaiseCoverEditor();
            return;
        }
        var id = book.Id;
        CloseCoverEditor();
        OpenBookDetails(id);
    }

    private void DiscardCoverDraft()
    {
        if (_coverEditorDraftFile is { } draft)
        {
            try { File.Delete(draft); } catch (IOException) { }
        }
        _coverEditorDraftFile = null;
        _coverEditorDraftName = null;
    }

    private void RaiseCoverEditor()
    {
        OnPropertyChanged(nameof(IsCoverEditorVisible));
        OnPropertyChanged(nameof(CoverEditorBook));
        OnPropertyChanged(nameof(CoverEditorPreviewPath));
        OnPropertyChanged(nameof(CoverEditorHasPreview));
        OnPropertyChanged(nameof(CoverEditorHasNoPreview));
        OnPropertyChanged(nameof(CoverEditorStatus));
    }
}
