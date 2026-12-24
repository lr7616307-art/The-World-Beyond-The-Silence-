using System.Globalization;
using System.Net.Http;
using Avalonia.Media.Imaging;

namespace Libation.Mobile.UI.Controls;

/// <summary>
/// The one cover pipeline for every audiobook source (local files, Audible, Telegram, Archive.org,
/// LibriVox, Audiobook Bay). Requests for the same image share one load, decoded images live in a
/// byte-bounded LRU, downloads and decodes are limited, and failed loads are remembered briefly
/// so a bad cover is never retried in a loop while scrolling.
/// </summary>
internal static class CoverLoader
{
    public const long MaximumCacheBytes = 15L * 1024 * 1024;
    private const int MaximumDownloadBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(2);

    private sealed class Entry(Lazy<Task<Bitmap?>> value, long bytes)
    {
        public Lazy<Task<Bitmap?>> Value { get; } = value;
        public long Bytes { get; set; } = bytes;
        public LinkedListNode<string>? Node { get; set; }
    }

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly SemaphoreSlim DownloadSlots = new(2, 2);
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> Order = new(); // most recently used first
    private static readonly Dictionary<string, DateTime> Failed = new(StringComparer.Ordinal);
    private static long _bytes;

    public static void ReleaseCache()
    {
        lock (Gate)
        {
            Cache.Clear();
            Order.Clear();
            Failed.Clear();
            _bytes = 0;
        }
    }

    public static bool IsUrl(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>Returns null when the cover cannot be loaded; throws only for cancellation.</summary>
    public static async Task<Bitmap?> LoadAsync(string source, int width, CancellationToken token)
    {
        string key;
        string? localPath = null;
        if (IsUrl(source))
        {
            key = source + "|" + width.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            var file = await Task.Run(() =>
            {
                try
                {
                    var full = Path.GetFullPath(source);
                    var info = new FileInfo(full);
                    return info.Exists ? (Path: full, Key: $"{full}|{width}|{info.Length}|{info.LastWriteTimeUtc.Ticks}") : default;
                }
                catch (Exception) { return default((string Path, string Key)); }
            }, token).ConfigureAwait(false);
            if (file.Path is null) return null;
            localPath = file.Path;
            key = file.Key;
        }

        Entry entry;
        lock (Gate)
        {
            if (Failed.TryGetValue(key, out var until))
            {
                if (until > DateTime.UtcNow) return null;
                Failed.Remove(key);
            }
            if (Cache.TryGetValue(key, out var existing))
            {
                entry = existing;
                if (existing.Node is { } node) { Order.Remove(node); Order.AddFirst(node); }
            }
            else
            {
                entry = new Entry(
                    new Lazy<Task<Bitmap?>>(
                        () => localPath is null ? DownloadAsync(new Uri(source), width, key) : DecodeFileAsync(localPath, width, key),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                    (long)width * width * 4);
                Cache[key] = entry;
                entry.Node = Order.AddFirst(key);
                _bytes += entry.Bytes;
                Trim();
            }
        }

        try
        {
            var bitmap = await entry.Value.Value.WaitAsync(token).ConfigureAwait(false);
            if (bitmap is null) Forget(key, entry, remember: true);
            return bitmap;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            Forget(key, entry, remember: true);
            return null;
        }
    }

    private static void Forget(string key, Entry entry, bool remember)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) Remove(key, current);
            if (remember) Failed[key] = DateTime.UtcNow + FailureBackoff;
        }
    }

    private static async Task<Bitmap?> DecodeFileAsync(string path, int width, string key)
    {
        await DecodeSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
            }).ConfigureAwait(false);
            Resize(key, bitmap);
            return bitmap;
        }
        finally { DecodeSlots.Release(); }
    }

    private static async Task<Bitmap?> DownloadAsync(Uri uri, int width, string key)
    {
        await DownloadSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumDownloadBytes) return null;

            await using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (read == 0) break;
                if (memory.Length + read > MaximumDownloadBytes) return null;
                await memory.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            }
            if (memory.Length < 8) return null;
            memory.Position = 0;
            var bitmap = await Task.Run(() => Bitmap.DecodeToWidth(memory, width, BitmapInterpolationMode.MediumQuality))
                .ConfigureAwait(false);
            Resize(key, bitmap);
            return bitmap;
        }
        finally { DownloadSlots.Release(); }
    }

    private static void Resize(string key, Bitmap bitmap)
    {
        lock (Gate)
        {
            if (!Cache.TryGetValue(key, out var entry)) return;
            var actual = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
            _bytes += actual - entry.Bytes;
            entry.Bytes = actual;
            Trim();
        }
    }

    private static void Remove(string key, Entry entry)
    {
        Cache.Remove(key);
        if (entry.Node is { List: not null } node) Order.Remove(node);
        _bytes -= entry.Bytes;
    }

    // Caller holds Gate. Least recently used first; the newest entry always stays.
    private static void Trim()
    {
        while (_bytes > MaximumCacheBytes && Order.Count > 1 && Order.Last is { } last)
        {
            if (Cache.TryGetValue(last.Value, out var entry)) Remove(last.Value, entry);
            else Order.RemoveLast();
        }
    }
}
