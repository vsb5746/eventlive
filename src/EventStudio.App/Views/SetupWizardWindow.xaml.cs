using System.Globalization;
using System.Windows;
using System.Windows.Data;
using EventStudio.App.ViewModels;

namespace EventStudio.App.Views;

public partial class SetupWizardWindow : Window
{
    public SetupWizardWindow(SetupWizardViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.Done += finished => DialogResult = finished;
    }
}

/// <summary>Visible when the bound value equals the parameter; parameter "!" inverts a bool.</summary>
public sealed class StepVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (parameter as string == "!") return value is true ? Visibility.Collapsed : Visibility.Visible;
        return Equals(value?.ToString(), parameter as string) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
