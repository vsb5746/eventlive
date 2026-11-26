using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace EventStudio.App.Views;

/// <summary>True when the bound int equals the parameter (sidebar radio buttons ↔ SelectedTab).</summary>
public sealed class IndexEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var eq = value is int i && int.TryParse(parameter as string, out var p) && i == p;
        return targetType == typeof(Visibility) ? (eq ? Visibility.Visible : Visibility.Collapsed) : eq;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && int.TryParse(parameter as string, out var p) ? p : Binding.DoNothing;
}
