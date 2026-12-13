using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private bool _isImportingChapters;
    private string _chapterImportStatus = string.Empty;

    public bool IsImportingChapters { get => _isImportingChapters; private set { if (_isImportingChapters == value) return; _isImportingChapters = value; OnPropertyChanged(); OnPropertyChanged(nameof(DetailCanImportChapters)); OnPropertyChanged(nameof(DetailCanScanChapters)); } }
    public string ChapterImportStatus { get => _chapterImportStatus; private set { _chapterImportStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasChapterImportStatus)); } }
    public bool HasChapterImportStatus => _chapterImportStatus.Length > 0;

    /// <summary>A local (non-Audible-catalogue) audiobook that plays from a file but has no chapters yet.</summary>
    public bool DetailCanImportChapters => !_isImportingChapters && _detailBook is { } b
        && !b.IsProviderCatalogueEntry && HasOnlyFileChapters(b) && !string.IsNullOrWhiteSpace(b.AudioFilePath);

    /// <summary>No chapters, or only one "chapter" per audio file (what a multi-file import produces).</summary>
    private static bool HasOnlyFileChapters(Audiobook b) => b.Chapters.Count == 0 || (b.Tracks.Count > 1 && b.Chapters.Count <= b.Tracks.Count);

    public bool DetailCanScanChapters => !_isImportingChapters && DetailCanImportChapters;

    /// <summary>Reads the chapter markers written inside the audio files themselves (each file's markers follow the files before it).</summary>
    public async Task ScanChaptersFromFilesAsync(CancellationToken cancellationToken = default)
    {
        if (_detailBook is not { } book || _audiobookFileImportService is null || !DetailCanImportChapters) return;
        IsImportingChapters = true;
        ChapterImportStatus = "Scanning the audio files for chapters…";
        try
        {
            var refs = book.Tracks.Count > 0
                ? book.Tracks.Select(t => (t.Path, t.SafeDuration)).ToList()
                : [(book.AudioFilePath!, book.DurationMilliseconds)];
            var found = new List<AudiobookChapter>();
            long offset = 0;
            foreach (var (path, duration) in refs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var stream = AudioPath.OpenRead(path);
                var result = await _audiobookFileImportService.ImportReferenceAsync("scan-" + book.Id, Path.GetFileName(path), path, stream, cancellationToken);
                foreach (var c in result.Chapters) found.Add(new AudiobookChapter(c.Title, c.StartPositionMilliseconds + offset));
                offset += duration > 0 ? duration : result.DurationMilliseconds;
            }
            if (found.Count <= Math.Max(1, book.Tracks.Count))
            {
                ChapterImportStatus = "No chapter markers are stored inside these files. Try “Import chapters from Audible”.";
                return;
            }
            var updated = book with { Chapters = found.OrderBy(c => c.StartPositionMilliseconds).ToList() };
            await _repository.UpsertAsync(updated, cancellationToken);
            _allBooks = await _repository.GetBooksAsync(cancellationToken);
            ApplyFilter(_allBooks);
            _detailBook = _allBooks.FirstOrDefault(x => x.Id == book.Id) ?? updated;
            RaiseDetailBookChanged();
            OnPropertyChanged(nameof(DetailCanImportChapters));
            ChapterImportStatus = $"Found {found.Count} chapters inside the files.";
        }
        catch (OperationCanceledException) { ChapterImportStatus = "Chapter scan was cancelled."; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Chapter scan failed: " + ex.GetType().Name + ": " + ex.Message);
            ChapterImportStatus = "Could not read the files for chapters.";
        }
        finally { IsImportingChapters = false; }
    }

    /// <summary>
    /// Finds the same title on Audible and applies its chapters, but only when both lengths agree within two minutes.
    /// </summary>
    public async Task ImportChaptersForDetailBookAsync(CancellationToken cancellationToken = default)
    {
        if (_detailBook is not { } book || !DetailCanImportChapters) return;
        if (_audiobookDetailsProvider is null) { ChapterImportStatus = "Sign in to Audible in Account first; chapters come from Audible."; return; }
        IsImportingChapters = true;
        ChapterImportStatus = "Looking for this audiobook on Audible…";
        try
        {
            var local = ChapterImportRules.LocalDurationMs(book);
            var market = AudibleCatalogLookup.GetMarketIndex(AudibleMarketplaceProvider?.Invoke() ?? "in");
            var query = string.Join(' ', new[] { book.Title, book.Author }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var page = await new AudibleCatalogLookup(ScanHttp).SearchPageAsync(query, 0, market, cancellationToken);
            var candidates = page.Results
                .Where(r => !r.IsPodcast)
                .Select(r => (Result: r, Score: AudibleCatalogLookup.TitleScore(book.Title, r.Title)))
                .Where(x => x.Score >= 0.85)
                .OrderByDescending(x => x.Score)
                .Take(5)
                .ToList();
            if (candidates.Count == 0) { ChapterImportStatus = "Not imported: no matching title was found on Audible."; return; }

            ChapterImportDecision? lastRefusal = null;
            foreach (var (result, _) in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProviderAudiobookDetails? details;
                try { details = await _audiobookDetailsProvider.GetDetailsAsync(result.Asin, cancellationToken); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { DiagnosticLog.Write("Chapter lookup failed: " + ex.GetType().Name); continue; }
                if (details is null) continue;
                var decision = ChapterImportRules.Evaluate(details.Chapters, details.RuntimeLengthMilliseconds, local);
                if (!decision.Allowed) { lastRefusal = decision; continue; }

                var updated = book with { Chapters = decision.Chapters };
                await _repository.UpsertAsync(updated, cancellationToken);
                _allBooks = await _repository.GetBooksAsync(cancellationToken);
                ApplyFilter(_allBooks);
                _detailBook = _allBooks.FirstOrDefault(x => x.Id == book.Id) ?? updated;
                RaiseDetailBookChanged();
                OnPropertyChanged(nameof(DetailCanImportChapters));
                ChapterImportStatus = decision.Message;
                return;
            }
            ChapterImportStatus = lastRefusal?.Message ?? "Not imported: Audible has no chapter list for this title.";
        }
        catch (OperationCanceledException) { ChapterImportStatus = "Chapter import was cancelled."; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Chapter import failed: " + ex.GetType().Name + ": " + ex.Message);
            ChapterImportStatus = "Chapter import failed. Check your connection and Audible sign-in, then try again.";
        }
        finally { IsImportingChapters = false; }
    }
}
