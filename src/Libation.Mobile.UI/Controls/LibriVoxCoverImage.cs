using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Libation.Mobile.UI.Controls;

/// <summary>
/// Loads LibriVox cover art from its HTTPS catalogue URL. Network and image decode work
/// stay off the UI thread; identical requests share work and decoded images use a byte-bounded LRU.
/// </summary>
public sealed class LibriVoxCoverImage : Image
{
    public static readonly StyledProperty<string?> ImageUrlProperty =
        AvaloniaProperty.Register<LibriVoxCoverImage, string?>(nameof(ImageUrl));
    public static readonly StyledProperty<int> DecodeWidthProperty =
        AvaloniaProperty.Register<LibriVoxCoverImage, int>(nameof(DecodeWidth), 180);
    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<LibriVoxCoverImage, bool>(nameof(IsLoading));
    public static readonly StyledProperty<bool> HasCoverProperty =
        AvaloniaProperty.Register<LibriVoxCoverImage, bool>(nameof(HasCover));
    public static readonly StyledProperty<bool> HasFailedProperty =
        AvaloniaProperty.Register<LibriVoxCoverImage, bool>(nameof(HasFailed));
    public static readonly StyledProperty<bool> HasNoCoverProperty =
        AvaloniaProperty.Register<LibriVoxCoverImage, bool>(nameof(HasNoCover));

    private const int MaximumDownloadBytes = 2 * 1024 * 1024;
    private const long MaximumCacheBytes = 12L * 1024 * 1024;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly SemaphoreSlim DownloadSlots = new(2, 2);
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

    private CancellationTokenSource? _loadCancellation;
    private long _loadGeneration;

    public string? ImageUrl
    {
        get => GetValue(ImageUrlProperty);
        set => SetValue(ImageUrlProperty, value);
    }
    public int DecodeWidth
    {
        get => GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }
    public bool IsLoading { get => GetValue(IsLoadingProperty); private set => SetValue(IsLoadingProperty, value); }
    public bool HasCover { get => GetValue(HasCoverProperty); private set => SetValue(HasCoverProperty, value); }
    public bool HasFailed { get => GetValue(HasFailedProperty); private set => SetValue(HasFailedProperty, value); }
    public bool HasNoCover { get => GetValue(HasNoCoverProperty); private set => SetValue(HasNoCoverProperty, value); }

    public static void ReleaseCache()
    {
        lock (CacheGate)
        {
            BitmapCache.Clear();
            CacheOrder.Clear();
            _cacheBytes = 0;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ImageUrlProperty || change.Property == DecodeWidthProperty)
            BeginLoad();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BeginLoad();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        var pending = Interlocked.Exchange(ref _loadCancellation, null);
        pending?.Cancel();
        Source = null;
    }

    private void BeginLoad()
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var owner = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCancellation, owner);
        previous?.Cancel();
        Source = null;
        HasCover = false;
        HasFailed = false;
        IsLoading = false;
        HasNoCover = true;

        if (!Uri.TryCreate(ImageUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            Interlocked.CompareExchange(ref _loadCancellation, null, owner);
            owner.Dispose();
            return;
        }

        HasNoCover = false;
        IsLoading = true;
        _ = LoadAndApplyAsync(uri, Math.Clamp(DecodeWidth, 64, 640), generation, owner);
    }

    private async Task LoadAndApplyAsync(Uri uri, int width, long generation, CancellationTokenSource owner)
    {
        var token = owner.Token;
        try
        {
            var bitmap = await GetBitmapAsync(uri, width, token).ConfigureAwait(false);
            if (bitmap is null || token.IsCancellationRequested)
            {
                if (!token.IsCancellationRequested)
                    Dispatcher.UIThread.Post(() => MarkFailed(generation, token), DispatcherPriority.Background);
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != Volatile.Read(ref _loadGeneration) || token.IsCancellationRequested) return;
                Source = bitmap;
                HasCover = true;
                IsLoading = false;
                HasFailed = false;
                HasNoCover = false;
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            Dispatcher.UIThread.Post(() => MarkFailed(generation, token), DispatcherPriority.Background);
        }
        finally
        {
            Interlocked.CompareExchange(ref _loadCancellation, null, owner);
            owner.Dispose();
        }
    }

    private void MarkFailed(long generation, CancellationToken token)
    {
        if (generation != Volatile.Read(ref _loadGeneration) || token.IsCancellationRequested) return;
        Source = null;
        HasCover = false;
        IsLoading = false;
        HasFailed = true;
        HasNoCover = false;
    }

    private static async Task<Bitmap?> GetBitmapAsync(Uri uri, int width, CancellationToken token)
    {
        var key = uri.AbsoluteUri + "|" + width.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CacheEntry entry;
        lock (CacheGate)
        {
            if (BitmapCache.TryGetValue(key, out var cached))
            {
                entry = cached;
                if (cached.Node is { } node)
                {
                    CacheOrder.Remove(node);
                    CacheOrder.AddFirst(node);
                }
            }
            else
            {
                entry = new CacheEntry(
                    new Lazy<Task<Bitmap?>>(() => DownloadAndDecodeAsync(uri, width, key),
                        LazyThreadSafetyMode.ExecutionAndPublication),
                    (long)width * width * 4);
                BitmapCache[key] = entry;
                entry.Node = CacheOrder.AddFirst(key);
                _cacheBytes += entry.Bytes;
                TrimCache();
            }
        }

        try
        {
            return await entry.Value.Value.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            lock (CacheGate)
                if (BitmapCache.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                    RemoveEntry(key, current);
            throw;
        }
    }

    private static async Task<Bitmap?> DownloadAndDecodeAsync(Uri uri, int width, string key)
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

            lock (CacheGate)
            {
                if (BitmapCache.TryGetValue(key, out var entry) && bitmap is not null)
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
            DownloadSlots.Release();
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
            if (BitmapCache.TryGetValue(last.Value, out var entry)) RemoveEntry(last.Value, entry);
            else CacheOrder.RemoveLast();
        }
    }
}
