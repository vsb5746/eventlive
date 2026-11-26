using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace EventStudio.App.Views;

/// <summary>Visible when the value is non-null / non-empty (Invert = the opposite).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var has = value is not null && (value is not string s || s.Length > 0) && (value is not bool b || b);
        return has ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
