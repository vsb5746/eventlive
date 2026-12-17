using EventStudio.Core.Phone;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.Camera;

/// <summary>
/// Phone camera routes (FR-PHONE-01…05): pairing, the camera page, a session check and the WebRTC (WHIP) relay.
/// Same server and port as the guest pages; only a paired phone gets past the camera cookie.
/// </summary>
internal static class CameraEndpoints
{
    /// <summary>Largest WebRTC offer accepted (a phone's is ~5–10 KB).</summary>
    public const int MaxOfferChars = 64 * 1024;

    /// <summary>D-133: the answer when another phone sends in that role (the camera page shows it as is).</summary>
    public const string RoleTakenMain = "Another phone is already the main camera. To use this phone too, choose Backup camera in Controls.";
    public const string RoleTakenBackup = "Another phone is already the backup camera.";

    public static void MapCameraEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        IResult Page() => Results.File(Path.Combine(options.WebRoot, "camera", "index.html"), "text/html; charset=utf-8");

        // QR target (FR-PHONE-01, D-057). Opening the link only shows a button; tapping it (POST) uses the single-use code.
        // Link previews in chat apps (Skype, WhatsApp, Teams…) open links to build a preview and used to spend the
        // code before the phone got there. They never submit forms.
        app.MapGet("/camera/pair/{code}", (string code, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["Referrer-Policy"] = "same-origin"; // "no-referrer" makes browsers send Origin: null on the form POST
            ctx.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            return Results.Content(PairPage(code), "text/html; charset=utf-8");
        });

        // Tap → redeem → camera cookie → the camera page (303: the browser follows with GET, the code leaves the URL).
        app.MapPost("/camera/pair/{code}", async (string code, HttpContext ctx, CameraAccessService cameras, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!IsSameOrigin(ctx)) return Results.Redirect("/camera?pair=failed");
            var paired = await cameras.RedeemAsync(code, ctx, ct);
            ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
            ctx.Response.Headers.Location = paired is null ? "/camera?pair=failed" : "/camera";
            return Results.Empty;
        });

        app.MapGet("/camera", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Page();
        });

        app.MapGet("/camera/manifest.webmanifest", () =>
            Results.File(Path.Combine(options.WebRoot, "camera", "manifest.webmanifest"), "application/manifest+json"));

        app.MapGet("/camera/api/session", async (HttpContext ctx, CameraAccessService cameras, ILogger<CameraHub> log, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var t = await cameras.AuthenticateAsync(ctx, ct);
            log.LogInformation("Phone camera page opened: {Result} ({Scheme}, cookie {Cookie})",
                t is null ? "not paired" : "paired", ctx.Request.Scheme,
                ctx.Request.Cookies.ContainsKey(CameraAccessService.CookieName) ? "present" : "missing");
            return t is null
                ? Results.Json(new { paired = false }, statusCode: StatusCodes.Status401Unauthorized)
                : Results.Json(new
                {
                    paired = true, title = t.Event.Title, state = t.Event.State.ToString().ToLowerInvariant(), accent = t.Event.AccentColor,
                    home = ctx.RequestServices.GetRequiredService<EventStudio.Web.Host.ControlHome>().Url, // D-092: link back to the control page
                });
        });

        // Phone page problems, reported by the page itself (camera.js report()): plain text, 500 chars max, one line.
        app.MapPost("/camera/api/log", async (HttpContext ctx, ILogger<CameraHub> log) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var buf = new char[500];
            var n = await reader.ReadBlockAsync(buf, ctx.RequestAborted);
            var text = new string(buf, 0, n).Replace('\r', ' ').Replace('\n', ' ');
            // "info: …" lines are progress notes (format chosen, connected); everything else is a problem.
            log.Log(text.StartsWith("info: ", StringComparison.Ordinal) ? LogLevel.Information : LogLevel.Warning,
                "Phone page reported: {Text} ({Agent})", text, ctx.Request.Headers.UserAgent.ToString());
            return Results.NoContent();
        });

        // WHIP (RFC 9725) relay, FR-PHONE-03 / D-050: the paired phone's WebRTC offer goes to the bundled MediaMTX
        // (local only) and its answer comes back. The video itself then flows from the phone straight to MediaMTX's
        // media port. No cookie, no relay: MediaMTX's own credentials never leave the PC.
        app.MapPost("/camera/whip", async (HttpContext ctx, CameraAccessService cameras, IServiceProvider services,
            PhonePublisher publisher, TimeProvider time, ILogger<CameraHub> log) =>
        {
            var ct = ctx.RequestAborted;
            IResult Refuse(int status, string why)
            {
                log.LogWarning("Phone video connection refused: {Reason}", why);
                return Results.Text(why, "text/plain", statusCode: status);
            }
            if (!IsSameOrigin(ctx)) return Refuse(StatusCodes.Status403Forbidden, $"different origin {ctx.Request.Headers.Origin}");
            var ticket = await cameras.AuthenticateAsync(ctx, ct);
            if (ticket is null) return Refuse(StatusCodes.Status401Unauthorized, "phone not paired (or disconnected, or event ended)");
            if (!string.Equals(ctx.Request.ContentType, "application/sdp", StringComparison.OrdinalIgnoreCase))
                return Refuse(StatusCodes.Status415UnsupportedMediaType, $"not an SDP offer ({ctx.Request.ContentType})");
            if (services.GetService<IPhoneRelay>() is not { } relay) return Refuse(StatusCodes.Status503ServiceUnavailable, "phone camera not available");

            using var reader = new StreamReader(ctx.Request.Body);
            var buf = new char[MaxOfferChars + 1];
            var n = await reader.ReadBlockAsync(buf, ct);
            if (n > MaxOfferChars) return Refuse(StatusCodes.Status413PayloadTooLarge, "offer too large");
            var offer = new string(buf, 0, n);
            if (!offer.StartsWith("v=0", StringComparison.Ordinal)) return Refuse(StatusCodes.Status400BadRequest, "not an SDP offer");

            // D-121: "?role=backup" from a phone set as the backup camera; anything else is the main camera.
            var role = string.Equals(ctx.Request.Query["role"], "backup", StringComparison.OrdinalIgnoreCase) ? CameraRole.Backup : CameraRole.Main;
            // D-133: not over another phone that is sending video in this role (the page says so and keeps trying).
            if (!publisher.MayPublish(ticket.EventId, ticket.AccessId, role, relay.Feeds.Of(role).IsSendingVideo(time.GetUtcNow())))
                return Refuse(StatusCodes.Status409Conflict, role == CameraRole.Main ? RoleTakenMain : RoleTakenBackup);
            var result = await relay.PublishAsync(offer, ctx.Request.Headers.UserAgent.ToString(), role, ct);
            if (result.StatusCode != StatusCodes.Status201Created || result.AnswerSdp is null || result.SessionId is null)
                return Refuse(result.StatusCode, result.Error ?? "the relay refused the phone's video");
            publisher.Publishing(ticket.EventId, result.SessionId, role, ticket.AccessId);
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Location = $"/camera/whip/{result.SessionId}";
            return Results.Text(result.AnswerSdp, "application/sdp", statusCode: StatusCodes.Status201Created);
        });

        // The phone stopped the camera: end its session at once (otherwise MediaMTX notices only after ~30 s).
        app.MapDelete("/camera/whip/{session}", async (string session, HttpContext ctx, CameraAccessService cameras,
            IServiceProvider services, PhonePublisher publisher) =>
        {
            if (!IsSameOrigin(ctx) || await cameras.AuthenticateAsync(ctx, ctx.RequestAborted) is not { } ticket) return Results.Unauthorized();
            if (publisher.Owns(ticket.EventId, session) is not { } role) return Results.NotFound();
            if (services.GetService<IPhoneRelay>() is { } relay) await relay.EndPublishAsync(session, role, ctx.RequestAborted);
            publisher.Ended(session);
            return Results.Ok();
        });

        // Trickle ICE isn't used: the page sends a complete offer (RFC 9725 §4.3.1 allows refusing PATCH).
        app.MapMethods("/camera/whip/{session}", ["PATCH"], () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
    }

    /// <summary>The "connect this phone" page: no script, no inline style (strict CSP); the code goes only into the form.</summary>
    internal static string PairPage(string code)
    {
        var action = System.Text.Encodings.Web.HtmlEncoder.Default.Encode("/camera/pair/" + Uri.EscapeDataString(code));
        return $"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
              <meta name="robots" content="noindex, nofollow">
              <title>EventStudio Camera</title>
              <link rel="stylesheet" href="/assets/camera.css">
            </head>
            <body>
              <section class="screen center">
                <div class="card">
                  <div class="logo" aria-hidden="true">●</div>
                  <h1>Use this phone as the camera?</h1>
                  <p>Tap the button to connect this phone to EventStudio. The code works once, for 10 minutes.</p>
                  <form method="post" action="{action}">
                    <button id="pair-confirm" type="submit" class="btn primary big">Use this phone as the camera</button>
                  </form>
                </div>
              </section>
            </body>
            </html>
            """;
    }

    /// <summary>Cross-site request guard: browsers send Origin on fetch POST/DELETE, WebSocket and SignalR requests.</summary>
    public static bool IsSameOrigin(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true; // non-browser clients; the cookie is still required
        return Uri.TryCreate(origin, UriKind.Absolute, out var o) &&
               string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
