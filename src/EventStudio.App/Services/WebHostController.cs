using System.IO;
using EventStudio.Core;
using EventStudio.Core.Networking;
using EventStudio.Core.Security;
using EventStudio.Core.Settings;
using EventStudio.Data;
using EventStudio.Media;
using EventStudio.Network.Acme;
using EventStudio.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace EventStudio.App.Services;

/// <summary>
/// Owns the guest web server (§10.1) so it can be restarted when the domain/ports change (Settings → Apply).
/// LAN port always; ports 80/443 when a domain is set (FR-NET-01). Starts the certificate renewal loop (FR-NET-09).
/// </summary>
public sealed class WebHostController(
    AppSettings settings,
    AppPaths paths,
    EventService events,
    LiveSessionService live,
    CertificateService certificates,
    AcmeChallengeStore challenges,
    ReachabilityProbe probe,
    EngagementStore engagement,
    EventStudio.Web.Engagement.ChatService chat,
    EventStudio.Web.Engagement.ViewerTracker viewers,
    EventStudio.Web.Engagement.GuestPlaybackTracker playback,
    EventStudio.Media.Phone.PhoneRelay phoneRelay,
    EventStudio.Core.Phone.IPhoneCameraController phoneControls,
    EventStudio.Media.Cloud.CloudMirror cloud,
    ISecretStore secrets,
    ILogger<WebHostController> logger) : IAsyncDisposable
{
    private WebApplication? _web;
    private CancellationTokenSource? _renewal;

    public bool IsRunning => _web is not null;

    /// <summary>Phone camera pairing of the running web server (FR-PHONE-01); null while it is stopped.</summary>
    public EventStudio.Web.Camera.CameraAccessService? Cameras => _web?.Services.GetService<EventStudio.Web.Camera.CameraAccessService>();

    /// <summary>Host page sign-in (D-062); null while the web server is stopped.</summary>
    public EventStudio.Web.Host.HostAccessService? Hosts => _web?.Services.GetService<EventStudio.Web.Host.HostAccessService>();
    public string? LastError { get; private set; }
    public bool InternetMode => !string.IsNullOrWhiteSpace(settings.Domain);

    public async Task StartAsync()
    {
        LastError = null;
        // Phones on mobile data reach the WebRTC media port at the domain's address (D-050); on Wi-Fi the PC's own addresses work.
        string[] publicHosts = InternetMode ? [settings.Domain!.Trim().ToLowerInvariant()] : [];
        phoneRelay.Start(publicHosts);
        phoneRelay.SetPublicHosts(publicHosts);
        // D-060: phone video falls back to the HTTPS port where the media port is blocked (domain set up = 443 in use).
        var fallback = InternetMode && settings.PhoneVideoOverHttpsPort;
        phoneRelay.SetTcpFallback(fallback ? publicHosts[0] : null, settings.PublicHttpsPort);
        certificates.Settings = new CertificateSettings(settings.Domain?.Trim().ToLowerInvariant(), settings.AcmeEmail, settings.AcmeStaging);
        certificates.LoadExisting();

        var options = new WebServerOptions
        {
            HttpPort = settings.HttpPort,
            BusinessName = settings.BusinessName,
            InternetMode = InternetMode,
            PublicHttpPort = settings.PublicHttpPort,
            PublicHttpsPort = settings.PublicHttpsPort,
            Certificate = () => certificates.Current,
            LogoPath = settings.LogoFile is { } logo ? Path.Combine(paths.DataRoot, "assets", logo) : null,
            // D-090: the control page's Worker reaches /control/* with this key, once its address is set in Settings.
            ControlKey = () => string.IsNullOrWhiteSpace(settings.ControlPageUrl) ? null : EventStudio.Web.Host.ControlEndpoints.Key(secrets),
            PhoneFallbackPort = () => settings.PhoneVideoOverHttpsPort && phoneRelay.UnavailableReason is null
                ? phoneRelay.Options.MediaPort : null,
        };
        try
        {
            var web = GuestWebHost.Build(options, b =>
            {
                b.Services.AddSerilog();
                b.Services.AddSingleton(events);
                b.Services.AddSingleton(paths);
                b.Services.AddSingleton(challenges);
                b.Services.AddSingleton(probe);
                b.Services.AddSingleton(engagement);
                b.Services.AddSingleton(chat);     // shared with the desktop moderation panel
                b.Services.AddSingleton(viewers);
                b.Services.AddSingleton(playback); // D-088: the Studio shows how many are buffering
                b.Services.AddSingleton<EventStudio.Core.Phone.IPhoneRelay>(phoneRelay); // FR-PHONE-03
                b.Services.AddSingleton(phoneControls); // FR-PHONE-04
                b.Services.AddSingleton<Core.Media.ICloudMedia>(cloud); // D-065
                b.Services.AddSingleton<Core.Media.IStreamHealthSource>(new EventStudio.Media.LiveStreamHealth(live, cloud)); // D-086
            });
            await web.StartAsync();
            _web = web;
            live.Notifier = web.Services.GetRequiredService<Core.Events.IGuestNotifier>();
            logger.LogInformation("Web server listening on {Lan}{Internet}", settings.HttpPort,
                InternetMode ? $", {settings.PublicHttpPort} and {settings.PublicHttpsPort} for {settings.Domain}" : "");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            logger.LogError(ex, "Web server failed to start");
            LastError = InternetMode
                ? $"The web server could not open ports {settings.HttpPort}, {settings.PublicHttpPort} and {settings.PublicHttpsPort}. " +
                  "Another program (Skype, IIS, another web server) may be using them."
                : $"The web server could not start on port {settings.HttpPort}. Another program may be using that port.";
            return;
        }

        if (InternetMode)
        {
            _renewal = new CancellationTokenSource();
            _ = Task.Run(() => certificates.RunRenewalLoopAsync(_renewal.Token));
        }
    }

    public async Task RestartAsync()
    {
        if (live.IsStreaming) throw new InvalidOperationException("End the live stream before changing network settings.");
        await StopAsync();
        await StartAsync();
    }

    public async Task StopAsync()
    {
        _renewal?.Cancel();
        _renewal = null;
        if (_web is { } web)
        {
            _web = null;
            await web.StopAsync();
            await web.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
