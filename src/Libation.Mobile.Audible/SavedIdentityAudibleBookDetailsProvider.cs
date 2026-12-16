using AudibleApi;
using AudibleApi.Common;
using Libation.Mobile.Core;

namespace Libation.Mobile.Audible;

/// <summary>
/// Reads Audible chapter markers and nominal audio size for one title using the
/// content-metadata endpoint. It does not request a licence or retrieve audio.
/// </summary>
public sealed class SavedIdentityAudibleBookDetailsProvider : IAudiobookDetailsProvider
{
    private readonly AudibleIdentitySnapshotStore _snapshotStore;

    public SavedIdentityAudibleBookDetailsProvider(AudibleIdentitySnapshotStore snapshotStore)
    {
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
    }

    public async Task<ProviderAudiobookDetails?> GetDetailsAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        cancellationToken.ThrowIfCancellationRequested();

        var api = await new AudibleApiSessionFactory(_snapshotStore)
            .CreateFromSavedIdentityAsync(cancellationToken)
            .ConfigureAwait(false);
        if (api is null)
            throw new InvalidOperationException("No saved Audible identity is available.");

        // This GET endpoint returns chapter_info and content_reference only.
        // No download licence is needed for chapter markers or content size.
        var metadata = await api.GetContentMetadataAsync(providerId, ChapterTitlesType.Tree)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (metadata is null)
            return null;

        var chapters = new List<AudiobookChapter>();
        if (metadata.ChapterInfo?.Chapters is { } roots)
        {
            foreach (var chapter in roots)
                AppendChapter(chapter, chapters, new HashSet<long>());
        }

        return new ProviderAudiobookDetails(
            AudiobookChapterService.Normalize(chapters),
            Math.Max(0, metadata.ContentReference?.ContentSizeInBytes ?? 0),
            Math.Max(0, metadata.ChapterInfo?.RuntimeLengthMs ?? 0));
    }

    // Parts (sections) are kept as headings; a chapter that shares a start time with its part
    // is nudged by a millisecond so neither is dropped when markers are de-duplicated.
    private static void AppendChapter(Chapter chapter, ICollection<AudiobookChapter> destination, HashSet<long> usedStarts)
    {
        var hasChildren = chapter.Chapters is { Length: > 0 };
        if (!string.IsNullOrWhiteSpace(chapter.Title))
        {
            var start = chapter.StartOffsetMs > 0
                ? chapter.StartOffsetMs
                : Math.Max(0, chapter.StartOffsetSec) * 1000;
            while (!usedStarts.Add(start)) start++;
            destination.Add(new AudiobookChapter(chapter.Title.Trim(), start) { IsSection = hasChildren });
        }
        if (hasChildren)
            foreach (var child in chapter.Chapters!)
                AppendChapter(child, destination, usedStarts);
    }
}
