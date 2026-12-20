using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using EventStudio.App.Services;
using EventStudio.App.ViewModels;
using EventStudio.App.Views;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Core.Networking;
using EventStudio.Core.Security;
using EventStudio.Core.Settings;
using EventStudio.Data;
using EventStudio.Media;
using EventStudio.Media.Devices;
using EventStudio.Media.Encoders;
using EventStudio.Media.Process;
using EventStudio.Network;
using EventStudio.Network.Acme;
using EventStudio.Network.Upnp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace EventStudio.App;

public partial class App : Application
{
    private IHost? _host;
    private readonly CancellationTokenSource _updates = new();
    private AppPaths? _paths;
    private Mutex? _instance;

    /// <summary>
    /// One EventStudio per data folder (D-056): a second copy can't open the web ports and used to stop the first
    /// copy's phone relay. Opening EventStudio again brings the running window to the front instead.
    /// </summary>
    private bool TakeSingleInstance(AppPaths paths)
    {
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(paths.DataRoot.ToUpperInvariant())))[..16];
        _instance = new Mutex(initiallyOwned: true, $@"Global\EventStudio-{id}", out var first);
        var activateName = $@"Local\EventStudio-{id}-activate";
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(activateName, out var other)) { other.Set(); other.Dispose(); }
            else MessageBox.Show("EventStudio is already running (possibly for another Windows user on this PC).",
                "EventStudio", MessageBoxButton.OK, MessageBoxImage.Information);
            _instance.Dispose();
            _instance = null;
            return false;
        }
        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, activateName);
        var waiter = new Thread(() =>
        {
            while (activate.WaitOne())
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is not { } w) return;
                    w.Show();
                    if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                    w.Activate();
                    w.Topmost = true;  // bring it in front of other windows, then behave normally again
                    w.Topmost = false;
                    w.Focus();
                });
            }
        }) { IsBackground = true, Name = "single-instance" };
        waiter.Start();
        return true;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // EVENTSTUDIO_DATA lets developers/tests use a scratch data folder instead of %ProgramData%.
        var dataOverride = Environment.GetEnvironmentVariable("EVENTSTUDIO_DATA");
        var paths = new AppPaths(string.IsNullOrWhiteSpace(dataOverride) ? AppPaths.ResolveDefaultDataRoot() : dataOverride);
        Directory.CreateDirectory(paths.LogsDir);
        Directory.CreateDirectory(paths.EventsDir);
        if (!TakeSingleInstance(paths))
        {
            Shutdown(0);
            return;
        }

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

        // No graphics acceleration (RenderCapability tier < 2, e.g. basic display driver or a VM) or a Remote Desktop
        // session: WPF draws on the CPU (and RDP sends every frame), which competes with video encoding. Low-power UI:
        // animations at 10 fps, preview at 5 fps (UiPerformance, D-039/D-047).
        var softwareRendering = (System.Windows.Media.RenderCapability.Tier >> 16) < 2;
        UiPerformance.LowPower = softwareRendering || SystemParameters.IsRemoteSession;
        // Remote Desktop can connect or disconnect while the app runs: the preview rate follows (animations keep the
        // start-up setting — WPF only allows it to be set once).
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, _) =>
            UiPerformance.LowPower = softwareRendering || SystemParameters.IsRemoteSession;
        if (UiPerformance.LowPower)
        {
            System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata { DefaultValue = 10 });
            Log.Information("Low-power UI (software rendering: {Software}, remote session: {Remote})",
                softwareRendering, SystemParameters.IsRemoteSession);
        }

        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => OnFatal(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };
        _paths = paths;

        // FR-OPS-03: a restore chosen in Settings is applied now, before anything opens the database.
        if (BackupService.ApplyPendingRestore(paths)) Log.Information("Backup restored from staging");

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
        // Phone camera video over WebRTC via the bundled MediaMTX (FR-PHONE-03, D-050).
        builder.Services.AddSingleton(new EventStudio.Media.Phone.MediaMtxLocator());
        builder.Services.AddSingleton<EventStudio.Media.Phone.PhoneRelay>();
        builder.Services.AddSingleton<EventStudio.Core.Phone.IPhoneRelay>(sp => sp.GetRequiredService<EventStudio.Media.Phone.PhoneRelay>());
        builder.Services.AddSingleton<LivePipelineRunner>();
        builder.Services.AddSingleton<LiveSessionService>();
        // D-111: Go live, pause and End for both the Studio and the paired phone.
        builder.Services.AddSingleton<LiveControl>();
        builder.Services.AddSingleton<EventStudio.Core.Phone.IPhoneCameraController>(sp => sp.GetRequiredService<LiveControl>());
        // D-065: cloud delivery (R2). Settings are read on every use, so Settings → Save applies at the next Go Live.
        builder.Services.AddSingleton(sp =>
        {
            var secrets = sp.GetRequiredService<ISecretStore>();
            return new EventStudio.Media.Cloud.CloudMirror(new HttpClient { Timeout = TimeSpan.FromSeconds(20) }, paths, secrets,
                () => CloudConfig(settings, secrets), TimeProvider.System, sp.GetRequiredService<ILogger<EventStudio.Media.Cloud.CloudMirror>>())
            {
                OffReason = () => EventStudio.Core.Media.CloudDeliveryConfig.WhyOff(settings.CloudDelivery, settings.CloudUploadUrl,
                    settings.CloudMediaUrl, CloudKey(secrets)),
            };
        });
        // D-079: a copy of the log files in a private R2 bucket (logs Worker), for review without copying them off the PC.
        builder.Services.AddSingleton(sp =>
        {
            var secrets = sp.GetRequiredService<ISecretStore>();
            return new EventStudio.Media.Cloud.LogShipper(paths.LogsDir, () => LogTarget(settings, secrets),
                new HttpClient { Timeout = TimeSpan.FromSeconds(90) }, sp.GetRequiredService<ILogger<EventStudio.Media.Cloud.LogShipper>>());
        });
        builder.Services.AddSingleton<AcmeChallengeStore>();
        builder.Services.AddSingleton<ReachabilityProbe>();
        builder.Services.AddSingleton(sp => new CertificateService(paths, sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<AcmeChallengeStore>(), new HttpClient { Timeout = TimeSpan.FromSeconds(60) },
            TimeProvider.System, sp.GetRequiredService<ILogger<CertificateService>>()));
        builder.Services.AddSingleton(sp => new NetworkCheckService(
            new UpnpClient(new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, sp.GetRequiredService<ILogger<UpnpClient>>()),
            sp.GetRequiredService<ILogger<NetworkCheckService>>()));
        builder.Services.AddSingleton(sp => new EventStudio.Web.Engagement.ChatService(sp.GetRequiredService<EngagementStore>(),
            sp.GetRequiredService<EventService>(), TimeProvider.System) { WordFilter = () => settings.ChatWordFilter });
        builder.Services.AddSingleton<EventStudio.Web.Engagement.ViewerTracker>();
        builder.Services.AddSingleton<EventStudio.Web.Engagement.GuestPlaybackTracker>(); // D-086/D-088, shared with the Studio
        // D-139: EventStudio updating itself from its GitHub releases (Settings and the control page: Update now).
        builder.Services.AddSingleton<WindowsUpdateInstaller>();
        builder.Services.AddSingleton(sp => new EventStudio.Network.Updates.AppUpdater(
            new HttpClient { Timeout = TimeSpan.FromMinutes(15) },
            new EventStudio.Network.Updates.AppUpdaterOptions
            {
                CurrentVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                UpdateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EventStudio", "update"),
            },
            sp.GetRequiredService<WindowsUpdateInstaller>(),
            ct => UpdateContextAsync(sp.GetRequiredService<EventService>(), sp.GetRequiredService<EventStudio.Core.Phone.IPhoneRelay>(), ct),
            () => settings.AutoUpdate, TimeProvider.System, sp.GetRequiredService<ILogger<EventStudio.Network.Updates.AppUpdater>>()));
        builder.Services.AddSingleton<EventStudio.Core.Updates.IAppUpdater>(sp => sp.GetRequiredService<EventStudio.Network.Updates.AppUpdater>());
        builder.Services.AddSingleton<WebHostController>();
        // D-117: the guest site on Cloudflare, kept in step with this PC.
        builder.Services.AddSingleton(sp =>
        {
            var secrets = sp.GetRequiredService<ISecretStore>();
            var links = sp.GetRequiredService<LinkService>();
            return new EventStudio.Web.GuestSite.GuestSiteSync(
                new EventStudio.Web.GuestSite.GuestSiteClient(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }),
                sp.GetRequiredService<EventService>(), sp.GetRequiredService<EngagementStore>(),
                sp.GetRequiredService<EventStudio.Web.Engagement.ChatService>(), sp.GetRequiredService<EventStudio.Web.Engagement.ViewerTracker>(),
                sp.GetRequiredService<EventStudio.Web.Engagement.GuestPlaybackTracker>(), sp.GetRequiredService<EventStudio.Media.Cloud.CloudMirror>(),
                paths, TimeProvider.System, sp.GetRequiredService<ILogger<EventStudio.Web.GuestSite.GuestSiteSync>>(),
                new EventStudio.Web.GuestSite.GuestSiteSettings
                {
                    Target = () => GuestSite(settings, secrets),
                    PcOrigin = () => links.PublicOrigin,
                    BusinessName = () => settings.BusinessName,
                    LogoPath = () => settings.LogoFile is { } logo ? Path.Combine(paths.DataRoot, "assets", logo) : null,
                    Words = () => settings.ChatWordFilter,
                });
        });
        builder.Services.AddSingleton<DiagnosticsBundle>();
        builder.Services.AddSingleton<ModerationViewModel>();
        builder.Services.AddSingleton<LinkService>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddTransient<SetupWizardViewModel>();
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
        {
            // D-056: with the phone as the source, self-healing waits for the phone instead of retrying FFmpeg, and a
            // stall with the phone still connected asks the phone to restart its camera.
            var live = _host.Services.GetRequiredService<LiveSessionService>();
            var relay = _host.Services.GetRequiredService<EventStudio.Media.Phone.PhoneRelay>();
            // D-081: "ready" means video is arriving, not just a connection.
            live.SourceReady = kind => kind != EventStudio.Core.Media.SourceKind.Phone
                || EventStudio.Media.Phone.PhoneRelay.SendingVideo(relay.Status, DateTimeOffset.UtcNow);
            // D-096: a start with the phone already sending gets 8 s to its first picture, then a camera restart.
            live.SourceWarm = kind => kind == EventStudio.Core.Media.SourceKind.Phone
                && EventStudio.Media.Phone.PhoneRelay.Warm(relay.Status, DateTimeOffset.UtcNow);
            live.SourceStalled += (_, kind, warmStartFailed) =>
            {
                if (kind == EventStudio.Core.Media.SourceKind.Phone) relay.OnPipelineStalled(warmStartFailed);
            };
            // D-121: every (re)start reads the phone on air; when that changes, a running pipeline moves to it.
            live.ResolveSource = s => s.Kind == EventStudio.Core.Media.SourceKind.Phone ? s with { Url = relay.ReadUrl } : s;
            relay.ActiveChanged += live.SourceSwitched;
            var phoneSession = relay.Status.ConnectedAt;
            relay.StatusChanged += () =>
            {
                // D-082: a new phone session starts healing afresh (no leftover back-off); else D-073: restart when it's back.
                var session = relay.Status.ConnectedAt;
                if (relay.Status.Connected && session is not null && session != phoneSession) live.SourceReconnected();
                else live.SourceMayBeReady();
                phoneSession = session;
            };
            var cloud = _host.Services.GetRequiredService<EventStudio.Media.Cloud.CloudMirror>(); // D-065
            live.Mirror = cloud;
            // Cloud usable or not any more: guests re-check /info and move to the PC or back to the cloud.
            cloud.UsableChanged += id => _ = live.Notifier.EventStateChangedAsync(id, EventStudio.Core.Events.EventState.Live);
        }
        _host.Services.GetRequiredService<EventStudio.Media.Cloud.LogShipper>().Start(); // D-079
        _host.Services.GetRequiredService<EventStudio.Web.GuestSite.GuestSiteSync>().Start(); // D-117
        _ = RunRetentionLoopAsync(_host.Services.GetRequiredService<RetentionService>());
        _ = _host.Services.GetRequiredService<EventStudio.Network.Updates.AppUpdater>().RunAsync(_updates.Token); // D-139

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        var shell = _host.Services.GetRequiredService<ShellViewModel>();
        var web = _host.Services.GetRequiredService<WebHostController>();
        await web.StartAsync();
        if (web.LastError is { } webError)
        {
            shell.Studio.ReportError(webError, "Close the other program, or change the ports in Settings → Advanced, then restart EventStudio.");
        }

        // SEC-10: FFmpeg must match the hash recorded when it was packaged.
        var integrity = FfmpegIntegrity.Verify(_host.Services.GetRequiredService<FfmpegLocator>().FindFfmpeg());
        Log.Information("FFmpeg integrity: {Result}", integrity);
        if (integrity == IntegrityResult.Mismatch)
        {
            shell.Studio.ReportError("The video component (ffmpeg.exe) has been changed since EventStudio was installed.",
                "Reinstall EventStudio. If antivirus software reported something, tell your support person.");
        }

        await shell.InitializeAsync();

        // Automation: "--self-test" (test pattern) or "--self-test=camera" creates a test event and goes live on its own;
        // "--self-test=phone" creates one and a phone pairing link for the E2E script (FR-PHONE);
        // "--self-test-end-after=N" ends it after N seconds. Used by the Windows E2E workflow.
        var selfTest = e.Args.FirstOrDefault(a => a.StartsWith("--self-test", StringComparison.OrdinalIgnoreCase) && !a.Contains("-end-after"));
        if (selfTest is not null)
        {
            var endAfter = e.Args.Select(a => a.StartsWith("--self-test-end-after=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a.Split('=')[1], out var n) ? n : (int?)null).FirstOrDefault(x => x is not null);
            Log.Information("Self-test requested: {Arg} (end after {EndAfter}s)", selfTest, endAfter);
            if (selfTest.EndsWith("=phone", StringComparison.OrdinalIgnoreCase))
            {
                // The E2E script plays the phone: it opens the pairing link with a fake camera and presses Go Live.
                await shell.PreparePhoneSelfTestAsync(_host.Services.GetRequiredService<WebHostController>());
            }
            else
            {
                await shell.RunSelfTestAsync(selfTest.EndsWith("=camera", StringComparison.OrdinalIgnoreCase), endAfter);
            }
        }
        else if (LiveSessionService.ReadMarker(paths) is { ClosedByOperator: false } marker && shell.Studio.InterruptedEvent?.Id == marker.EventId)
        {
            await shell.Studio.AutoResumeAsync(marker); // FR-OPS-04: crash / power cut while live
        }
        else if (!settings.SetupCompleted || e.Args.Any(a => a.StartsWith("--setup-step=", StringComparison.OrdinalIgnoreCase)))
        {
            // FR-SETUP: first launch. "--setup-step=N" opens step N (1-based) — used for E2E screenshots.
            var step = e.Args.Select(a => a.StartsWith("--setup-step=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(a.Split('=')[1], out var n) ? n - 1 : (int?)null).FirstOrDefault(x => x is not null) ?? 0;
            await shell.RunSetupWizardAsync(window, step);
        }
    }

    /// <summary>D-065: the cloud delivery settings, or null while it is off or not fully set up.</summary>
    internal static EventStudio.Core.Media.CloudDeliveryConfig? CloudConfig(AppSettings settings, ISecretStore secrets) =>
        settings.CloudDelivery
            ? EventStudio.Core.Media.CloudDeliveryConfig.From(true, settings.CloudUploadUrl, settings.CloudMediaUrl, CloudKey(secrets))
            : null;

    /// <summary>D-079: where log copies go — the logs Worker with the cloud upload key — or null while not set up.</summary>
    internal static EventStudio.Media.Cloud.LogShipTarget? LogTarget(AppSettings settings, ISecretStore secrets) =>
        EventStudio.Core.Media.CloudDeliveryConfig.TryHttps(settings.CloudLogsUrl, out var url) && CloudKey(secrets) is { Length: > 0 } key
            ? new EventStudio.Media.Cloud.LogShipTarget(url, key)
            : null;

    /// <summary>D-117: the guest site, or null while its address or the upload key is missing.</summary>
    internal static EventStudio.Web.GuestSite.GuestSiteTarget? GuestSite(AppSettings settings, ISecretStore secrets) =>
        EventStudio.Web.GuestSite.GuestSiteTarget.From(settings.GuestSiteUrl, CloudKey(secrets));

    /// <summary>D-139: what an update must wait for: an event on air, a phone camera connected, the next event's start.</summary>
    internal static async Task<EventStudio.Core.Updates.UpdateContext> UpdateContextAsync(EventService events,
        EventStudio.Core.Phone.IPhoneRelay relay, CancellationToken ct)
    {
        var onAir = await events.GetOnAirAsync(ct) is not null;
        var next = (await events.ListAsync(EventFilter.All, null, ct))
            .Where(e => (e.State is EventState.Draft or EventState.Scheduled) && e.StartsAtUtc.AddMinutes(e.DurationMin) > DateTime.UtcNow)
            .Select(e => (DateTime?)DateTime.SpecifyKind(e.StartsAtUtc, DateTimeKind.Utc)).Min();
        var feeds = relay.Feeds;
        return new(onAir, feeds.Main.Connected || feeds.Backup.Connected, next);
    }

    private static string CloudKey(ISecretStore secrets) =>
        System.Text.Encoding.UTF8.GetString(secrets.GetOrCreate(EventStudio.Media.Cloud.CloudMirror.UploadKeySecret, () => []));

    /// <summary>Daily housekeeping (FR-REC-04, PRIV-01/03): at startup, then every 24 hours.</summary>
    private static async Task RunRetentionLoopAsync(RetentionService retention)
    {
        while (true)
        {
            try
            {
                var r = await retention.RunAsync();
                Log.Information("Retention: {Replays} replays expired, {Ips} IP hashes cleared, {Files} old files removed",
                    r.ReplaysExpired, r.ViewerIpsCleared, r.OldFilesDeleted);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Retention job failed");
            }
            await Task.Delay(TimeSpan.FromHours(24));
        }
    }

    /// <summary>FR-OPS-04: crash report file + offer to restart (a live event resumes automatically on restart).</summary>
    private void OnFatal(Exception? ex)
    {
        var report = WriteCrashReport(ex);
        Log.Fatal(ex, "Fatal error; crash report {Report}", report);
        Log.CloseAndFlush();
        var answer = MessageBox.Show(
            "EventStudio hit a serious error and has to close.\n\nWhat to do: press Yes to restart it now. " +
            "If you were live, the stream continues automatically after the restart.\n\nA crash report was saved to:\n" + report,
            "EventStudio", MessageBoxButton.YesNo, MessageBoxImage.Error);
        if (answer == MessageBoxResult.Yes && Environment.ProcessPath is { } exe)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        }
    }

    private string WriteCrashReport(Exception? ex)
    {
        try
        {
            var dir = _paths?.LogsDir ?? Path.GetTempPath();
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(file, $"EventStudio {typeof(App).Assembly.GetName().Version}\n{DateTime.Now:O}\n" +
                                    $"{Environment.OSVersion} / .NET {Environment.Version}\n\n{ex}");
            return file;
        }
        catch (IOException)
        {
            return "(could not write crash report)";
        }
    }

    private readonly HashSet<string> _shownUiErrors = [];

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true; // a UI error must never take the stream or the guest web server down
        Log.Error(e.Exception, "Unhandled UI exception");
        // Show each kind of error once per session; repeats (e.g. on every mouse move) only go to the log.
        if (!_shownUiErrors.Add(e.Exception.GetType().FullName + ": " + e.Exception.Message)) return;
        WriteCrashReport(e.Exception);
        MessageBox.Show(
            $"Something went wrong: {e.Exception.Message}\n\nWhat to do: the details are saved in the logs folder. " +
            "If you were live, check the stream on your phone.",
            "EventStudio", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host is not null)
            {
                await _updates.CancelAsync(); // D-139: no update check or download during shutdown
                // Stop FFmpeg cleanly but leave the event Live: on next start the operator can resume (FR-OPS-04).
                await _host.Services.GetRequiredService<LiveSessionService>().SuspendForShutdownAsync();
                await _host.Services.GetRequiredService<WebHostController>().StopAsync();
                // Stop the phone relay explicitly (the job object also ends it if anything below fails, D-056).
                await _host.Services.GetRequiredService<EventStudio.Media.Phone.PhoneRelay>().DisposeAsync();
                // D-079: the last minutes of the log (the shutdown itself) go to the cloud copy too; a few seconds at most.
                using (var last = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    try { await _host.Services.GetRequiredService<EventStudio.Media.Cloud.LogShipper>().ShipOnceAsync(last.Token); }
                    catch (OperationCanceledException) { /* offline or slow: the next start sends it */ }
                }
                await _host.StopAsync(TimeSpan.FromSeconds(5));
                // Async: some services (the phone relay) only support asynchronous disposal.
                if (_host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync(); else _host.Dispose();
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
