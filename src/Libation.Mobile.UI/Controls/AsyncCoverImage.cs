using System.Threading;
using Avalonia;
using Avalonia.Controls;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Libation.Mobile.UI.Controls;

/// <summary>
/// The shared cover view used for every audiobook source. States:
/// cover (original image, never stretched), loading (centred circular spinner),
/// unavailable / failed (VØRATH placeholder). Loads run off the UI thread, are cancelled when the
/// control is rebound or leaves the screen, and a stale request can never replace a newer cover.
/// <see cref="CoverPath"/> accepts a local file path or an http(s) URL.
/// </summary>
public sealed class AsyncCoverImage : Panel
{
    public static readonly StyledProperty<string?> CoverPathProperty =
        AvaloniaProperty.Register<AsyncCoverImage, string?>(nameof(CoverPath));

    /// <summary>Archive.org item identifier; used only when <see cref="CoverPath"/> is empty.</summary>
    public static readonly StyledProperty<string?> ArchiveIdentifierProperty =
        AvaloniaProperty.Register<AsyncCoverImage, string?>(nameof(ArchiveIdentifier));

    public static readonly StyledProperty<int> DecodeWidthProperty =
        AvaloniaProperty.Register<AsyncCoverImage, int>(nameof(DecodeWidth), 160);

    /// <summary>Lets a host that downloads the cover itself keep the spinner showing until its file arrives.</summary>
    public static readonly StyledProperty<bool> IsLoadingHintProperty =
        AvaloniaProperty.Register<AsyncCoverImage, bool>(nameof(IsLoadingHint));

    public static readonly StyledProperty<Stretch> StretchProperty =
        Image.StretchProperty.AddOwner<AsyncCoverImage>();

    public static void ReleaseCache() => CoverLoader.ReleaseCache();

    private static readonly IBrush PlaceholderBackground = new SolidColorBrush(Color.Parse("#2A2545"));
    private static readonly IBrush LoadingBackground = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#3B2A8F"), 0), new GradientStop(Color.Parse("#17102F"), 1) }
    };
    private static readonly IBrush IconStroke = new SolidColorBrush(Color.Parse("#D8CCF2"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#A68CFF"));
    private static readonly IBrush Track = new SolidColorBrush(Color.Parse("#332A52"));

    // One timer drives every visible spinner, and only while at least one cover is loading.
    private static readonly HashSet<AsyncCoverImage> Spinning = new();
    private static DispatcherTimer? _spinTimer;
    private static double _spinAngle;

    private readonly Image _image = new() { IsVisible = false };
    private readonly Border _placeholder;
    private readonly TextBlock _caption;
    private readonly Control _loading;
    private readonly RotateTransform _rotation = new();
    private CancellationTokenSource? _loadCancellation;
    private long _loadGeneration;
    private bool _attached;

    public AsyncCoverImage()
    {
        ClipToBounds = true;
        _caption = new TextBlock
        {
            Text = "No Cover Available",
            FontSize = 9,
            Foreground = IconStroke,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _placeholder = new Border
        {
            Background = PlaceholderBackground,
            IsVisible = true,
            Child = new StackPanel
            {
                Spacing = 5,
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Viewbox
                    {
                        MaxWidth = 42,
                        MaxHeight = 42,
                        Child = new Canvas
                        {
                            Width = 24,
                            Height = 24,
                            Children =
                            {
                                new AvaloniaPath
                                {
                                    Data = Geometry.Parse("M 2.5,5 C 6,4 9.5,4.5 12,6.5 C 14.5,4.5 18,4 21.5,5 V 18.5 C 18,17.5 14.5,18 12,20 C 9.5,18 6,17.5 2.5,18.5 Z M 12,6.5 V 20"),
                                    Stroke = IconStroke,
                                    StrokeThickness = 1.5,
                                    StrokeLineCap = PenLineCap.Round,
                                    StrokeJoin = PenLineJoin.Round
                                },
                                new AvaloniaPath
                                {
                                    Data = Geometry.Parse("M 9,14.5 V 10 L 15,9 V 13.5 M 9,14.5 A 1.3,1.3 0 1 1 8.99,14.5 M 15,13.5 A 1.3,1.3 0 1 1 14.99,13.5"),
                                    Stroke = IconStroke,
                                    StrokeThickness = 1.3,
                                    StrokeLineCap = PenLineCap.Round,
                                    StrokeJoin = PenLineJoin.Round
                                }
                            }
                        }
                    },
                    _caption
                }
            }
        };

        var spinner = new Canvas
        {
            Width = 24,
            Height = 24,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = _rotation,
            Children =
            {
                new AvaloniaPath { Data = Geometry.Parse("M 12,2 A 10,10 0 1 1 11.99,2"), Stroke = Track, StrokeThickness = 2.5 },
                new AvaloniaPath { Data = Geometry.Parse("M 12,2 A 10,10 0 0 1 22,12"), Stroke = Accent, StrokeThickness = 2.5, StrokeLineCap = PenLineCap.Round }
            }
        };
        _loading = new Border
        {
            Background = LoadingBackground,
            IsVisible = false,
            Child = new Viewbox
            {
                MaxWidth = 28,
                MaxHeight = 28,
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = spinner
            }
        };

        _image.Stretch = Stretch.Uniform;
        Children.Add(_placeholder);
        Children.Add(_image);
        Children.Add(_loading);
    }

    public string? CoverPath { get => GetValue(CoverPathProperty); set => SetValue(CoverPathProperty, value); }
    public string? ArchiveIdentifier { get => GetValue(ArchiveIdentifierProperty); set => SetValue(ArchiveIdentifierProperty, value); }
    public int DecodeWidth { get => GetValue(DecodeWidthProperty); set => SetValue(DecodeWidthProperty, value); }
    public bool IsLoadingHint { get => GetValue(IsLoadingHintProperty); set => SetValue(IsLoadingHintProperty, value); }
    public Stretch Stretch { get => GetValue(StretchProperty); set => SetValue(StretchProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StretchProperty)
            _image.Stretch = Stretch;
        else if (change.Property == CoverPathProperty
            || change.Property == ArchiveIdentifierProperty
            || change.Property == DecodeWidthProperty
            || change.Property == IsLoadingHintProperty)
            BeginLoad();
        else if (change.Property == BoundsProperty && _caption is not null)
            _caption.IsVisible = Bounds.Height >= 90;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        BeginLoad();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        var pending = Interlocked.Exchange(ref _loadCancellation, null);
        try { pending?.Cancel(); } catch (ObjectDisposedException) { }
        StopSpinning();
        _image.Source = null;
    }

    private string? ResolveSource()
    {
        var path = CoverPath;
        if (!string.IsNullOrWhiteSpace(path)) return path.Trim();
        var id = ArchiveIdentifier;
        return string.IsNullOrWhiteSpace(id) ? null : "https://archive.org/services/img/" + Uri.EscapeDataString(id.Trim());
    }

    private void ShowState(bool cover, bool loading)
    {
        _image.IsVisible = cover;
        _loading.IsVisible = loading;
        _placeholder.IsVisible = !cover && !loading;
        if (loading) StartSpinning(); else StopSpinning();
    }

    private void BeginLoad()
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        var cancellation = new CancellationTokenSource();
        try { Interlocked.Exchange(ref _loadCancellation, cancellation)?.Cancel(); } catch (ObjectDisposedException) { }

        _image.Source = null;
        var source = ResolveSource();
        if (source is null || !_attached)
        {
            ShowState(cover: false, loading: source is null && _attached && IsLoadingHint);
            Interlocked.CompareExchange(ref _loadCancellation, null, cancellation);
            return;
        }

        ShowState(cover: false, loading: true);
        _ = LoadAndApplyAsync(source, Math.Clamp(DecodeWidth, 48, 1024), generation, cancellation);
    }

    private async Task LoadAndApplyAsync(string source, int width, long generation, CancellationTokenSource owner)
    {
        var token = owner.Token;
        Bitmap? bitmap = null;
        try
        {
            bitmap = await CoverLoader.LoadAsync(source, width, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { bitmap = null; }

        if (!token.IsCancellationRequested)
        {
            Dispatcher.UIThread.Post(() =>
            {
                // A recycled or rebound control must never receive another audiobook's cover.
                if (generation != Volatile.Read(ref _loadGeneration)) return;
                if (bitmap is null)
                {
                    ShowState(cover: false, loading: false); // unavailable or failed -> placeholder
                    return;
                }
                _image.Source = bitmap;
                ShowState(cover: true, loading: false);
            }, DispatcherPriority.Background);
        }

        // The token source is left to the GC: disposing it here could race a newer BeginLoad's Cancel().
        Interlocked.CompareExchange(ref _loadCancellation, null, owner);
    }

    private void StartSpinning()
    {
        Spinning.Add(this);
        _spinTimer ??= CreateTimer();
        if (!_spinTimer.IsEnabled) _spinTimer.Start();
    }

    private void StopSpinning()
    {
        Spinning.Remove(this);
        if (Spinning.Count == 0) _spinTimer?.Stop();
    }

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += (_, _) =>
        {
            _spinAngle = (_spinAngle + 36) % 360;
            foreach (var cover in Spinning) cover._rotation.Angle = _spinAngle;
        };
        return timer;
    }
}
