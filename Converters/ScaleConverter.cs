using System.Globalization;
using System.Windows.Data;

namespace D365EntitySqlGenerator.Converters;

/// <summary>
/// Multiplies a number by the converter parameter. Keeps the texts that are smaller or larger than the window font
/// (the muted captions, the SQL editor) proportional to it instead of pinned to a fixed size, so the font multiplier
/// scales everything together.
/// </summary>
public sealed class ScaleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var size = value as double? ?? 12d;
        var factor = double.TryParse(parameter as string, NumberStyles.Float,
                                     CultureInfo.InvariantCulture, out var f) ? f : 1d;

        return size * factor;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
