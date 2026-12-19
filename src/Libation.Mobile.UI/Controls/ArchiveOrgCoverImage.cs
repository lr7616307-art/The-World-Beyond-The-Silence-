using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Libation.Mobile.UI.Controls;

/// <summary>Lazy, bounded remote Archive.org cover loader for realized list/detail visuals.</summary>
public sealed class ArchiveOrgCoverImage : Image
{
    public static readonly StyledProperty<string?> IdentifierProperty = AvaloniaProperty.Register<ArchiveOrgCoverImage, string?>(nameof(Identifier));
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12) };
    private CancellationTokenSource? cancellation;
    private long generation;
    public string? Identifier { get => GetValue(IdentifierProperty); set => SetValue(IdentifierProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IdentifierProperty) _ = LoadAsync(Identifier);
    }

    private async Task LoadAsync(string? identifier)
    {
        var current = Interlocked.Increment(ref generation);
        var next = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref cancellation, next);
        old?.Cancel(); old?.Dispose();
        Source = null;
        if (string.IsNullOrWhiteSpace(identifier)) return;
        try
        {
            var bytes = await Client.GetByteArrayAsync("https://archive.org/services/img/" + Uri.EscapeDataString(identifier), next.Token);
            if (current != Volatile.Read(ref generation)) return;
            var bitmap = await Task.Run(() => Bitmap.DecodeToWidth(new MemoryStream(bytes), 160), next.Token);
            if (bitmap is null || current != Volatile.Read(ref generation)) return;
            await Dispatcher.UIThread.InvokeAsync(() => { if (current == Volatile.Read(ref generation)) Source = bitmap; });
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Missing covers use the page's native fallback glyph. */ }
    }
}