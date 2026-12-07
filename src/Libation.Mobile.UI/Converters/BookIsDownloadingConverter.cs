using System.Globalization;
using Avalonia.Data.Converters;

namespace Libation.Mobile.UI.Converters;

/// <summary>True when the first value (a book id) equals the second (the id of the book downloading right now).</summary>
public sealed class BookIsDownloadingConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        => values.Count >= 2 && values[0] is string id && values[1] is string active
            && string.Equals(id, active, StringComparison.Ordinal);
}
