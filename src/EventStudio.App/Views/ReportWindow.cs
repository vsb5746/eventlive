using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using EventStudio.Core.Events;

namespace EventStudio.App.Views;

/// <summary>FR-EVT-09: post-event summary with "Export" (CSV + printable HTML report + chat TXT/CSV).</summary>
public sealed class ReportWindow : Window
{
    public ReportWindow(EventReport r, LiveEvent e, Func<Task<string>> export)
    {
        Title = "Event report – " + r.Title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg1");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text");
        FontSize = 14;

        static string D(TimeSpan t) => $"{(int)t.TotalHours}h {t.Minutes:00}m";
        var rows = new (string, string)[]
        {
            ("Scheduled", EventText.FormatWhen(e)),
            ("Live for", D(r.LiveDuration)),
            ("Peak viewers (at once)", r.PeakViewers.ToString(CultureInfo.CurrentCulture)),
            ("Total viewers", r.TotalViewers.ToString(CultureInfo.CurrentCulture)),
            ("Total watch time", D(r.TotalWatchTime)),
            ("Chat messages", r.ChatMessages.ToString(CultureInfo.CurrentCulture)),
            ("Stream interruptions", r.Incidents.ToString(CultureInfo.CurrentCulture)),
        };
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = rows[i].Item1, Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text3"), Margin = new Thickness(0, 3, 0, 3) };
            var v = new TextBlock { Text = rows[i].Item2, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
            Grid.SetRow(k, i);
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
        }

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var exportBtn = new Button { Content = "Export report and chat…", Style = (Style)Application.Current.FindResource("PrimaryButton"), Margin = new Thickness(0, 0, 10, 0) };
        exportBtn.Click += async (_, _) =>
        {
            exportBtn.IsEnabled = false;
            var dir = await export();
            status.Text = "Saved report.csv, report.html (open it and print to PDF), chat.txt and chat.csv.";
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            exportBtn.IsEnabled = true;
        };
        var close = new Button { Content = "Close", IsCancel = true, Style = (Style)Application.Current.FindResource("GhostButton"), Margin = new Thickness(0) };

        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = r.Title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                grid,
                status,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { exportBtn, close } },
            },
        };
    }
}
