using System.Collections.Concurrent;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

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
        AvaloniaProperty.Register<AsyncCoverImage, int>(nameof(DecodeWidth), 192);

    private const int MaximumCachedCovers = 64;
    private static readonly ConcurrentDictionary<string, Lazy<Task<Bitmap?>>> BitmapCache =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> CacheOrder = new();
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

    private void BeginLoad()
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCancellation, cancellation);
        previous?.Cancel();

        Source = null;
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

        var candidate = new Lazy<Task<Bitmap?>>(
            () => DecodeAsync(fullPath, width),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var cached = BitmapCache.GetOrAdd(cacheKey, candidate);
        if (ReferenceEquals(cached, candidate))
        {
            CacheOrder.Enqueue(cacheKey);
            TrimCache();
        }

        try
        {
            return await cached.Value.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            if (BitmapCache.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, cached))
                BitmapCache.TryRemove(cacheKey, out _);
            throw;
        }
    }

    private static async Task<Bitmap?> DecodeAsync(string path, int width)
    {
        await DecodeSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
            }).ConfigureAwait(false);
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    private static void TrimCache()
    {
        while (BitmapCache.Count > MaximumCachedCovers && CacheOrder.TryDequeue(out var oldest))
            BitmapCache.TryRemove(oldest, out _);
    }
}
