using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Libation.Mobile.UI.Controls;

/// <summary>Long text kept to a few lines with a ▾ arrow that opens the whole text (and ▴ to fold it again).</summary>
public sealed class ExpandableText : UserControl
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ExpandableText, string?>(nameof(Text));
    private const int CollapsedLines = 4;
    private const int LongTextLength = 200;

    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
    private readonly Button _toggle = new()
    {
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(8, 0),
        HorizontalAlignment = HorizontalAlignment.Center,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        MinHeight = 44,
        MinWidth = 64,
        Foreground = new SolidColorBrush(Color.Parse("#B9A5E8")),
        FontSize = 22
    };
    private bool _expanded;

    public ExpandableText()
    {
        _toggle.Click += (_, _) => { _expanded = !_expanded; Refresh(); };
        Content = new StackPanel { Spacing = 0, Children = { _text, _toggle } };
        Refresh();
    }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) { _expanded = false; Refresh(); }
    }

    private void Refresh()
    {
        var value = Text ?? string.Empty;
        var isLong = value.Length > LongTextLength || value.Count(c => c == '\n') >= CollapsedLines;
        _text.Text = value;
        _text.MaxLines = isLong && !_expanded ? CollapsedLines : 0;
        _text.TextTrimming = isLong && !_expanded ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        _toggle.IsVisible = isLong;
        _toggle.Content = _expanded ? "⌃" : "⌄";
    }
}
