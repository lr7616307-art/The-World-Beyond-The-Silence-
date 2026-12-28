using Avalonia.Data.Converters;
using Avalonia.Media;
using System.Globalization;

namespace Libation.Mobile.UI.Converters;

/// <summary>Maps audiobook listening state to a restrained status background color.</summary>
public sealed class ListeningStatusBackgroundConverter : IValueConverter
{
    public static ListeningStatusBackgroundConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value?.ToString() switch
        {
            "Finished" => Brush.Parse(ThemeMap.Map("#2EAD65")),
            "In progress" => Brush.Parse(ThemeMap.Map("#C63E46")),
            _ => Brush.Parse(ThemeMap.Map("#C17A18"))
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Listening status colors are one-way.");
}
