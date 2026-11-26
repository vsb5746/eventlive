using System.Windows;
using System.Windows.Controls;

namespace EventStudio.App.Views;

/// <summary>FR-EVT-08: deleting is irreversible — type the title to confirm; recordings need an extra tick.</summary>
public sealed class ConfirmDeleteWindow : Window
{
    private readonly TextBox _input = new() { Margin = new Thickness(0, 6, 0, 0), FontSize = 15 };
    private readonly CheckBox _recordings = new()
    {
        Content = "Also delete the master recording (the client's high-quality video)",
        Margin = new Thickness(0, 12, 0, 0),
    };

    public ConfirmDeleteWindow(string title)
    {
        Title = "Delete event";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg1");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text");

        var ok = new Button { Content = "Delete permanently", Style = (Style)Application.Current.FindResource("LiveButton"), IsEnabled = false, Margin = new Thickness(0, 0, 10, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("GhostButton"), Margin = new Thickness(0) };
        _input.TextChanged += (_, _) => ok.IsEnabled = string.Equals(_input.Text.Trim(), title.Trim(), StringComparison.Ordinal);
        ok.Click += (_, _) => DialogResult = true;

        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = "This removes the event, its private link, the live/replay video, and guest data. It cannot be undone.",
                },
                new TextBlock { Text = $"Type the event title to confirm:  {title}", Margin = new Thickness(0, 12, 0, 0), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                _input,
                _recordings,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { ok, cancel } },
            },
        };
        Loaded += (_, _) => _input.Focus();
    }

    public bool DeleteRecordings => _recordings.IsChecked == true;
}
