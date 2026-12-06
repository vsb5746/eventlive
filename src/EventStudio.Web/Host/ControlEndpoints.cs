using System.Security.Cryptography;
using System.Text;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using EventStudio.Data;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.Host;

/// <summary>
/// D-090: the two routes the control page's Worker (<c>tools/cloudflare/control-worker.js</c>) calls on this PC, with
/// <c>Authorization: Bearer &lt;control key&gt;</c>, HTTPS only: "is Studio up, is anything on air?" and "a one-time host
/// page sign-in link". Nothing else; the PC's admin functions stay off the web (SEC-01, as D-062).
/// </summary>
public static class ControlEndpoints
{
    /// <summary>Name of the control key in the secret store (SEC-09).</summary>
    public const string SecretName = "control-key";

    /// <summary>The control key (64 hex characters), made on first use.</summary>
    public static string Key(ISecretStore secrets) =>
        Encoding.UTF8.GetString(secrets.GetOrCreate(SecretName, NewKeyBytes));

    /// <summary>Replaces the control key; the Worker's CONTROL_KEY must then be set to the new value.</summary>
    public static string NewKey(ISecretStore secrets)
    {
        var key = NewKeyBytes();
        secrets.Set(SecretName, key);
        return Encoding.UTF8.GetString(key);
    }

    private static byte[] NewKeyBytes() => Encoding.UTF8.GetBytes(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));

    /// <summary>True if the request is HTTPS and carries the control key (compared in constant time).</summary>
    internal static bool IsAuthorized(HttpContext ctx, string? key)
    {
        if (!ctx.Request.IsHttps || string.IsNullOrEmpty(key) || key.Length < 32) return false;
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(header[7..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    public static void MapControlEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        var api = app.MapGroup("/control").AddEndpointFilter(async (fc, next) =>
        {
            var ctx = fc.HttpContext;
            ctx.Response.Headers.CacheControl = "no-store";
            if (!IsAuthorized(ctx, options.ControlKey()))
            {
                ctx.RequestServices.GetRequiredService<ILogger<HostAccessService>>()
                    .LogWarning("Control page request refused: missing or wrong control key ({Path})", ctx.Request.Path);
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }
            return await next(fc);
        });

        // What the control page shows next to the VM's power state: Studio is ready, and what is live.
        api.MapGet("/status", async (EventService events, CancellationToken ct) =>
        {
            var onAir = await events.GetOnAirAsync(ct);
            var upcoming = (await events.ListAsync(EventFilter.All, null, ct))
                .Count(e => e.State is EventState.Draft or EventState.Scheduled);
            return Results.Json(new
            {
                studio = "ready",
                version = typeof(ControlEndpoints).Assembly.GetName().Version?.ToString(3),
                onAir = onAir is null ? null : new { title = onAir.Title, state = onAir.State.ToString().ToLowerInvariant() },
                upcoming,
            });
        });

        // A one-time host page sign-in link (D-062), the same as the PC's "Host page on phone" button.
        api.MapPost("/host-link", (HttpContext ctx, HostAccessService hosts, ILogger<HostAccessService> log) =>
        {
            log.LogInformation("Control page asked for a host page sign-in link");
            return Results.Json(new { url = $"https://{ctx.Request.Host}/host/login/{hosts.CreateLoginCode()}" });
        });
    }
}
