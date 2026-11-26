using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EventStudio.Core.Health;

namespace EventStudio.App.Views;

/// <summary>FR-LIVE-01 pre-flight checklist (+ PRIV-04 consent reminder). DialogResult true = go live.</summary>
public sealed class PreflightWindow : Window
{
    public PreflightWindow(string eventTitle, IReadOnlyList<PreflightItem> items)
    {
        Title = "Before you go live";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg1");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text");
        FontSize = 14;

        var list = new StackPanel();
        foreach (var i in items)
        {
            list.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4),
                Foreground = i.Status == CheckStatus.Fail ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0xC1)) : (Brush)Application.Current.FindResource("Text"),
                Inlines =
                {
                    new System.Windows.Documents.Run(i.Icon + "  "),
                    new System.Windows.Documents.Run(i.Name + ": ") { FontWeight = FontWeights.SemiBold },
                    new System.Windows.Documents.Run(i.Message),
                },
            });
        }

        var canStart = HealthRules.CanStart(items);
        var overrideNeeded = HealthRules.NeedsOverride(items);
        var consent = new CheckBox
        {
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = "The host has agreed to streaming, and guests have been told (sign or announcement).",
            },
            Margin = new Thickness(0, 12, 0, 0),
        };
        var go = new Button
        {
            Content = overrideNeeded ? "Go live anyway" : "●  Go Live",
            Style = (Style)Application.Current.FindResource(overrideNeeded ? "WarnButton" : "GoButton"),
            IsEnabled = false,
            Margin = new Thickness(0, 0, 10, 0),
        };
        consent.Checked += (_, _) => go.IsEnabled = canStart;
        consent.Unchecked += (_, _) => go.IsEnabled = false;
        go.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("GhostButton"), Margin = new Thickness(0) };

        Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = eventTitle, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Quick check before guests can watch:", Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text3"), Margin = new Thickness(0, 2, 0, 8) },
                list,
                new TextBlock
                {
                    Text = canStart ? "" : "Fix the items marked ❌ above before going live.",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0xC1)), FontWeight = FontWeights.SemiBold,
                    Visibility = canStart ? Visibility.Collapsed : Visibility.Visible, Margin = new Thickness(0, 8, 0, 0),
                },
                consent,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { go, cancel } },
            },
        };
    }
}
