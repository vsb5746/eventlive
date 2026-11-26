using System.IO;
using System.Windows;
using System.Windows.Threading;
using EventStudio.App.ViewModels;
using EventStudio.App.Views;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Core.Settings;
using EventStudio.Media;
using EventStudio.Media.Devices;
using EventStudio.Media.Encoders;
using EventStudio.Media.Process;
using EventStudio.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace EventStudio.App;

public partial class App : Application
{
    private IHost? _host;
    private WebApplication? _web;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // EVENTSTUDIO_DATA lets developers use a scratch data folder instead of %ProgramData%.
        var paths = new AppPaths(Environment.GetEnvironmentVariable("EVENTSTUDIO_DATA"));
        Directory.CreateDirectory(paths.LogsDir);
        Directory.CreateDirectory(paths.EventsDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.File(Path.Combine(paths.LogsDir, "app-.log"), rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30, shared: true) // FR-OPS-01
            .CreateLogger();
        Log.Information("EventStudio {Version} starting. Data folder: {DataRoot}",
            typeof(App).Assembly.GetName().Version, paths.DataRoot);

        DispatcherUnhandledException += OnUnhandledException;

        var store = new SettingsStore(paths.SettingsFile);
        var settings = store.Load();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSerilog();
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(new FfmpegLocator(settings.FfmpegPath));
        builder.Services.AddSingleton<IDeviceService, DshowDeviceService>();
        builder.Services.AddSingleton<IEncoderProbe, EncoderProbe>();
        builder.Services.AddSingleton<LivePipelineRunner>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<MainWindow>();
        _host = builder.Build();
        await _host.StartAsync();

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        var vm = _host.Services.GetRequiredService<MainViewModel>();
        try
        {
            _web = GuestWebHost.Build(
                new WebServerOptions { HttpPort = settings.HttpPort, EventsDir = paths.EventsDir },
                b => b.Services.AddSerilog());
            await _web.StartAsync();
            Log.Information("Web server listening on port {Port}", settings.HttpPort);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            Log.Error(ex, "Web server failed to start");
            vm.ReportError($"The web server could not start on port {settings.HttpPort}.",
                "Another program may be using that port. Close it, or change HttpPort in settings.json, then restart EventStudio.");
        }

        await vm.InitializeAsync();

        // Automation: "--self-test" (test pattern) or "--self-test=camera" (first camera) goes live on its own.
        // Used by the Windows E2E workflow and handy for checking a new PC without a camera.
        var selfTest = e.Args.FirstOrDefault(a => a.StartsWith("--self-test", StringComparison.OrdinalIgnoreCase));
        if (selfTest is not null)
        {
            Log.Information("Self-test requested: {Arg}", selfTest);
            await vm.StartSelfTestAsync(useCamera: selfTest.EndsWith("=camera", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.Exception, "Unhandled UI exception");
        MessageBox.Show(
            $"Something went wrong: {e.Exception.Message}\n\nWhat to do: the details are saved in the logs folder. " +
            "If you were live, check the stream on your phone.",
            "EventStudio", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host is not null)
            {
                await _host.Services.GetRequiredService<LivePipelineRunner>().StopAsync();
                await _host.StopAsync(TimeSpan.FromSeconds(5));
                _host.Dispose();
            }
            if (_web is not null)
            {
                await _web.StopAsync();
                await _web.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during shutdown");
        }
        finally
        {
            await Log.CloseAndFlushAsync();
            base.OnExit(e);
        }
    }
}
