using System.Collections.ObjectModel;
using Avalonia.Threading;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<PlaybackHistoryEntry> PlaybackHistoryEntries { get; } = [];
    public bool HasPlaybackHistory => PlaybackHistoryEntries.Count > 0;
    public bool HasNoPlaybackHistory => !HasPlaybackHistory;

    public void RefreshPlaybackHistory()
    {
        var entries = PlaybackHistoryStore.GetAll()
            .Where(entry => _allBooks.Any(book => book.Id == entry.AudiobookId))
            .Take(30)
            .ToArray();
        PlaybackHistoryEntries.Clear();
        foreach (var entry in entries) PlaybackHistoryEntries.Add(entry);
        OnPropertyChanged(nameof(HasPlaybackHistory));
        OnPropertyChanged(nameof(HasNoPlaybackHistory));
    }

    public async Task RecordPlaybackHistoryAsync(
        string audiobookId, long positionMilliseconds, long durationMilliseconds,
        bool completed = false, CancellationToken cancellationToken = default)
    {
        var book = _allBooks.FirstOrDefault(item => item.Id == audiobookId);
        if (book is null) return;
        var chapters = AudiobookChapterService.Normalize(book.Chapters, durationMilliseconds);
        var chapterIndex = AudiobookChapterService.FindCurrentChapterIndex(chapters, Math.Max(0, positionMilliseconds));
        var chapterTitle = chapterIndex >= 0 ? chapters[chapterIndex].Title : null;

        try
        {
            await Task.Run(() => PlaybackHistoryStore.Record(
                audiobookId, book.Title, chapterTitle, positionMilliseconds,
                durationMilliseconds, completed), cancellationToken);
            RefreshPlaybackHistory();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("playback history save failed: " + ex.GetType().Name);
        }
    }

    public async Task RemovePlaybackHistoryEntryAsync(string entryId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(() => PlaybackHistoryStore.Remove(entryId), cancellationToken);
        RefreshPlaybackHistory();
    }

    public async Task ClearPlaybackHistoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(PlaybackHistoryStore.Clear, cancellationToken);
        RefreshPlaybackHistory();
    }
}
