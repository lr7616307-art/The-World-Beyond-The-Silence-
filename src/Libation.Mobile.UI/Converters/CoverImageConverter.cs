using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using System.Collections.Concurrent;
using System.Globalization;

namespace Libation.Mobile.UI.Converters;

/// <summary>Loads app-managed local cover art for Avalonia image bindings.</summary>
public sealed class CoverImageConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, Bitmap> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Covers are decoded at the size they are shown. Decoding every cover at full size on the UI
    /// thread made start-up and the library page slow. The parameter is the target width in pixels.
    /// </summary>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        var width = parameter switch
        {
            int number => number,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 192
        };
        width = Math.Clamp(width, 48, 1024);

        try
        {
            var fullPath = Path.GetFullPath(path);
            return Cache.GetOrAdd($"{fullPath}|{width}", static (key, state) =>
            {
                using var stream = File.OpenRead(state.path);
                return Bitmap.DecodeToWidth(stream, state.width, BitmapInterpolationMode.MediumQuality);
            }, (path: fullPath, width));
        }
        catch (Exception)
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Cover artwork bindings are one-way.");
}

/// <summary>Shows the image only while its local cover file exists.</summary>
public sealed class CoverImageVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string path && !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Cover artwork visibility bindings are one-way.");
}

/// <summary>Maps audiobook listening state to a restrained status background color.</summary>
public sealed class ListeningStatusBackgroundConverter : IValueConverter
{
    public static ListeningStatusBackgroundConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value?.ToString() switch
        {
            "Finished" => Avalonia.Media.Brush.Parse("#2EAD65"),
            "In progress" => Avalonia.Media.Brush.Parse("#C63E46"),
            _ => Avalonia.Media.Brush.Parse("#C17A18")
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("Listening status colors are one-way.");
}
