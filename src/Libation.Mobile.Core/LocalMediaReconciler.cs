namespace Libation.Mobile.Core;

public sealed record ReconcileResult(int Linked, int NeedsReview);

/// <summary>
/// Lets a Telegram or torrent card use audio that is already on the device (an import, or another source's copy)
/// instead of downloading it again. Only clear matches are linked; ambiguous ones are flagged "Needs review".
/// The same files may back several cards, so nothing here moves or copies audio.
/// </summary>
public sealed class LocalMediaReconciler(
    ILibraryRepository library,
    Func<CancellationToken, Task<IReadOnlyDictionary<string, SourceFileSet>>>? fileSets = null)
{
    public const string ReviewNote = "Several books on this device look like this one: ";

    /// <param name="only">Restrict to these sources (a tab's own Sync); null means Telegram and torrent cards.</param>
    public async Task<ReconcileResult> RunAsync(CancellationToken cancellationToken = default, IReadOnlyCollection<AudiobookSource>? only = null)
    {
        var books = await library.GetBooksAsync(cancellationToken);
        var withAudio = books.Where(HasAudio).ToList();
        if (withAudio.Count == 0) return new ReconcileResult(0, 0);
        // Only audio the user imported, or a copy made by an earlier link, can be offered to a card.
        var locals = withAudio.Where(b => b.Source == AudiobookSource.Local).ToList();
        if (locals.Count == 0) return new ReconcileResult(0, 0);

        IReadOnlyDictionary<string, SourceFileSet> sets = new Dictionary<string, SourceFileSet>();
        if (fileSets is not null)
        {
            try { sets = await fileSets(cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* matching just falls back to metadata */ }
        }

        int linked = 0, review = 0;
        foreach (var card in books.Where(b => (only is null ? b.Source is AudiobookSource.Telegram or AudiobookSource.Torrent : only.Contains(b.Source))
                     && b.Source is AudiobookSource.Telegram or AudiobookSource.Torrent
                     && !HasAudio(b) && b.Status != TelegramCatalogueBuilder.ReviewStatus))
        {
            cancellationToken.ThrowIfCancellationRequested();
            sets.TryGetValue(card.Id, out var set);
            var match = BookMatcher.Find(card, locals, set);
            switch (match.Kind)
            {
                case BookMatchKind.ExactId or BookMatchKind.SameFiles or BookMatchKind.Metadata when match.Book is { } source:
                    await library.UpsertAsync(Link(card, source), cancellationToken);
                    linked++;
                    break;
                case BookMatchKind.Ambiguous:
                    await library.UpsertAsync(card with
                    {
                        Status = TelegramCatalogueBuilder.ReviewStatus,
                        Description = (ReviewNote + string.Join("; ", match.Candidates.Select(c => c.Title).Distinct().Take(3))
                            + ".\n\n" + card.Description).Trim()
                    }, cancellationToken);
                    review++;
                    break;
            }
        }
        return new ReconcileResult(linked, review);
    }

    private static bool HasAudio(Audiobook book) => !string.IsNullOrWhiteSpace(book.AudioFilePath);

    private static Audiobook Link(Audiobook card, Audiobook local) => card with
    {
        AudioFilePath = local.AudioFilePath,
        Tracks = local.Tracks,
        DownloadedUtcTicks = local.DownloadedUtcTicks,
        FileSizeBytes = local.FileSizeBytes,
        Chapters = card.Chapters.Count > 0 ? card.Chapters : local.Chapters,
        CoverImagePath = card.CoverImagePath ?? local.CoverImagePath,
        Length = string.IsNullOrWhiteSpace(card.Length) ? local.Length : card.Length,
        Author = string.IsNullOrWhiteSpace(card.Author) ? local.Author : card.Author,
        Narrator = string.IsNullOrWhiteSpace(card.Narrator) ? local.Narrator : card.Narrator,
        Status = "Downloaded"
    };
}
