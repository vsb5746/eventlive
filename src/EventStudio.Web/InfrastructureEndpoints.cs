using System.Net;
using EventStudio.Core.Networking;
using EventStudio.Core.Security;

namespace EventStudio.Web;

/// <summary>ACME HTTP-01 challenge, HTTP→HTTPS redirect + HSTS (SEC-02), and the reachability test (FR-NET-05).</summary>
internal static class InfrastructureEndpoints
{
    public const string ChallengePrefix = "/.well-known/acme-challenge/";

    /// <summary>
    /// Port 80 only serves ACME challenges; everything else is redirected to HTTPS (or, before the first
    /// certificate exists, answered with a plain "being set up" message). HTTPS responses get HSTS.
    /// </summary>
    public static IApplicationBuilder UsePublicHttpRules(this IApplicationBuilder app, WebServerOptions options) => app.Use(async (ctx, next) =>
    {
        if (ctx.Request.IsHttps)
        {
            ctx.Response.Headers.StrictTransportSecurity = "max-age=15552000"; // 180 days, no preload
            await next();
            return;
        }
        if (ctx.Connection.LocalPort != options.PublicHttpPort || ctx.Request.Path.StartsWithSegments("/.well-known/acme-challenge"))
        {
            await next();
            return;
        }
        if (options.Certificate() is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.Headers.RetryAfter = "300";
            await ctx.Response.WriteAsync("The secure connection for this site is being set up. Please try again in a few minutes.");
            return;
        }
        var port = options.PublicHttpsPort == 443 ? "" : ":" + options.PublicHttpsPort;
        var target = $"https://{ctx.Request.Host.Host}{port}{ctx.Request.PathBase}{ctx.Request.Path}{ctx.Request.QueryString}";
        ctx.Response.Redirect(target, permanent: ctx.Request.Method is "GET" or "HEAD");
    });

    public static void MapInfrastructureEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(ChallengePrefix + "{token}", (string token, AcmeChallengeStore store) =>
            store.Get(token) is { } keyAuth ? Results.Text(keyAuth, "application/octet-stream") : Results.NotFound());

        // FR-NET-05 reachability test. Returns a tiny page the operator sees on their phone.
        app.MapGet("/reach/{code}", (string code, HttpContext ctx, ReachabilityProbe probe) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var ip = ctx.Connection.RemoteIpAddress;
            var local = ip is not null && (IPAddress.IsLoopback(ip) || IsPrivate(ip));
            var ok = probe.Report(code, ip?.ToString() ?? "?", ctx.Request.IsHttps, local);
            var text = !ok ? "This test link has expired. Start a new test in EventStudio."
                : local ? "Reached EventStudio — but over your own Wi-Fi. Turn Wi-Fi OFF on this phone and open the link again."
                : "✅ Success! Guests on the internet can reach EventStudio. You can close this page.";
            return Results.Content($"<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'>" +
                                   $"<title>EventStudio test</title><body>{WebUtility.HtmlEncode(text)}</body>",
                "text/html; charset=utf-8", statusCode: ok ? 200 : 404);
        });
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }
}
