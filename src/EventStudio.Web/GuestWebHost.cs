using System.Security.Authentication;
using System.Threading.RateLimiting;
using EventStudio.Core.Events;
using EventStudio.Core.Networking;
using EventStudio.Core.Phone;
using EventStudio.Core.Security;
using EventStudio.Web.Camera;
using EventStudio.Web.Engagement;
using EventStudio.Web.Guest;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;

namespace EventStudio.Web;

/// <summary>
/// Builds the Kestrel web server hosted inside the desktop app (§10.1). Exposes ONLY guest routes,
/// media files, the guest hub and the paired phone camera (event-scoped live controls) — never admin functions (SEC-01).
/// The caller must register <c>EventService</c>, <c>AppPaths</c> (via <paramref name="configure"/>).
/// </summary>
public static class GuestWebHost
{
    /// <summary>Per-IP ceiling for video requests (D-072).</summary>
    internal const int MediaRequestsPerMinute = 12000;

    public static WebApplication Build(WebServerOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.ListenAnyIP(options.HttpPort);
            if (options.InternetMode)
            {
                k.ListenAnyIP(options.PublicHttpPort);
                k.ListenAnyIP(options.PublicHttpsPort, lo =>
                {
                    // D-060: phone video can fall back to this port when venue Wi-Fi blocks the media port. Runs before
                    // TLS and diverts only WebRTC connectivity checks; everything else continues to HTTPS unchanged.
                    var log = k.ApplicationServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("EventStudio.Web.PhoneTcpFallback")
                              ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
                    PhoneTcpFallback.Use(lo, options.PhoneFallbackPort, log);
                    lo.UseHttps(h =>
                    {
                        h.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13; // SEC-02
                        h.ServerCertificateSelector = (_, _) => options.Certificate();
                    });
                });
            }
            k.Limits.MaxRequestBodySize = 16 * 1024; // guests only post tiny JSON (SEC-06)
        });
        builder.Services.AddResponseCompression(o =>
        {
            // FR-WEB-09: page weight is measured as transferred bytes; hls.js is ~120 KB gzipped.
            // D-072: also over HTTPS (Internet mode), which ASP.NET Core leaves off by default. Only the static pages,
            // scripts, styles and playlists are compressed: none of them holds a secret next to text a visitor chose,
            // so compression can't leak a secret (BREACH). JSON (host page links and PINs, camera keys) stays as is.
            o.EnableForHttps = true;
            o.Providers.Add<BrotliCompressionProvider>();
            o.Providers.Add<GzipCompressionProvider>();
            o.MimeTypes = ["text/html", "text/css", "text/javascript", "application/javascript", "application/vnd.apple.mpegurl"];
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        builder.Services.AddRateLimiter(o =>
        {
            // SEC-06: generous per-IP ceiling (a household of viewers shares one IP; each fetches a segment every 2 s).
            // D-072: video (/media/, needs the event's access cookie anyway) has its own, 10× higher ceiling: one guest
            // watching from this PC makes ~60 requests a minute, and a venue's Wi-Fi or a mobile carrier puts many
            // guests behind one address — 1,200 a minute shared with everything else stopped at ~20 guests.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
                return ctx.Request.Path.StartsWithSegments("/media")
                    ? RateLimitPartition.GetFixedWindowLimiter("media " + ip,
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = MediaRequestsPerMinute, Window = TimeSpan.FromMinutes(1) })
                    : RateLimitPartition.GetFixedWindowLimiter(ip,
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 1200, Window = TimeSpan.FromMinutes(1) });
            });
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        });
        builder.Services.AddSignalR(o =>
        {
            o.MaximumReceiveMessageSize = 4 * 1024;
            o.EnableDetailedErrors = false;
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<GuestAccessService>();
        builder.Services.AddSingleton<PinAttemptLimiter>();
        builder.Services.AddSingleton<SignalRGuestNotifier>();
        builder.Services.AddSingleton<IGuestNotifier>(sp => sp.GetRequiredService<SignalRGuestNotifier>());
        builder.Services.AddSingleton<IGuestBroadcaster>(sp => sp.GetRequiredService<SignalRGuestNotifier>());
        builder.Services.AddSingleton(sp => new EventStudio.Data.EngagementStore(
            sp.GetRequiredService<EventStudio.Data.EventService>().DbFactory, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<ChatService>();
        builder.Services.AddSingleton<ViewerTracker>();
        builder.Services.AddSingleton<GuestPlaybackTracker>(); // D-086
        builder.Services.AddHostedService<GuestQualityLog>(); // D-088
        builder.Services.AddSingleton<AcmeChallengeStore>();
        builder.Services.AddSingleton<ReachabilityProbe>();
        builder.Services.AddSingleton<CameraAccessService>();
        builder.Services.AddSingleton<EventStudio.Web.Host.HostAccessService>();
        builder.Services.AddSingleton<CameraNotifier>();
        builder.Services.AddSingleton<PhonePublisher>();
        configure?.Invoke(builder);
        // The desktop app registers the real controller and the phone video sink (FR-PHONE-03/04).
        builder.Services.TryAddSingleton<IPhoneCameraController>(NullPhoneCameraController.Instance);
        builder.Services.TryAddSingleton<EventStudio.Core.Media.ICloudMedia>(EventStudio.Core.Media.NoCloudMedia.Instance); // D-065

        var app = builder.Build();
        // Chat/viewer services may be shared with the desktop app: point them at this server's SignalR hub.
        var broadcaster = app.Services.GetRequiredService<IGuestBroadcaster>();
        app.Services.GetRequiredService<ChatService>().Broadcaster = broadcaster;
        app.Services.GetRequiredService<ViewerTracker>().Broadcaster = broadcaster;
        app.Services.GetRequiredService<CameraNotifier>(); // subscribes to chat/viewers/state for the phone page
        var cloud = app.Services.GetRequiredService<EventStudio.Core.Media.ICloudMedia>();
        app.UseSecurityHeaders(() => cloud.Origin);
        if (options.InternetMode) app.UsePublicHttpRules(options);
        app.UseRateLimiter();
        app.UseResponseCompression();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) }); // SignalR (guests, phone controls)

        if (Directory.Exists(options.WebRoot))
        {
            // Only shared assets are static; guest pages go through the access checks in GuestEndpoints.
            foreach (var folder in new[] { "vendor", "assets" })
            {
                var dir = Path.Combine(options.WebRoot, folder);
                if (!Directory.Exists(dir)) continue;
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = new PhysicalFileProvider(dir),
                    RequestPath = "/" + folder,
                    // Revalidate every time (304 when unchanged): after an upgrade phones and guests get the new
                    // scripts at once instead of mixing a cached old script with a new page.
                    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
                });
            }
        }

        app.MapGet("/healthz", () => Results.Text("ok"));
        app.MapInfrastructureEndpoints();
        app.MapGuestEndpoints(options);
        app.MapHub<GuestHub>("/hubs/guest");
        app.MapCameraEndpoints(options);
        app.MapHub<CameraHub>("/hubs/camera");
        EventStudio.Web.Host.HostEndpoints.MapHostEndpoints(app, options);
        EventStudio.Web.Host.ControlEndpoints.MapControlEndpoints(app, options); // D-090
        return app;
    }
}
