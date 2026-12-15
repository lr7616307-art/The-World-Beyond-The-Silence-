using System.Globalization;
using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>
/// One saved listening moment. Positions are kept in the player's own coordinates:
/// the overall audiobook position, plus the track (for multi-file books) and chapter-relative offsets.
/// </summary>
public sealed record ChapterNote(
    string Id,
    string AudiobookId,
    string Title,
    long AbsolutePositionMs,
    string? ChapterId,
    string? ChapterTitle,
    string? TrackId,
    int? TrackIndex,
    long ChapterPositionMs,
    long TrackPositionMs,
    long CreatedAtUtcTicks,
    long SortPosition,
    int SchemaVersion = 1);

/// <summary>Where a position falls: chapter and track information for one playback snapshot.</summary>
public sealed record NoteLocation(
    string? ChapterId, string? ChapterTitle, long ChapterPositionMs,
    string? TrackId, int? TrackIndex, long TrackPositionMs);

public static class ChapterNoteLocator
{
    public const string NoChapterLabel = "Chapter information unavailable";

    /// <summary>Works out chapter and track information from one book position. Missing metadata is allowed.</summary>
    public static NoteLocation Locate(
        long absolutePositionMs,
        IReadOnlyList<long>? chapterStarts,
        IReadOnlyList<string>? chapterTitles,
        IReadOnlyList<string>? trackPaths,
        IReadOnlyList<long>? trackDurations)
    {
        var position = Math.Max(0, absolutePositionMs);
        string? chapterId = null, chapterTitle = null, trackId = null;
        long chapterPosition = position, trackPosition = position;
        int? trackIndex = null;

        if (chapterStarts is { Count: > 0 })
        {
            var index = -1;
            for (var i = 0; i < chapterStarts.Count; i++) if (chapterStarts[i] <= position) index = i;
            if (index >= 0)
            {
                chapterId = (index + 1).ToString(CultureInfo.InvariantCulture);
                chapterTitle = chapterTitles is not null && index < chapterTitles.Count && !string.IsNullOrWhiteSpace(chapterTitles[index])
                    ? chapterTitles[index]
                    : "Chapter " + (index + 1).ToString(CultureInfo.InvariantCulture);
                chapterPosition = position - chapterStarts[index];
            }
        }

        if (trackPaths is { Count: > 1 })
        {
            var tracks = trackPaths
                .Select((path, i) => new AudioTrack(path, trackDurations is not null && i < trackDurations.Count ? trackDurations[i] : 0))
                .ToArray();
            var (index, offset) = AudioTrackTimeline.Locate(tracks, position);
            trackIndex = index;
            trackId = AudioPath.FileName(trackPaths[index], "track " + (index + 1).ToString(CultureInfo.InvariantCulture));
            trackPosition = offset;
            // A multi-file book without chapter markers is described by its files.
            if (chapterId is null)
            {
                chapterId = "track-" + (index + 1).ToString(CultureInfo.InvariantCulture);
                chapterTitle = trackId;
                chapterPosition = offset;
            }
        }
        return new NoteLocation(chapterId, chapterTitle, chapterPosition, trackId, trackIndex, trackPosition);
    }

    /// <summary>Book position for a note, preferring the stored track coordinates when the track layout still matches.</summary>
    public static long? ResolveBookPosition(ChapterNote note, IReadOnlyList<AudioTrack>? tracks, long durationMs)
    {
        var position = note.AbsolutePositionMs;
        if (tracks is { Count: > 1 } && note.TrackIndex is { } index && index >= 0 && index < tracks.Count)
        {
            var track = tracks[index];
            var sameTrack = string.IsNullOrEmpty(note.TrackId) ||
                string.Equals(AudioPath.FileName(track.Path, string.Empty), note.TrackId, StringComparison.Ordinal);
            if (sameTrack && (track.SafeDuration == 0 || note.TrackPositionMs <= track.SafeDuration))
                position = AudioTrackTimeline.ToBookPosition(tracks, index, note.TrackPositionMs);
            else if (!sameTrack)
                return null; // the files changed; do not jump somewhere unrelated
        }
        if (position < 0) return null;
        if (durationMs > 0 && position > durationMs + 1000) return null;
        return position;
    }
}

/// <summary>
/// Local, offline note storage shared by the app and the playback service (same process).
/// One JSON file, replaced atomically; damaged data is set aside rather than crashing.
/// </summary>
public static class ChapterNoteStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static string? _directoryOverride;

    /// <summary>Raised after every successful create, rename or delete.</summary>
    public static event Action? Changed;

    public static string StorageDirectory => _directoryOverride ?? System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "chapter-notes");

    /// <summary>For tests.</summary>
    public static void UseDirectory(string? directory) { lock (Gate) _directoryOverride = directory; }

    private static string NotesFile => System.IO.Path.Combine(StorageDirectory, "notes.json");
    private static string ActiveFile => System.IO.Path.Combine(StorageDirectory, "active-playback.json");

    private sealed record Document(int SchemaVersion, List<ChapterNote> Notes);
    private sealed record ActivePlayback(string BookId, string FilePath);

    private static List<ChapterNote> ReadAll()
    {
        try
        {
            if (!File.Exists(NotesFile)) return [];
            var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(NotesFile), Json);
            return document?.Notes?.Where(n => n is not null && !string.IsNullOrWhiteSpace(n.Id) && !string.IsNullOrWhiteSpace(n.AudiobookId)).ToList() ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try { File.Copy(NotesFile, NotesFile + ".damaged", overwrite: true); } catch (Exception) { }
            return [];
        }
    }

    private static void WriteAll(List<ChapterNote> notes)
    {
        System.IO.Directory.CreateDirectory(StorageDirectory);
        var temp = NotesFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Document(1, notes), Json));
        File.Move(temp, NotesFile, overwrite: true);
    }

    /// <summary>Notes of one audiobook in listening order.</summary>
    public static IReadOnlyList<ChapterNote> Get(string audiobookId)
    {
        lock (Gate)
            return Sort(ReadAll().Where(n => n.AudiobookId == audiobookId));
    }

    public static IReadOnlyList<ChapterNote> Sort(IEnumerable<ChapterNote> notes)
        => notes.OrderBy(n => n.AbsolutePositionMs).ThenBy(n => n.CreatedAtUtcTicks).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();

    /// <summary>Saves a note with an automatic "Note N" name. Throws if it cannot be stored.</summary>
    public static ChapterNote Add(string audiobookId, long absolutePositionMs, NoteLocation location, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(audiobookId)) throw new ArgumentException("An audiobook is required.", nameof(audiobookId));
        var created = (nowUtc ?? DateTime.UtcNow).Ticks;
        ChapterNote note;
        lock (Gate)
        {
            var all = ReadAll();
            var mine = all.Where(n => n.AudiobookId == audiobookId).ToList();
            // One tap can be delivered twice (notification refresh or service replay); a deliberate second note at the same spot is still allowed.
            var duplicate = mine.FirstOrDefault(n => n.AbsolutePositionMs == Math.Max(0, absolutePositionMs) &&
                Math.Abs(created - n.CreatedAtUtcTicks) < TimeSpan.FromMilliseconds(350).Ticks);
            if (duplicate is not null) return duplicate;

            var number = NextNumber(mine);
            note = new ChapterNote(
                Guid.NewGuid().ToString("N"), audiobookId, "Note " + number.ToString(CultureInfo.InvariantCulture),
                Math.Max(0, absolutePositionMs), location.ChapterId, location.ChapterTitle, location.TrackId, location.TrackIndex,
                location.ChapterPositionMs, location.TrackPositionMs, created, Math.Max(0, absolutePositionMs));
            all.Add(note);
            WriteAll(all);
        }
        Changed?.Invoke();
        return note;
    }

    /// <summary>The next free "Note N", never reusing a number that is still in the list.</summary>
    public static int NextNumber(IEnumerable<ChapterNote> notes)
    {
        var highest = 0;
        foreach (var note in notes)
        {
            if (note.Title.StartsWith("Note ", StringComparison.Ordinal) &&
                int.TryParse(note.Title.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > highest)
                highest = n;
        }
        return highest + 1;
    }

    /// <summary>Changes only the title. Returns false for an empty title or unknown note.</summary>
    public static bool Rename(string noteId, string title)
    {
        title = (title ?? string.Empty).Trim();
        if (title.Length == 0) return false;
        lock (Gate)
        {
            var all = ReadAll();
            var index = all.FindIndex(n => n.Id == noteId);
            if (index < 0) return false;
            all[index] = all[index] with { Title = title };
            WriteAll(all);
        }
        Changed?.Invoke();
        return true;
    }

    public static bool Delete(string noteId)
    {
        lock (Gate)
        {
            var all = ReadAll();
            if (all.RemoveAll(n => n.Id == noteId) == 0) return false;
            WriteAll(all);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Remembers which audiobook the player is playing so the notification can save notes for it.</summary>
    public static void SetActive(string bookId, string filePath)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(StorageDirectory);
                File.WriteAllText(ActiveFile, JsonSerializer.Serialize(new ActivePlayback(bookId, filePath), Json));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The audiobook id for the file being played, or null if it cannot be matched safely.</summary>
    public static string? ResolveActive(string? currentFilePath)
    {
        if (string.IsNullOrWhiteSpace(currentFilePath)) return null;
        try
        {
            lock (Gate)
            {
                if (!File.Exists(ActiveFile)) return null;
                var active = JsonSerializer.Deserialize<ActivePlayback>(File.ReadAllText(ActiveFile), Json);
                return active is not null && string.Equals(active.FilePath, currentFilePath, StringComparison.Ordinal) ? active.BookId : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }
}
