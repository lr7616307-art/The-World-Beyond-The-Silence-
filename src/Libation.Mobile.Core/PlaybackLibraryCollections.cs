using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>A durable record of a listening session, measured on the audiobook's whole-book timeline.</summary>
public sealed record PlaybackHistoryEntry(
    string Id,
    string AudiobookId,
    string Title,
    string? ChapterTitle,
    long PositionMilliseconds,
    long DurationMilliseconds,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastUpdatedAtUtc,
    DateTimeOffset? CompletedAtUtc = null)
{
    public bool IsCompleted => CompletedAtUtc is not null;
    public double Progress => DurationMilliseconds <= 0 ? 0 : Math.Clamp(PositionMilliseconds / (double)DurationMilliseconds, 0, 1);
}

/// <summary>One active listening session per book. Writes are atomic and local/offline.</summary>
public static class PlaybackHistoryStore
{
    private static readonly object Gate = new();
    private static string? _directory;
    private static List<PlaybackHistoryEntry>? _entries;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    public static event Action? Changed;

    public static void UseDirectory(string? directory)
    {
        lock (Gate) { _directory = directory; _entries = null; }
    }

    private static string FilePath => Path.Combine(_directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "playback-history"), "history.json");

    private static List<PlaybackHistoryEntry> Load()
    {
        if (_entries is not null) return _entries;
        try { _entries = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<PlaybackHistoryEntry>>(File.ReadAllText(FilePath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _entries = []; }
        return _entries;
    }

    private static void Save(List<PlaybackHistoryEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json));
        File.Move(temp, FilePath, overwrite: true);
        _entries = entries;
    }

    public static IReadOnlyList<PlaybackHistoryEntry> GetAll()
    {
        lock (Gate) return Load().OrderByDescending(e => e.LastUpdatedAtUtc).ToArray();
    }

    public static PlaybackHistoryEntry? GetLatest(string audiobookId)
    {
        if (string.IsNullOrWhiteSpace(audiobookId)) return null;
        lock (Gate) return Load().Where(e => e.AudiobookId == audiobookId).OrderByDescending(e => e.LastUpdatedAtUtc).FirstOrDefault();
    }

    public static PlaybackHistoryEntry Record(
        string audiobookId, string title, string? chapterTitle, long positionMilliseconds,
        long durationMilliseconds, bool completed = false, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var timestamp = now ?? DateTimeOffset.UtcNow;
        PlaybackHistoryEntry entry;
        lock (Gate)
        {
            var entries = Load();
            var index = entries.FindIndex(e => e.AudiobookId == audiobookId && !e.IsCompleted);
            var position = Math.Max(0, positionMilliseconds);
            var duration = Math.Max(0, durationMilliseconds);
            if (duration > 0) position = Math.Min(position, duration);
            if (index >= 0)
            {
                var current = entries[index];
                entry = current with
                {
                    Title = title.Trim(),
                    ChapterTitle = string.IsNullOrWhiteSpace(chapterTitle) ? current.ChapterTitle : chapterTitle.Trim(),
                    PositionMilliseconds = position,
                    DurationMilliseconds = duration > 0 ? duration : current.DurationMilliseconds,
                    LastUpdatedAtUtc = timestamp,
                    CompletedAtUtc = completed ? timestamp : null
                };
                entries[index] = entry;
            }
            else
            {
                entry = new PlaybackHistoryEntry(Guid.NewGuid().ToString("N"), audiobookId, title.Trim(),
                    string.IsNullOrWhiteSpace(chapterTitle) ? null : chapterTitle.Trim(), position, duration,
                    timestamp, timestamp, completed ? timestamp : null);
                entries.Add(entry);
            }
            Save(entries);
        }
        Changed?.Invoke();
        return entry;
    }

    public static bool Remove(string entryId)
    {
        bool removed;
        lock (Gate)
        {
            var entries = Load();
            removed = entries.RemoveAll(e => e.Id == entryId) > 0;
            if (removed) Save(entries);
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public static void Clear()
    {
        lock (Gate) Save([]);
        Changed?.Invoke();
    }
}

/// <summary>A timestamped playback action shown for the currently playing audiobook.</summary>
public sealed record PlaybackLogEntry(string Id, string AudiobookId, string Title, string Action, string? ChapterTitle, long PositionMilliseconds, DateTimeOffset OccurredAtUtc)
{
    public string TimeLabel => OccurredAtUtc.ToLocalTime().ToString("HH:mm");
    public string DetailLabel => string.IsNullOrWhiteSpace(ChapterTitle)
        ? $"{Action} · {TimeSpan.FromMilliseconds(Math.Max(0, PositionMilliseconds)):h\\:mm\\:ss}"
        : $"{Action} · {ChapterTitle} · {TimeSpan.FromMilliseconds(Math.Max(0, PositionMilliseconds)):h\\:mm\\:ss}";
}

/// <summary>Append-only, local playback event history.</summary>
public static class PlaybackLogStore
{
    private static readonly object Gate = new();
    private static string? _directory;
    private static List<PlaybackLogEntry>? _entries;
    private static readonly JsonSerializerOptions Json = new();
    public static event Action? Changed;
    public static void UseDirectory(string? directory) { lock (Gate) { _directory = directory; _entries = null; } }
    private static string FilePath => Path.Combine(_directory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "playback-events.json");
    private static List<PlaybackLogEntry> Load()
    {
        if (_entries is not null) return _entries;
        try { _entries = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<PlaybackLogEntry>>(File.ReadAllText(FilePath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _entries = []; }
        return _entries;
    }
    private static void Save(List<PlaybackLogEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json));
        File.Move(temp, FilePath, overwrite: true);
        _entries = entries;
    }
    public static IReadOnlyList<PlaybackLogEntry> GetForBook(string audiobookId, int limit = 60)
    {
        if (string.IsNullOrWhiteSpace(audiobookId)) return [];
        lock (Gate) return Load().Where(e => e.AudiobookId == audiobookId)
            .OrderByDescending(e => e.OccurredAtUtc).Take(Math.Clamp(limit, 1, 300)).ToArray();
    }
    public static PlaybackLogEntry Record(string audiobookId, string title, string action, string? chapterTitle, long positionMilliseconds, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        var entry = new PlaybackLogEntry(Guid.NewGuid().ToString("N"), audiobookId, title.Trim(), action.Trim(),
            string.IsNullOrWhiteSpace(chapterTitle) ? null : chapterTitle.Trim(), Math.Max(0, positionMilliseconds), now ?? DateTimeOffset.UtcNow);
        lock (Gate)
        {
            var entries = Load();
            entries.Add(entry);
            if (entries.Count > 2000) entries.RemoveRange(0, entries.Count - 2000);
            Save(entries);
        }
        Changed?.Invoke();
        return entry;
    }
}

/// <summary>A manually ordered next-up queue, independent of the download queue.</summary>
public sealed record ListeningQueueItem(string AudiobookId, DateTimeOffset AddedAtUtc);

public static class ListeningQueueStore
{
    private static readonly object Gate = new();
    private static string? _directory;
    private static List<ListeningQueueItem>? _items;
    private static readonly JsonSerializerOptions Json = new();
    public static event Action? Changed;
    public static void UseDirectory(string? directory) { lock (Gate) { _directory = directory; _items = null; } }
    private static string FilePath => Path.Combine(_directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "playback-history"), "up-next.json");
    private static List<ListeningQueueItem> Load()
    {
        if (_items is not null) return _items;
        try { _items = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<ListeningQueueItem>>(File.ReadAllText(FilePath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _items = []; }
        return _items;
    }
    private static void Save(List<ListeningQueueItem> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, Json));
        File.Move(temp, FilePath, overwrite: true);
        _items = items;
    }
    public static IReadOnlyList<ListeningQueueItem> GetAll() { lock (Gate) return Load().ToArray(); }
    public static bool Add(string audiobookId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        lock (Gate)
        {
            var items = Load();
            if (items.Any(i => i.AudiobookId == audiobookId)) return false;
            items.Add(new ListeningQueueItem(audiobookId, DateTimeOffset.UtcNow));
            Save(items);
        }
        Changed?.Invoke();
        return true;
    }
    public static bool Remove(string audiobookId)
    {
        bool removed;
        lock (Gate) { var items = Load(); removed = items.RemoveAll(i => i.AudiobookId == audiobookId) > 0; if (removed) Save(items); }
        if (removed) Changed?.Invoke();
        return removed;
    }
    public static string? TakeNext()
    {
        string? id;
        lock (Gate)
        {
            var items = Load();
            if (items.Count == 0) return null;
            id = items[0].AudiobookId;
            items.RemoveAt(0);
            Save(items);
        }
        Changed?.Invoke();
        return id;
    }
    public static bool Move(string audiobookId, int targetIndex)
    {
        bool moved = false;
        lock (Gate)
        {
            var items = Load();
            var index = items.FindIndex(i => i.AudiobookId == audiobookId);
            if (index < 0 || items.Count == 0) return false;
            var item = items[index];
            items.RemoveAt(index);
            var destination = Math.Clamp(targetIndex, 0, items.Count);
            if (destination == index) { items.Insert(index, item); return false; }
            items.Insert(destination, item);
            Save(items);
            moved = true;
        }
        if (moved) Changed?.Invoke();
        return moved;
    }
    public static void Clear() { lock (Gate) Save([]); Changed?.Invoke(); }
}

/// <summary>A user-created playlist containing stable audiobook IDs, not file paths.</summary>
public sealed record AudiobookPlaylist(string Id, string Name, IReadOnlyList<string> AudiobookIds, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);

public static class AudiobookPlaylistStore
{
    private static readonly object Gate = new();
    private static string? _directory;
    private static List<AudiobookPlaylist>? _playlists;
    private static readonly JsonSerializerOptions Json = new();
    public static event Action? Changed;
    public static void UseDirectory(string? directory) { lock (Gate) { _directory = directory; _playlists = null; } }
    private static string FilePath => Path.Combine(_directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "playback-history"), "playlists.json");
    private static List<AudiobookPlaylist> Load()
    {
        if (_playlists is not null) return _playlists;
        try { _playlists = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<AudiobookPlaylist>>(File.ReadAllText(FilePath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { _playlists = []; }
        return _playlists;
    }
    private static void Save(List<AudiobookPlaylist> playlists)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(playlists, Json));
        File.Move(temp, FilePath, overwrite: true);
        _playlists = playlists;
    }
    public static IReadOnlyList<AudiobookPlaylist> GetAll() { lock (Gate) return Load().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray(); }
    public static AudiobookPlaylist Create(string name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > 80) throw new ArgumentException("Playlist name must contain 1–80 characters.", nameof(name));
        AudiobookPlaylist playlist;
        lock (Gate)
        {
            var items = Load();
            if (items.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A playlist with this name already exists.");
            var now = DateTimeOffset.UtcNow;
            playlist = new AudiobookPlaylist(Guid.NewGuid().ToString("N"), name, [], now, now);
            items.Add(playlist);
            Save(items);
        }
        Changed?.Invoke();
        return playlist;
    }
    public static bool Rename(string playlistId, string name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > 80) return false;
        bool changed = false;
        lock (Gate)
        {
            var items = Load();
            var index = items.FindIndex(p => p.Id == playlistId);
            if (index < 0 || items.Any(p => p.Id != playlistId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
            items[index] = items[index] with { Name = name, UpdatedAtUtc = DateTimeOffset.UtcNow };
            Save(items); changed = true;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }
    public static bool Delete(string playlistId)
    {
        bool removed;
        lock (Gate) { var items = Load(); removed = items.RemoveAll(p => p.Id == playlistId) > 0; if (removed) Save(items); }
        if (removed) Changed?.Invoke();
        return removed;
    }
    public static bool AddBook(string playlistId, string audiobookId) => MutateBooks(playlistId, audiobookId, add: true);
    public static bool RemoveBook(string playlistId, string audiobookId) => MutateBooks(playlistId, audiobookId, add: false);
    private static bool MutateBooks(string playlistId, string audiobookId, bool add)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audiobookId);
        bool changed = false;
        lock (Gate)
        {
            var items = Load();
            var index = items.FindIndex(p => p.Id == playlistId);
            if (index < 0) return false;
            var ids = items[index].AudiobookIds.ToList();
            if (add) { if (ids.Contains(audiobookId, StringComparer.Ordinal)) return false; ids.Add(audiobookId); }
            else if (!ids.Remove(audiobookId)) return false;
            items[index] = items[index] with { AudiobookIds = ids, UpdatedAtUtc = DateTimeOffset.UtcNow };
            Save(items); changed = true;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }
}
