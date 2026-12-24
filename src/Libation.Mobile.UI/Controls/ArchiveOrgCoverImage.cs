using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Libation.Mobile.UI.Controls;

/// <summary>
/// Lazy Archive.org cover loader with a byte-bounded LRU and a strict download/decode
/// concurrency limit. Recycled controls cancel only their wait; shared cache work remains reusable.
/// </summary>
public sealed class ArchiveOrgCoverImage : Image
{
    public static readonly StyledProperty<string?> IdentifierProperty =
        AvaloniaProperty.Register<ArchiveOrgCoverImage, string?>(nameof(Identifier));
    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<ArchiveOrgCoverImage, bool>(nameof(IsLoading));

    private const int DecodeWidth = 160;
    private const int MaximumDownloadBytes = 1024 * 1024;
    private const long MaximumCacheBytes = 8L * 1024 * 1024;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly SemaphoreSlim DownloadDecodeSlots = new(2, 2);
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, CacheEntry> BitmapCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CacheOrder = new();
    private static long _cacheBytes;

    private sealed class CacheEntry(Lazy<Task<Bitmap?>> value, long bytes)
    {
        public Lazy<Task<Bitmap?>> Value { get; } = value;
        public long Bytes { get; set; } = bytes;
        public LinkedListNode<string>? Node { get; set; }
    }

    private CancellationTokenSource? cancellation;
    private long generation;

    /// <summary>Drops cached Archive.org decodes when the app leaves the foreground.</summary>
    public static void ReleaseCache()
    {
        lock (CacheGate)
        {
            BitmapCache.Clear();
            CacheOrder.Clear();
            _cacheBytes = 0;
        }
    }

    public string? Identifier
    {
        get => GetValue(IdentifierProperty);
        set => SetValue(IdentifierProperty, value);
    }

    public bool IsLoading
    {
        get => GetValue(IsLoadingProperty);
        private set => SetValue(IsLoadingProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IdentifierProperty) _ = LoadAsync(Identifier);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        var pending = Interlocked.Exchange(ref cancellation, null);
        pending?.Cancel();
        pending?.Dispose();
        IsLoading = false;
        Source = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ = LoadAsync(Identifier);
    }

    private async Task LoadAsync(string? identifier)
    {
        var current = Interlocked.Increment(ref generation);
        var next = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref cancellation, next);
        old?.Cancel();
        old?.Dispose();
        Source = null;
        IsLoading = !string.IsNullOrWhiteSpace(identifier);

        if (string.IsNullOrWhiteSpace(identifier))
        {
            IsLoading = false;
            Interlocked.CompareExchange(ref cancellation, null, next);
            next.Dispose();
            return;
        }

        try
        {
            var bitmap = await GetBitmapAsync(identifier, next.Token).ConfigureAwait(false);
            if (bitmap is null || next.IsCancellationRequested)
            {
                if (!next.IsCancellationRequested)
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (current == Volatile.Read(ref generation)) IsLoading = false;
                    }, DispatcherPriority.Background);
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (current == Volatile.Read(ref generation) && !next.IsCancellationRequested)
                {
                    Source = bitmap;
                    IsLoading = false;
                }
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (next.IsCancellationRequested) { }
        catch (Exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (current == Volatile.Read(ref generation)) IsLoading = false;
            }, DispatcherPriority.Background);
            /* Missing covers use the page's native fallback glyph. */
        }
        finally
        {
            Interlocked.CompareExchange(ref cancellation, null, next);
            next.Dispose();
        }
    }

    private static async Task<Bitmap?> GetBitmapAsync(string identifier, CancellationToken cancellationToken)
    {
        CacheEntry entry;
        lock (CacheGate)
        {
            if (BitmapCache.TryGetValue(identifier, out var existing))
            {
                entry = existing;
                if (existing.Node is { } node)
                {
                    CacheOrder.Remove(node);
                    CacheOrder.AddFirst(node);
                }
            }
            else
            {
                entry = new CacheEntry(
                    new Lazy<Task<Bitmap?>>(
                        () => LoadAndCacheAsync(identifier),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                    (long)DecodeWidth * DecodeWidth * 4);
                BitmapCache[identifier] = entry;
                entry.Node = CacheOrder.AddFirst(identifier);
                _cacheBytes += entry.Bytes;
                TrimCache();
            }
        }

        return await entry.Value.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Bitmap?> LoadAndCacheAsync(string identifier)
    {
        await DownloadDecodeSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            using var response = await Client.GetAsync(
                "https://archive.org/services/img/" + Uri.EscapeDataString(identifier),
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is > MaximumDownloadBytes)
                return null;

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

            memory.Position = 0;
            var bitmap = await Task.Run(
                () => Bitmap.DecodeToWidth(memory, DecodeWidth),
                CancellationToken.None).ConfigureAwait(false);

            if (bitmap is not null)
            {
                lock (CacheGate)
                {
                    if (BitmapCache.TryGetValue(identifier, out var entry))
                    {
                        var actualBytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
                        _cacheBytes += actualBytes - entry.Bytes;
                        entry.Bytes = actualBytes;
                        TrimCache();
                    }
                }
            }

            return bitmap;
        }
        catch
        {
            lock (CacheGate)
            {
                if (BitmapCache.TryGetValue(identifier, out var entry))
                    RemoveEntry(identifier, entry);
            }
            throw;
        }
        finally
        {
            DownloadDecodeSlots.Release();
        }
    }

    private static void RemoveEntry(string key, CacheEntry entry)
    {
        BitmapCache.Remove(key);
        if (entry.Node is { List: not null } node) CacheOrder.Remove(node);
        _cacheBytes -= entry.Bytes;
    }

    private static void TrimCache()
    {
        while (_cacheBytes > MaximumCacheBytes && CacheOrder.Count > 1 && CacheOrder.Last is { } last)
        {
            if (BitmapCache.TryGetValue(last.Value, out var entry))
                RemoveEntry(last.Value, entry);
            else
                CacheOrder.RemoveLast();
        }
    }
}
