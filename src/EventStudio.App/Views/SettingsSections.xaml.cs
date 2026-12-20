using System.Windows;
using System.Windows.Controls;

namespace EventStudio.App.Views;

/// <summary>Settings content, also shown section-by-section in the setup wizard.</summary>
public partial class SettingsSections : UserControl
{
    public SettingsSections() => InitializeComponent();

    /// <summary>Shows only one named section (wizard steps) or everything (null).</summary>
    public string? OnlySection
    {
        get => (string?)GetValue(OnlySectionProperty);
        set => SetValue(OnlySectionProperty, value);
    }

    public static readonly DependencyProperty OnlySectionProperty = DependencyProperty.Register(
        nameof(OnlySection), typeof(string), typeof(SettingsSections),
        new PropertyMetadata(null, (d, _) => ((SettingsSections)d).ApplySection()));

    private void ApplySection()
    {
        foreach (var (name, element) in new (string, FrameworkElement)[]
                 {
                     ("Business", BusinessSection), ("Branding", BrandingSection), ("Internet", InternetSection), ("Upload", UploadSection), ("Cloud", CloudSection), ("Control page", ControlSection), ("Updates", UpdatesSection),
                     ("Storage", StorageSection), ("Backup", BackupSection), ("Advanced", AdvancedSection),
                 })
        {
            element.Visibility = OnlySection is null || OnlySection == name ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
