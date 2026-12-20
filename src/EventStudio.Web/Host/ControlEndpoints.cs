using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using EventStudio.Core.Updates;
using EventStudio.Data;
using EventStudio.Web.Camera;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.Host;

/// <summary>
/// D-090/D-092: the routes the control page's Worker (<c>tools/cloudflare/control-worker.js</c>) calls on this PC, with
/// <c>Authorization: Bearer &lt;control key&gt;</c>, HTTPS only. The control page is the only admin page outside the PC:
/// status, events (list, create, guest PIN) and camera pairing links. Editing or deleting events, moderation, recordings
/// and settings stay on the PC (SEC-01; D-092 replaced the cookie-based host page of D-062).
/// </summary>
public static class ControlEndpoints
{
    /// <summary>Name of the control key in the secret store (SEC-09).</summary>
    public const string SecretName = "control-key";

    /// <summary>Header the Worker sends with its own public address, for the camera page's "‹ Control" link.</summary>
    public const string HomeHeader = "X-Control-Home";

    public sealed record CreateEventRequest(string? Title, string? Type, DateTimeOffset? StartsAt, int? DurationMin, string? Pin);
    public sealed record PinRequest(string? Pin);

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
                ctx.RequestServices.GetRequiredService<ILogger<ControlHome>>()
                    .LogWarning("Control page request refused: missing or wrong control key ({Path})", ctx.Request.Path);
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }
            ctx.RequestServices.GetRequiredService<ControlHome>().Remember(ctx.Request.Headers[HomeHeader].ToString());
            return await next(fc);
        });

        // Next to the VM's power state: EventStudio is open and answering, and what is live.
        api.MapGet("/status", async (EventService events, IServiceProvider services, CancellationToken ct) =>
        {
            var onAir = await events.GetOnAirAsync(ct);
            var waiting = (await events.ListAsync(EventFilter.All, null, ct))
                .Where(e => e.State is EventState.Draft or EventState.Scheduled).ToList();
            return Results.Json(new
            {
                studio = "ready",
                version = typeof(ControlEndpoints).Assembly.GetName().Version?.ToString(3),
                onAir = onAir is null ? null : new { title = onAir.Title, state = onAir.State.ToString().ToLowerInvariant() },
                upcoming = waiting.Count,
                // D-103: the control Worker's auto-off keeps the PC on while an event is about to start or planned to be
                // running now (one past its planned end is no reason to stay on).
                nextStartsAt = waiting.Where(e => e.StartsAtUtc.AddMinutes(e.DurationMin) > DateTime.UtcNow)
                    .Select(e => (DateTime?)DateTime.SpecifyKind(e.StartsAtUtc, DateTimeKind.Utc)).Min(),
                // D-105: a phone camera is connected (a rehearsal or camera test): auto-off leaves the PC on.
                cameraConnected = services.GetService<EventStudio.Core.Phone.IPhoneRelay>()?.Feeds is { } f
                    && (f.Main.Connected || f.Backup.Connected), // D-121: either phone
                // D-139: the self-update, for the control page's Update now (null: this build has none).
                update = services.GetService<IAppUpdater>()?.Status is { } u
                    ? new { current = u.Current, latest = u.Latest, state = u.State.ToString().ToLowerInvariant(), message = u.Message }
                    : null,
            });
        });

        // D-139: Update now. Refused (409, with why) while live, with a phone camera connected, or when there's nothing
        // newer; otherwise EventStudio closes, the update task installs the new version and EventStudio opens again.
        api.MapPost("/update", async (IServiceProvider services, ILogger<ControlHome> log, CancellationToken ct) =>
        {
            if (services.GetService<IAppUpdater>() is not { } updater)
                return Results.Json(new { error = "This EventStudio can't update itself." }, statusCode: StatusCodes.Status409Conflict);
            var r = await updater.UpdateNowAsync(ct);
            log.LogInformation("Control page Update now: {Started} {Message}", r.Started ? "started" : "not started", r.Message);
            return r.Started
                ? Results.Json(new { started = true, message = r.Message })
                : Results.Json(new { error = r.Message }, statusCode: StatusCodes.Status409Conflict);
        });

        api.MapGet("/events", async (HttpContext ctx, EventService events, CancellationToken ct) =>
        {
            var list = new List<object>();
            foreach (var e in (await events.ListAsync(EventFilter.All, null, ct))
                         .Where(e => e.State is not (EventState.Ended or EventState.Archived))
                         .OrderBy(e => e.State is EventState.Live or EventState.Paused ? 0 : 1).ThenBy(e => e.StartsAtUtc).Take(50))
                list.Add(await EventJson(ctx, events, e, options, ct));
            return Results.Json(new { events = list });
        });

        api.MapPost("/events", async (CreateEventRequest req, HttpContext ctx, EventService events, ILogger<ControlHome> log, CancellationToken ct) =>
        {
            var type = Enum.TryParse<EventType>(req.Type, ignoreCase: true, out var t) && Enum.IsDefined(t) ? t : EventType.Other;
            var pin = string.IsNullOrWhiteSpace(req.Pin) ? null : req.Pin.Trim();
            try
            {
                var e = await events.CreateAsync(new LiveEvent
                {
                    Title = req.Title ?? "",
                    Type = type,
                    StartsAtUtc = (req.StartsAt ?? DateTimeOffset.UtcNow).UtcDateTime,
                    TimeZoneId = EventText.SystemIanaZoneId(),
                    DurationMin = Math.Clamp(req.DurationMin ?? 180, 15, 24 * 60),
                }, pin, ct);
                log.LogInformation("Control page created event {EventId}", e.Id);
                return Results.Json(await EventJson(ctx, events, e, options, ct), statusCode: StatusCodes.Status201Created);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        // Change or remove the guest link's PIN (FR-EVT-04), as in the Studio. Guests must enter the new PIN.
        api.MapPost("/events/{id:guid}/pin", async (Guid id, PinRequest req, HttpContext ctx, EventService events,
            ILogger<ControlHome> log, CancellationToken ct) =>
        {
            if (await Open(events, id, ct) is not { } e) return Ended();
            var pin = string.IsNullOrWhiteSpace(req.Pin) ? null : req.Pin.Trim();
            try
            {
                await events.SetPinAsync(e.Id, pin, ct);
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status400BadRequest); }
            catch (KeyNotFoundException) { return Results.Json(new { error = "This event has no guest link." }, statusCode: StatusCodes.Status409Conflict); }
            log.LogInformation("Control page {Change} the guest link PIN of {EventId}", pin is null ? "removed" : "changed", e.Id);
            return Results.Json(await EventJson(ctx, events, e, options, ct));
        });

        // A camera pairing link (FR-PHONE-01), the same single-use link and QR as the Studio's: for this phone (the control
        // page opens it) or another device. Works once, for 10 minutes; the phone confirms with a tap (D-057).
        api.MapPost("/events/{id:guid}/camera-link", async (Guid id, HttpContext ctx, EventService events, CameraAccessService cameras,
            ILogger<ControlHome> log, CancellationToken ct) =>
        {
            if (await Open(events, id, ct) is not { } e) return Ended();
            var url = $"https://{ctx.Request.Host}/camera/pair/{cameras.CreatePairingCode(e.Id)}";
            log.LogInformation("Control page made a camera link for {EventId}", e.Id);
            return Results.Json(new
            {
                url,
                qr = "data:image/png;base64," + Convert.ToBase64String(EventService.QrPng(url, 8)),
                minutes = (int)CameraAccessService.PairingLifetime.TotalMinutes,
            });
        });
    }

    private static async Task<LiveEvent?> Open(EventService events, Guid id, CancellationToken ct) =>
        await events.GetAsync(id, ct) is { } e && e.State is not (EventState.Ended or EventState.Archived or EventState.Deleted) ? e : null;

    private static IResult Ended() => Results.Json(new { error = "This event has ended." }, statusCode: StatusCodes.Status404NotFound);

    private static async Task<object> EventJson(HttpContext ctx, EventService events, LiveEvent e, WebServerOptions options, CancellationToken ct)
    {
        var access = await events.GetActiveAccessAsync(e.Id, AccessKind.View, ct);
        var baseUrl = options.GuestSite()?.Origin ?? $"https://{ctx.Request.Host}"; // D-117: links point to the guest site
        return new
        {
            id = e.Id,
            title = e.Title,
            type = e.Type.ToString(),
            state = e.State.ToString().ToLowerInvariant(),
            startsAt = DateTime.SpecifyKind(e.StartsAtUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
            durationMin = e.DurationMin,
            guestUrl = access is null ? null : events.LinkUrl(baseUrl, e, access),
            pin = access is null ? null : events.PinFor(access),
        };
    }
}

/// <summary>
/// D-092: the control page's public address, as its Worker last sent it (<see cref="ControlEndpoints.HomeHeader"/>), so
/// the camera page can link back to it. Only https addresses are kept; set only by requests with the control key.
/// </summary>
public sealed class ControlHome
{
    private volatile string? _url;

    public string? Url => _url;

    public void Remember(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 200) return;
        if (Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.AbsolutePath == "/" && u.Query.Length == 0)
            _url = u.GetLeftPart(UriPartial.Authority);
    }
}
