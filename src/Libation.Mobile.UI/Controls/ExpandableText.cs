using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Libation.Mobile.UI.Controls;

/// <summary>Long text kept to a few lines with a ▾ arrow that opens the whole text (and ▴ to fold it again).</summary>
public sealed class ExpandableText : UserControl
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ExpandableText, string?>(nameof(Text));
    private const int CollapsedLines = 4;
    private const int LongTextLength = 200;

    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 25, FontSize = 15, Opacity = 0.92 };
    private bool _expanded;

    public ExpandableText()
    {
        var card = new Border
        {
            Background = new SolidColorBrush(Color.Parse(ThemeMap.Map("#1B1530"))),
            BorderBrush = new SolidColorBrush(Color.Parse(ThemeMap.Map("#3D3157"))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 14),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = _text
        };
        // Tap the text to read all of it; tap it again to fold it back.
        card.Tapped += (_, _) => { if (IsLong()) { _expanded = !_expanded; Refresh(); } };
        Content = card;
        Refresh();
    }

    private bool IsLong()
    {
        var value = Text ?? string.Empty;
        return value.Length > LongTextLength || value.Count(c => c == '\n') >= CollapsedLines;
    }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) { _expanded = false; Refresh(); }
    }

    private void Refresh()
    {
        var isLong = IsLong();
        _text.Text = Text ?? string.Empty;
        _text.MaxLines = isLong && !_expanded ? CollapsedLines : 0;
        _text.TextTrimming = isLong && !_expanded ? TextTrimming.CharacterEllipsis : TextTrimming.None;
    }
}
