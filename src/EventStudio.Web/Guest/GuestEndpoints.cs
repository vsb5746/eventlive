using System.Text.RegularExpressions;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using EventStudio.Data;

namespace EventStudio.Web.Guest;

/// <summary>Guest-facing JSON for the event page.</summary>
public sealed record GuestEventInfo(
    string State,
    bool NeedsPin,
    string Title,
    string Accent,
    string? Type = null,
    DateTime? StartsAtUtc = null,
    string? TimeZoneId = null,
    int? DurationMin = null,
    string? HostMessage = null,
    bool HasCover = false,
    string? MediaUrl = null,
    string? BusinessName = null);

public sealed record PinRequest(string? Pin);

/// <summary>§12.1 guest routes. Unknown/unauthorised requests get the same 404 as non-existent events.</summary>
internal static partial class GuestEndpoints
{
    [GeneratedRegex(@"^(index\.m3u8|seg_\d{5,9}\.ts)$")]
    private static partial Regex AllowedMediaFile();

    internal static bool IsAllowedMediaFile(string name) => AllowedMediaFile().IsMatch(name);

    public static void MapGuestEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        IResult NotFoundPage() => Results.File(Path.Combine(options.WebRoot, "guest", "notfound.html"), "text/html; charset=utf-8") is var f
            ? new StatusResult(StatusCodes.Status404NotFound, f) : Results.NotFound();

        // GET /e/{slug}-{token}: validate token → cookie → redirect to /e/{slug}.  GET /e/{slug}: the page.
        app.MapGet("/e/{key}", async (string key, HttpContext ctx, EventService events, GuestAccessService access, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (Tokens.TrySplitLink(key, out var slug, out var token))
            {
                var g = await events.ResolveLinkAsync(slug, token, AccessKind.View, ct);
                if (g is not null)
                {
                    var existing = access.Cookie.Unprotect(ctx.Request.Cookies[AccessCookie.Name(g.Event.Id)], g.Event.Id);
                    var pinOk = !g.Access.HasPin || (existing is not null && existing.AccessId == g.Access.Id && existing.PinOk);
                    access.Cookie.Write(ctx, g.Event.Id, g.Access.Id, pinOk);
                    return Results.Redirect($"/e/{g.Event.Slug}");
                }
            }

            var r = await access.CheckBySlugAsync(ctx, key, ct);
            return r.Decision == AccessDecision.None
                ? NotFoundPage()
                : Results.File(Path.Combine(options.WebRoot, "guest", "event.html"), "text/html; charset=utf-8");
        });

        app.MapGet("/e/{slug}/info", async (string slug, HttpContext ctx, GuestAccessService access, TimeProvider time, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var r = await access.CheckBySlugAsync(ctx, slug, ct);
            if (r.Decision == AccessDecision.None || r.Event is null) return Results.NotFound();
            var e = r.Event;
            if (r.Decision == AccessDecision.NeedsPin)
            {
                return Results.Json(new GuestEventInfo("pin", true, e.Title, e.AccentColor), statusCode: StatusCodes.Status401Unauthorized);
            }
            var now = time.GetUtcNow().UtcDateTime;
            return Results.Json(new GuestEventInfo(
                GuestAccessService.GuestState(e, now), false, e.Title, e.AccentColor, e.Type.ToString(), e.StartsAtUtc, e.TimeZoneId,
                e.DurationMin, e.HostMessage, e.CoverPath is not null,
                GuestAccessService.MediaAllowed(e, now) ? $"/media/{e.Id:N}/live/index.m3u8" : null,
                options.BusinessName));
        });

        app.MapGet("/e/{slug}/cover", async (string slug, HttpContext ctx, GuestAccessService access, AppPaths paths, CancellationToken ct) =>
        {
            var r = await access.CheckBySlugAsync(ctx, slug, ct);
            if (r.Decision != AccessDecision.Granted || r.Event?.CoverPath is not { } cover) return Results.NotFound();
            var file = Path.Combine(paths.EventAssetsDir(r.Event.Id), Path.GetFileName(cover));
            if (!File.Exists(file)) return Results.NotFound();
            var type = Path.GetExtension(file) switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            ctx.Response.Headers.CacheControl = "private, max-age=300";
            return Results.File(file, type);
        });

        // FR-WEB-04 / SEC-05.
        app.MapPost("/e/{slug}/pin", async (string slug, PinRequest body, HttpContext ctx, GuestAccessService access,
            PinAttemptLimiter limiter, TimeProvider time, CancellationToken ct) =>
        {
            var r = await access.CheckBySlugAsync(ctx, slug, ct);
            if (r.Decision == AccessDecision.None || r.Event is null || r.Access is null) return Results.NotFound();
            if (r.Decision == AccessDecision.Granted) return Results.Ok(new { ok = true });

            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            if (limiter.LockedUntil(ip, r.Event.Id) is { } until)
            {
                var wait = (int)Math.Ceiling((until - time.GetUtcNow()).TotalSeconds);
                ctx.Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new { ok = false, locked = true, retryAfterSec = wait }, statusCode: StatusCodes.Status429TooManyRequests);
            }
            if (!EventService.VerifyPin(r.Access, body.Pin ?? ""))
            {
                limiter.RecordFailure(ip, r.Event.Id);
                return Results.Json(new { ok = false, locked = false }, statusCode: StatusCodes.Status401Unauthorized);
            }
            limiter.RecordSuccess(ip, r.Event.Id);
            access.Cookie.Write(ctx, r.Event.Id, r.Access.Id, pinOk: true);
            return Results.Ok(new { ok = true });
        });

        // SEC-04: playlists/segments need a valid cookie for this event; same 404 for everything else.
        app.MapGet("/media/{eventId}/live/{file}", async (string eventId, string file, HttpContext ctx, GuestAccessService access,
            AppPaths paths, TimeProvider time, CancellationToken ct) =>
        {
            if (!Guid.TryParseExact(eventId, "N", out var id) || !AllowedMediaFile().IsMatch(file)) return Results.NotFound();
            var r = await access.CheckAsync(ctx, id, ct);
            if (r.Decision != AccessDecision.Granted || r.Event is null || !GuestAccessService.MediaAllowed(r.Event, time.GetUtcNow().UtcDateTime))
                return Results.NotFound();

            var path = Path.Combine(paths.EventLiveDir(id), file);
            if (!File.Exists(path)) return Results.NotFound();
            var isPlaylist = file.EndsWith(".m3u8", StringComparison.Ordinal);
            ctx.Response.Headers.CacheControl = isPlaylist ? "no-cache, no-store" : "private, max-age=31536000, immutable";
            return Results.File(path, isPlaylist ? "application/vnd.apple.mpegurl" : "video/mp2t", enableRangeProcessing: !isPlaylist);
        });

        app.MapGet("/privacy", () => Results.File(Path.Combine(options.WebRoot, "guest", "privacy.html"), "text/html; charset=utf-8"));
        app.MapGet("/", NotFoundPage);
    }

    /// <summary>Wraps a result with a different status code (404 page with HTML body).</summary>
    private sealed class StatusResult(int status, IResult inner) : IResult
    {
        public Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers.CacheControl = "no-store";
            return inner.ExecuteAsync(ctx);
        }
    }
}
