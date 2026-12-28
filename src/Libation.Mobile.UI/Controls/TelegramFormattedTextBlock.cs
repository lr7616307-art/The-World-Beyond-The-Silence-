using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.Controls;

/// <summary>Renders Telegram formatting entities inside one wrapping TextBlock without converting message text to markup.</summary>
public sealed class TelegramFormattedTextBlock : TextBlock
{
    private static readonly IBrush LinkBrush = new SolidColorBrush(Color.Parse(ThemeMap.Map("#8FCBFF")));

    public static readonly StyledProperty<string?> MessageTextProperty =
        AvaloniaProperty.Register<TelegramFormattedTextBlock, string?>(nameof(MessageText));

    public static readonly StyledProperty<IReadOnlyList<TelegramTextEntity>?> EntitiesProperty =
        AvaloniaProperty.Register<TelegramFormattedTextBlock, IReadOnlyList<TelegramTextEntity>?>(nameof(Entities));

    public string? MessageText
    {
        get => GetValue(MessageTextProperty);
        set => SetValue(MessageTextProperty, value);
    }

    public IReadOnlyList<TelegramTextEntity>? Entities
    {
        get => GetValue(EntitiesProperty);
        set => SetValue(EntitiesProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MessageTextProperty
            || change.Property == EntitiesProperty
            || change.Property == FontSizeProperty
            || change.Property == FontWeightProperty
            || change.Property == FontStyleProperty
            || change.Property == ForegroundProperty)
        {
            RebuildInlines();
        }
    }

    private void RebuildInlines()
    {
        var text = MessageText ?? string.Empty;
        var inlines = Inlines ??= new InlineCollection();
        inlines.Clear();
        if (text.Length == 0) return;

        var entities = (Entities ?? Array.Empty<TelegramTextEntity>())
            .Where(entity => entity.Offset >= 0 && entity.Length > 0 && entity.Offset <= text.Length - entity.Length)
            .Take(256)
            .ToArray();

        if (entities.Length == 0)
        {
            inlines.Add(new Run(text));
            return;
        }

        // Entity boundaries are UTF-16 offsets. Segmenting at every boundary preserves overlapping styles.
        var boundaries = new SortedSet<int> { 0, text.Length };
        foreach (var entity in entities)
        {
            boundaries.Add(entity.Offset);
            boundaries.Add(entity.Offset + entity.Length);
        }

        var points = boundaries.ToArray();
        for (var index = 0; index < points.Length - 1; index++)
        {
            var start = points[index];
            var length = points[index + 1] - start;
            if (length <= 0) continue;

            var segment = text.Substring(start, length);
            var active = entities.Where(entity => entity.Offset <= start && entity.Offset + entity.Length >= start + length).ToArray();

            if (active.Any(entity => entity.Type == "textEntityTypeSpoiler"))
            {
                inlines.Add(CreateSpoiler(segment));
                continue;
            }

            var link = active.FirstOrDefault(entity => TryGetLink(entity, segment, out _));
            if (link is not null && TryGetLink(link, segment, out var uri))
            {
                inlines.Add(CreateLink(segment, uri!, active));
                continue;
            }

            inlines.Add(CreateRun(segment, active));
        }
    }

    private Run CreateRun(string text, IReadOnlyList<TelegramTextEntity> entities)
    {
        var run = new Run(text);
        var types = entities.Select(entity => entity.Type).ToHashSet(StringComparer.Ordinal);
        if (types.Contains("textEntityTypeBold")) run.FontWeight = Avalonia.Media.FontWeight.Bold;
        else if (types.Contains("textEntityTypeSemibold")) run.FontWeight = Avalonia.Media.FontWeight.SemiBold;

        if (types.Contains("textEntityTypeItalic") || types.Contains("textEntityTypeBlockQuote")
            || types.Contains("textEntityTypeExpandableBlockQuote"))
            run.FontStyle = Avalonia.Media.FontStyle.Italic;

        if (types.Contains("textEntityTypeUnderline")) run.TextDecorations = Avalonia.Media.TextDecorations.Underline;
        else if (types.Contains("textEntityTypeStrikethrough")) run.TextDecorations = Avalonia.Media.TextDecorations.Strikethrough;

        if (types.Contains("textEntityTypeCode") || types.Contains("textEntityTypePre") || types.Contains("textEntityTypePreCode"))
            run.FontFamily = new FontFamily("monospace");

        if (types.Any(type => type is "textEntityTypeMention" or "textEntityTypeHashtag" or "textEntityTypeCashtag" or "textEntityTypeBotCommand"))
            run.Foreground = LinkBrush;

        return run;
    }

    private Inline CreateLink(string text, Uri uri, IReadOnlyList<TelegramTextEntity> entities)
    {
        var types = entities.Select(entity => entity.Type).ToHashSet(StringComparer.Ordinal);
        var label = new TextBlock
        {
            Text = text,
            FontSize = FontSize,
            Foreground = LinkBrush,
            TextDecorations = Avalonia.Media.TextDecorations.Underline,
            FontWeight = types.Contains("textEntityTypeBold") ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal,
            FontStyle = types.Contains("textEntityTypeItalic") ? Avalonia.Media.FontStyle.Italic : Avalonia.Media.FontStyle.Normal
        };
        var button = new HyperlinkButton
        {
            NavigateUri = uri,
            Content = label,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        return new InlineUIContainer(button);
    }

    private Inline CreateSpoiler(string text)
    {
        var label = new TextBlock
        {
            Text = new string('•', Math.Clamp(text.Length, 4, 18)),
            FontSize = FontSize,
            Foreground = Foreground
        };
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(3, 0),
            Margin = new Thickness(0),
            Background = new SolidColorBrush(Color.Parse(ThemeMap.Map("#40556A"))),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        button.Click += (_, _) =>
        {
            label.Text = text;
            label.Foreground = Foreground;
            button.Background = Brushes.Transparent;
        };
        return new InlineUIContainer(button);
    }

    private static bool TryGetLink(TelegramTextEntity entity, string visibleText, out Uri? uri)
    {
        uri = null;
        string value;
        switch (entity.Type)
        {
            case "textEntityTypeTextUrl":
                value = entity.Argument;
                break;
            case "textEntityTypeUrl":
                value = visibleText;
                break;
            case "textEntityTypeEmailAddress":
                value = "mailto:" + visibleText;
                break;
            case "textEntityTypePhoneNumber":
                value = "tel:" + visibleText;
                break;
            case "textEntityTypeMentionName":
                value = long.TryParse(entity.Argument, out var userId) && userId > 0
                    ? "tg://user?id=" + userId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : string.Empty;
                break;
            default:
                return false;
        }

        value = value.Trim();
        if (value.Length == 0) return false;
        if (entity.Type == "textEntityTypeUrl"
            && !value.Contains("://", StringComparison.Ordinal)
            && !value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var candidate)) return false;
        if (candidate.Scheme is not ("http" or "https" or "mailto" or "tel" or "tg")) return false;
        uri = candidate;
        return true;
    }
}
