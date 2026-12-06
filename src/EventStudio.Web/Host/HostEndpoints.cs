using System.Globalization;
using EventStudio.Core.Events;
using EventStudio.Data;
using EventStudio.Web.Camera;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.Host;

/// <summary>
/// The host page (D-062): set up an event and pair the phone as its camera without the PC, then go live from the
/// camera page. Only a browser signed in with a one-time link from the PC (<see cref="HostAccessService"/>) gets
/// past <c>/host/api</c>; everything else stays on the PC (SEC-01 deviation limited to these routes).
/// </summary>
internal static class HostEndpoints
{
    public sealed record CreateEventRequest(string? Title, string? Type, DateTimeOffset? StartsAt, int? DurationMin, string? Pin);
    public sealed record PinRequest(string? Pin);

    public static void MapHostEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        // Opening the link only shows a button; the POST uses the single-use code (link previews never submit forms, D-057).
        app.MapGet("/host/login/{code}", (string code, HttpContext ctx) =>
        {
            NoStore(ctx);
            ctx.Response.Headers["Referrer-Policy"] = "same-origin"; // keeps Origin on the form POST
            return Results.Content(LoginPage(code), "text/html; charset=utf-8");
        });

        app.MapPost("/host/login/{code}", (string code, HttpContext ctx, HostAccessService hosts) =>
        {
            NoStore(ctx);
            var ok = CameraEndpoints.IsSameOrigin(ctx) && ctx.Request.IsHttps && hosts.Redeem(code, ctx);
            ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
            ctx.Response.Headers.Location = ok ? "/host" : "/host?login=failed";
            return Results.Empty;
        });

        app.MapGet("/host", (HttpContext ctx) =>
        {
            NoStore(ctx);
            return Results.File(Path.Combine(options.WebRoot, "host", "index.html"), "text/html; charset=utf-8");
        });

        var api = app.MapGroup("/host/api").AddEndpointFilter(async (fc, next) =>
        {
            var ctx = fc.HttpContext;
            NoStore(ctx);
            if (!ctx.RequestServices.GetRequiredService<HostAccessService>().IsHost(ctx))
                return Results.Json(new { error = "Open the host link from EventStudio on the PC." }, statusCode: StatusCodes.Status401Unauthorized);
            if (!HttpMethods.IsGet(ctx.Request.Method) && !CameraEndpoints.IsSameOrigin(ctx))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(fc);
        });

        api.MapGet("/session", () => Results.Json(new { host = true }));

        api.MapGet("/events", async (HttpContext ctx, EventService events, CancellationToken ct) =>
        {
            var list = new List<object>();
            foreach (var e in (await events.ListAsync(EventFilter.All, null, ct))
                         .Where(e => e.State is not (EventState.Ended or EventState.Archived))
                         .OrderBy(e => e.State is EventState.Live or EventState.Paused ? 0 : 1).ThenBy(e => e.StartsAtUtc).Take(50))
                list.Add(await EventJson(ctx, events, e, ct));
            return Results.Json(new { events = list });
        });

        api.MapPost("/events", async (CreateEventRequest req, HttpContext ctx, EventService events, ILogger<HostAccessService> log, CancellationToken ct) =>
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
                    DurationMin = req.DurationMin ?? 180,
                }, pin, ct);
                log.LogInformation("Host page created event {EventId}", e.Id);
                return Results.Json(await EventJson(ctx, events, e, ct), statusCode: StatusCodes.Status201Created);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        // "Use this phone as the camera": pairs this same browser (camera cookie) and sends it to the camera page,
        // where Start camera and Go live are (FR-PHONE-01/04).
        api.MapPost("/events/{id:guid}/camera", async (Guid id, HttpContext ctx, EventService events, CameraAccessService cameras,
            ILogger<HostAccessService> log, CancellationToken ct) =>
        {
            if (await events.GetAsync(id, ct) is not { } e || e.State is EventState.Ended or EventState.Archived)
                return Results.Json(new { error = "This event has ended." }, statusCode: StatusCodes.Status404NotFound);
            var paired = await cameras.RedeemAsync(cameras.CreatePairingCode(e.Id), ctx, ct);
            if (paired is null) return Results.Json(new { error = "Could not pair this phone. Try again." }, statusCode: StatusCodes.Status409Conflict);
            log.LogInformation("Host page paired this phone as the camera for {EventId}", e.Id);
            return Results.Json(new { url = "/camera" });
        });

        // D-090: a camera link for another device (FR-PHONE-01): the same single-use pairing link and QR the Studio
        // shows, for a second phone or a tablet. Works once, for 10 minutes.
        api.MapPost("/events/{id:guid}/camera-link", async (Guid id, HttpContext ctx, EventService events, CameraAccessService cameras,
            ILogger<HostAccessService> log, CancellationToken ct) =>
        {
            if (await events.GetAsync(id, ct) is not { } e || e.State is EventState.Ended or EventState.Archived)
                return Results.Json(new { error = "This event has ended." }, statusCode: StatusCodes.Status404NotFound);
            var url = $"{ctx.Request.Scheme}://{ctx.Request.Host}/camera/pair/{cameras.CreatePairingCode(e.Id)}";
            log.LogInformation("Host page made a camera link for another device for {EventId}", e.Id);
            return Results.Json(new
            {
                url,
                qr = "data:image/png;base64," + Convert.ToBase64String(EventService.QrPng(url, 8)),
                minutes = (int)CameraAccessService.PairingLifetime.TotalMinutes,
            });
        });

        // D-090: change or remove the guest link's PIN (FR-EVT-04), as in the Studio. Guests must enter the new PIN.
        api.MapPost("/events/{id:guid}/pin", async (Guid id, PinRequest req, HttpContext ctx, EventService events,
            ILogger<HostAccessService> log, CancellationToken ct) =>
        {
            if (await events.GetAsync(id, ct) is not { } e || e.State is EventState.Ended or EventState.Archived)
                return Results.Json(new { error = "This event has ended." }, statusCode: StatusCodes.Status404NotFound);
            var pin = string.IsNullOrWhiteSpace(req.Pin) ? null : req.Pin.Trim();
            try
            {
                await events.SetPinAsync(e.Id, pin, ct);
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status400BadRequest); }
            catch (KeyNotFoundException) { return Results.Json(new { error = "This event has no guest link." }, statusCode: StatusCodes.Status409Conflict); }
            log.LogInformation("Host page {Change} the guest link PIN of {EventId}", pin is null ? "removed" : "changed", e.Id);
            return Results.Json(await EventJson(ctx, events, e, ct));
        });

        api.MapPost("/signout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(HostAccessService.CookieName, new CookieOptions { Path = "/", Secure = true, SameSite = SameSiteMode.Strict, HttpOnly = true });
            return Results.Json(new { host = false });
        });
    }

    private static async Task<object> EventJson(HttpContext ctx, EventService events, LiveEvent e, CancellationToken ct)
    {
        var access = await events.GetActiveAccessAsync(e.Id, AccessKind.View, ct);
        var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        return new
        {
            id = e.Id,
            title = e.Title,
            type = e.Type.ToString(),
            state = e.State.ToString().ToLowerInvariant(),
            startsAt = DateTime.SpecifyKind(e.StartsAtUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
            guestUrl = access is null ? null : events.LinkUrl(baseUrl, e, access),
            pin = access is null ? null : events.PinFor(access),
        };
    }

    private static void NoStore(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    /// <summary>The "sign in on this phone" page: no script, no inline style (strict CSP).</summary>
    internal static string LoginPage(string code)
    {
        var action = System.Text.Encodings.Web.HtmlEncoder.Default.Encode("/host/login/" + Uri.EscapeDataString(code));
        return $"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
              <meta name="robots" content="noindex, nofollow">
              <title>EventStudio Host</title>
              <link rel="stylesheet" href="/assets/camera.css">
            </head>
            <body>
              <section class="screen center">
                <div class="card">
                  <div class="logo" aria-hidden="true">●</div>
                  <h1>Sign in to the host page?</h1>
                  <p>This lets this device set up events and use its camera for EventStudio. The link works once, for 10 minutes. Only open it on your own phone.</p>
                  <form method="post" action="{action}">
                    <button id="host-confirm" type="submit" class="btn primary big">Sign in on this device</button>
                  </form>
                </div>
              </section>
            </body>
            </html>
            """;
    }
}
