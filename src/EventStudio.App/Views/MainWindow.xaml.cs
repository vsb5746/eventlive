using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using EventStudio.App.ViewModels;

namespace EventStudio.App.Views;

public partial class MainWindow : Window
{
    private const int WmDeviceChange = 0x0219;
    private readonly ShellViewModel _vm;
    private readonly DispatcherTimer _deviceDebounce;

    public MainWindow(ShellViewModel vm)
    {
        InitializeComponent();
        StateChanged += (_, _) => Services.UiPerformance.WindowVisible = WindowState != WindowState.Minimized;
        _vm = vm;
        DataContext = vm;

        // Fit small laptop screens (seen in the Windows E2E screenshots at 1024×768).
        var area = SystemParameters.WorkArea;
        if (Width > area.Width || Height > area.Height)
        {
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            WindowState = WindowState.Maximized;
        }

        SizeChanged += (_, e) => _vm.IsCompact = e.NewSize.Width < 1280;

        // Plug/unplug produces a burst of messages; refresh once things settle (FR-SRC-01).
        _deviceDebounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _deviceDebounce.Tick += (_, _) =>
        {
            _deviceDebounce.Stop();
            _vm.Studio.OnDevicesChanged();
        };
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
        // §13: quitting while live needs confirmation. The event stays Live so it can be resumed (FR-OPS-04).
        if (_vm.Studio.IsLive &&
            MessageBox.Show(this, "You are LIVE. Closing EventStudio stops the video for all guests.\n\n" +
                                  "You can resume when you open EventStudio again. Close anyway?",
                "EventStudio", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }
}
