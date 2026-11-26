using System.IO;
using System.Windows;
using System.Windows.Threading;
using EventStudio.App.Services;
using EventStudio.App.ViewModels;
using EventStudio.App.Views;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Core.Settings;
using EventStudio.Data;
using EventStudio.Media;
using EventStudio.Media.Devices;
using EventStudio.Media.Encoders;
using EventStudio.Media.Process;
using EventStudio.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace EventStudio.App;

public partial class App : Application
{
    private IHost? _host;
    private WebApplication? _web;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // EVENTSTUDIO_DATA lets developers/tests use a scratch data folder instead of %ProgramData%.
        var paths = new AppPaths(Environment.GetEnvironmentVariable("EVENTSTUDIO_DATA"));
        Directory.CreateDirectory(paths.LogsDir);
        Directory.CreateDirectory(paths.EventsDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", Serilog.Events.LogEventLevel.Information)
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
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddEventStudioData(paths);
        builder.Services.AddSingleton(new FfmpegLocator(settings.FfmpegPath));
        builder.Services.AddSingleton<IDeviceService, DshowDeviceService>();
        builder.Services.AddSingleton<IEncoderProbe, EncoderProbe>();
        builder.Services.AddSingleton<LivePipelineRunner>();
        builder.Services.AddSingleton<LiveSessionService>();
        builder.Services.AddSingleton<LinkService>();
        builder.Services.AddSingleton<StudioViewModel>();
        builder.Services.AddSingleton<EventsViewModel>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<MainWindow>();
        _host = builder.Build();

        try
        {
            await DatabaseSetup.InitializeAsync(
                _host.Services.GetRequiredService<IDbContextFactory<EventStudioDbContext>>(), paths.DatabaseFile,
                _host.Services.GetRequiredService<ILogger<App>>());
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Database initialisation failed");
            MessageBox.Show($"EventStudio could not open its database.\n\n{ex.Message}\n\nWhat to do: restore a backup " +
                            $"(the .bak files next to {paths.DatabaseFile}) or contact support with the log file.",
                "EventStudio", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        await _host.StartAsync();

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        var shell = _host.Services.GetRequiredService<ShellViewModel>();
        try
        {
            _web = GuestWebHost.Build(
                new WebServerOptions { HttpPort = settings.HttpPort, BusinessName = settings.BusinessName },
                b =>
                {
                    b.Services.AddSerilog();
                    b.Services.AddSingleton(_host.Services.GetRequiredService<EventService>());
                    b.Services.AddSingleton(paths);
                });
            await _web.StartAsync();
            _host.Services.GetRequiredService<LiveSessionService>().Notifier = _web.Services.GetRequiredService<IGuestNotifier>();
            Log.Information("Web server listening on port {Port}", settings.HttpPort);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            Log.Error(ex, "Web server failed to start");
            shell.Studio.ReportError($"The web server could not start on port {settings.HttpPort}.",
                "Another program may be using that port. Close it, or change HttpPort in settings.json, then restart EventStudio.");
        }

        await shell.InitializeAsync();

        // Automation: "--self-test" (test pattern) or "--self-test=camera" creates a test event and goes live on its own;
        // "--self-test-end-after=N" ends it after N seconds. Used by the Windows E2E workflow.
        var selfTest = e.Args.FirstOrDefault(a => a.StartsWith("--self-test", StringComparison.OrdinalIgnoreCase) && !a.Contains("-end-after"));
        if (selfTest is not null)
        {
            var endAfter = e.Args.Select(a => a.StartsWith("--self-test-end-after=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a.Split('=')[1], out var n) ? n : (int?)null).FirstOrDefault(x => x is not null);
            Log.Information("Self-test requested: {Arg} (end after {EndAfter}s)", selfTest, endAfter);
            await shell.RunSelfTestAsync(selfTest.EndsWith("=camera", StringComparison.OrdinalIgnoreCase), endAfter);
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
                // Stop FFmpeg cleanly but leave the event Live: on next start the operator can resume (FR-OPS-04).
                await _host.Services.GetRequiredService<LivePipelineRunner>().StopAsync(endPlaylist: false);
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
