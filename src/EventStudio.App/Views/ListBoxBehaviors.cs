using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace EventStudio.App.Views;

/// <summary>Keeps a ListBox scrolled to the newest item (chat panel).</summary>
public static class ListBoxBehaviors
{
    public static readonly DependencyProperty AutoScrollProperty = DependencyProperty.RegisterAttached(
        "AutoScroll", typeof(bool), typeof(ListBoxBehaviors), new PropertyMetadata(false, OnChanged));

    public static bool GetAutoScroll(DependencyObject d) => (bool)d.GetValue(AutoScrollProperty);
    public static void SetAutoScroll(DependencyObject d, bool value) => d.SetValue(AutoScrollProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox lb || e.NewValue is not true) return;
        ((INotifyCollectionChanged)lb.Items).CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add && lb.Items.Count > 0) lb.ScrollIntoView(lb.Items[^1]);
        };
    }
}
