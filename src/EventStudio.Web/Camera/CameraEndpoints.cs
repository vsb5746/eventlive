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

    public static void MapCameraEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        IResult Page() => Results.File(Path.Combine(options.WebRoot, "camera", "index.html"), "text/html; charset=utf-8");

        // QR target: redeem the single-use code, set the camera cookie, then drop the code from the address bar.
        app.MapGet("/camera/pair/{code}", async (string code, HttpContext ctx, CameraAccessService cameras, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var paired = await cameras.RedeemAsync(code, ctx, ct);
            return Results.Redirect(paired is null ? "/camera?pair=failed" : "/camera");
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
                : Results.Json(new { paired = true, title = t.Event.Title, state = t.Event.State.ToString().ToLowerInvariant(), accent = t.Event.AccentColor });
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
            PhonePublisher publisher, ILogger<CameraHub> log) =>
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

            var result = await relay.PublishAsync(offer, ctx.Request.Headers.UserAgent.ToString(), ct);
            if (result.StatusCode != StatusCodes.Status201Created || result.AnswerSdp is null || result.SessionId is null)
                return Refuse(result.StatusCode, result.Error ?? "the relay refused the phone's video");
            publisher.Publishing(ticket.EventId, result.SessionId);
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Location = $"/camera/whip/{result.SessionId}";
            return Results.Text(result.AnswerSdp, "application/sdp", statusCode: StatusCodes.Status201Created);
        });

        // The phone stopped the camera: end its session at once (otherwise MediaMTX notices only after ~30 s).
        app.MapDelete("/camera/whip/{session}", async (string session, HttpContext ctx, CameraAccessService cameras,
            IServiceProvider services, PhonePublisher publisher) =>
        {
            if (!IsSameOrigin(ctx) || await cameras.AuthenticateAsync(ctx, ctx.RequestAborted) is not { } ticket) return Results.Unauthorized();
            if (!publisher.Owns(ticket.EventId, session)) return Results.NotFound();
            if (services.GetService<IPhoneRelay>() is { } relay) await relay.EndPublishAsync(session, ctx.RequestAborted);
            publisher.Ended(session);
            return Results.Ok();
        });

        // Trickle ICE isn't used: the page sends a complete offer (RFC 9725 §4.3.1 allows refusing PATCH).
        app.MapMethods("/camera/whip/{session}", ["PATCH"], () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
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
