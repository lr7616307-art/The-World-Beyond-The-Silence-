using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Libation.Mobile.UI.Controls;

/// <summary>
/// Displays app-managed cover art without decoding image files on the UI thread.
/// Only a bounded set of decoded covers is retained; concurrent requests for the same
/// file share one decode operation.
/// </summary>
public sealed class AsyncCoverImage : Image
{
    public static readonly StyledProperty<string?> CoverPathProperty =
        AvaloniaProperty.Register<AsyncCoverImage, string?>(nameof(CoverPath));

    public static readonly StyledProperty<int> DecodeWidthProperty =
        AvaloniaProperty.Register<AsyncCoverImage, int>(nameof(DecodeWidth), 160);

    /// <summary>Decoded covers are kept in a strict byte-bounded LRU (about 15 MB).</summary>
    public const long MaximumCacheBytes = 15L * 1024 * 1024;

    private sealed class CacheEntry(Lazy<Task<Bitmap?>> value, long bytes)
    {
        public Lazy<Task<Bitmap?>> Value { get; } = value;
        public long Bytes { get; set; } = bytes;
        public LinkedListNode<string>? Node { get; set; }
    }

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, CacheEntry> BitmapCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CacheOrder = new(); // most recently used first
    private static long _cacheBytes;

    /// <summary>Drops every cached decode. Covers already on screen keep their own reference.</summary>
    public static void ReleaseCache()
    {
        lock (CacheGate)
        {
            BitmapCache.Clear();
            CacheOrder.Clear();
            _cacheBytes = 0;
        }
    }
    private static readonly Lazy<Bitmap> FallbackBitmap = new(CreateFallbackBitmap, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Creates one lightweight, reusable placeholder for every missing, stale or corrupt cover.
    /// Image.Render is sealed in the Avalonia version used by this app, so the fallback is supplied
    /// as an ordinary image source instead of overriding the framework renderer.
    /// </summary>
    private static Bitmap CreateFallbackBitmap()
    {
        const double size = 64;
        var bitmap = new RenderTargetBitmap(new PixelSize((int)size, (int)size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var background = new SolidColorBrush(Color.Parse("#171323"));
            var accent = new SolidColorBrush(Color.Parse("#A68CFF"));
            var pen = new Pen(accent, 3.2);
            context.FillRectangle(background, new Rect(0, 0, size, size));
            context.DrawLine(pen, new Point(12, 29), new Point(12, 35));
            context.DrawLine(pen, new Point(22, 20), new Point(22, 44));
            context.DrawLine(pen, new Point(32, 12), new Point(32, 52));
            context.DrawLine(pen, new Point(42, 22), new Point(42, 42));
            context.DrawLine(pen, new Point(52, 29), new Point(52, 35));
        }
        return bitmap;
    }

    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

    private CancellationTokenSource? _loadCancellation;
    private long _loadGeneration;

    public string? CoverPath
    {
        get => GetValue(CoverPathProperty);
        set => SetValue(CoverPathProperty, value);
    }

    public int DecodeWidth
    {
        get => GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CoverPathProperty || change.Property == DecodeWidthProperty)
            BeginLoad();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        var pending = Interlocked.Exchange(ref _loadCancellation, null);
        pending?.Cancel();
        Source = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BeginLoad();
    }

    private void BeginLoad()
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCancellation, cancellation);
        previous?.Cancel();

        Source = FallbackBitmap.Value;
        var path = CoverPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            Interlocked.CompareExchange(ref _loadCancellation, null, cancellation);
            cancellation.Dispose();
            return;
        }

        _ = LoadAndApplyAsync(path, Math.Clamp(DecodeWidth, 48, 1024), generation, cancellation);
    }

    private async Task LoadAndApplyAsync(
        string path,
        int width,
        long generation,
        CancellationTokenSource owner)
    {
        var token = owner.Token;
        try
        {
            var bitmap = await GetBitmapAsync(path, width, token).ConfigureAwait(false);
            if (bitmap is null || token.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                // A recycled/rebound image must never receive a previous book's cover.
                if (generation == Volatile.Read(ref _loadGeneration) && !token.IsCancellationRequested)
                    Source = bitmap;
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer binding replaced this image request.
        }
        catch (Exception)
        {
            // Missing, corrupt or temporarily inaccessible cover art is non-fatal.
        }
        finally
        {
            Interlocked.CompareExchange(ref _loadCancellation, null, owner);
            owner.Dispose();
        }
    }

    private static async Task<Bitmap?> GetBitmapAsync(string path, int width, CancellationToken token)
    {
        var file = await Task.Run(() =>
        {
            var fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists) return (FullPath: (string?)null, Key: (string?)null);
            return (
                FullPath: (string?)fullPath,
                Key: (string?)$"{fullPath}|{width}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
        }, token).ConfigureAwait(false);

        var fullPath = file.FullPath;
        var cacheKey = file.Key;
        if (fullPath is null || cacheKey is null) return null;

        CacheEntry cached;
        lock (CacheGate)
        {
            if (BitmapCache.TryGetValue(cacheKey, out var existing))
            {
                cached = existing;
                if (existing.Node is { } node) { CacheOrder.Remove(node); CacheOrder.AddFirst(node); }
            }
            else
            {
                cached = new CacheEntry(
                    new Lazy<Task<Bitmap?>>(() => DecodeAsync(fullPath, width, cacheKey), LazyThreadSafetyMode.ExecutionAndPublication),
                    (long)width * width * 4);
                BitmapCache[cacheKey] = cached;
                cached.Node = CacheOrder.AddFirst(cacheKey);
                _cacheBytes += cached.Bytes;
                TrimCache();
            }
        }

        try
        {
            return await cached.Value.Value.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            lock (CacheGate)
            {
                if (BitmapCache.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, cached))
                    RemoveEntry(cacheKey, current);
            }
            throw;
        }
    }

    private static async Task<Bitmap?> DecodeAsync(string path, int width, string cacheKey)
    {
        await DecodeSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
            }).ConfigureAwait(false);
            lock (CacheGate)
            {
                if (BitmapCache.TryGetValue(cacheKey, out var entry))
                {
                    var actual = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
                    _cacheBytes += actual - entry.Bytes;
                    entry.Bytes = actual;
                    TrimCache();
                }
            }
            return bitmap;
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    private static void RemoveEntry(string key, CacheEntry entry)
    {
        BitmapCache.Remove(key);
        if (entry.Node is { List: not null } node) CacheOrder.Remove(node);
        _cacheBytes -= entry.Bytes;
    }

    // Caller holds CacheGate. Least recently used covers go first; the newest entry is always kept.
    private static void TrimCache()
    {
        while (_cacheBytes > MaximumCacheBytes && CacheOrder.Count > 1 && CacheOrder.Last is { } last)
        {
            if (BitmapCache.TryGetValue(last.Value, out var entry)) RemoveEntry(last.Value, entry);
            else CacheOrder.RemoveLast();
        }
    }
}
