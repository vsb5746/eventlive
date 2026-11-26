using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using EventStudio.App.ViewModels;

namespace EventStudio.App.Views;

public partial class MainWindow : Window
{
    private const int WmDeviceChange = 0x0219;
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _deviceDebounce;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        // Plug/unplug produces a burst of messages; refresh once things settle (FR-SRC-01).
        _deviceDebounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _deviceDebounce.Tick += (_, _) =>
        {
            _deviceDebounce.Stop();
            _vm.OnDevicesChanged();
        };

        // Null-aware visibility (the built-in converter only handles bool).
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.ErrorMessage) or nameof(MainViewModel.PreviewImage)) UpdateVisibility();
        };
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        ErrorBanner.Visibility = string.IsNullOrEmpty(_vm.ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;
        PreviewHint.Visibility = _vm.PreviewImage is null ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange)
        {
            _deviceDebounce.Stop();
            _deviceDebounce.Start();
        }
        return IntPtr.Zero;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // §13 tray rule: quitting while live needs confirmation.
        if (_vm.IsLive &&
            MessageBox.Show(this, "You are LIVE. Closing EventStudio will end the stream for all guests.\n\nClose anyway?",
                "EventStudio", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }
}
