using System.Text.RegularExpressions;
using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Core.Security;
using EventStudio.Data;
using EventStudio.Web.GuestSite;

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
    string? BusinessName = null,
    bool HasLogo = false,
    bool ShowViewerCount = false,
    string? FallbackMediaUrl = null);

public sealed record PinRequest(string? Pin);

/// <summary>§12.1 guest routes. Unknown/unauthorised requests get the same 404 as non-existent events.</summary>
internal static partial class GuestEndpoints
{
    [GeneratedRegex(@"^(index\.m3u8|master\.m3u8|seg_\d{5,9}\.ts)$")]
    private static partial Regex AllowedMediaFile();

    internal static bool IsAllowedMediaFile(string name) => AllowedMediaFile().IsMatch(name);

    /// <summary>D-097: a file of a lower copy for guests (its own playlist and chunks; not a master playlist).</summary>
    internal static bool IsAllowedCopyFile(string copy, string name) =>
        GuestRenditions.AllNames.Contains(copy) && name != GuestRenditions.MasterName && AllowedMediaFile().IsMatch(name);

    /// <summary>
    /// The PC's address of the event's video for guests: the master playlist when the PC makes lower copies (D-097),
    /// so each guest's player picks the quality its connection can carry; otherwise the phone's own playlist.
    /// </summary>
    internal static string LocalMediaUrl(Guid eventId, AppPaths paths) =>
        File.Exists(Path.Combine(paths.EventLiveDir(eventId), GuestRenditions.MasterName))
            ? $"/media/{eventId:N}/live/{GuestRenditions.MasterName}"
            : $"/media/{eventId:N}/live/index.m3u8";

    public static void MapGuestEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        IResult NotFoundPage() => Results.File(Path.Combine(options.WebRoot, "guest", "notfound.html"), "text/html; charset=utf-8") is var f
            ? new StatusResult(StatusCodes.Status404NotFound, f) : Results.NotFound();

        // GET /e/{slug}-{token}: validate token → cookie → redirect to /e/{slug}.  GET /e/{slug}: the page.
        app.MapGet("/e/{key}", async (string key, HttpContext ctx, EventService events, GuestAccessService access, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            // D-117: guest pages are on the guest site now; links sent before still work (while this PC is on).
            if (options.GuestSite() is { } site) return Results.Redirect(new Uri(site.SiteUrl, "/e/" + Uri.EscapeDataString(key)).AbsoluteUri);
            if (Tokens.TrySplitLink(key, out var slug, out var token))
            {
                var g = await events.ResolveLinkAsync(slug, token, AccessKind.View, ct);
                if (g is not null)
                {
                    var existing = access.Cookie.Unprotect(ctx.Request.Cookies[AccessCookie.Name(g.Event.Id)], g.Event.Id);
                    // Opening the link again keeps the PIN the guest entered, if it is still this link's PIN (D-124).
                    var entered = existing is not null && existing.AccessId == g.Access.Id && existing.PinMatches(g.Access.PinHash, access.Cookie)
                        ? g.Access.PinHash : null;
                    access.Cookie.Write(ctx, g.Event.Id, g.Access.Id, entered);
                    EnsureViewerCookie(ctx, g.Event.Id);
                    return Results.Redirect($"/e/{g.Event.Slug}");
                }
            }

            var r = await access.CheckBySlugAsync(ctx, key, ct);
            if (r.Decision == AccessDecision.None || r.Event is null) return NotFoundPage();
            EnsureViewerCookie(ctx, r.Event.Id);
            return Results.File(Path.Combine(options.WebRoot, "guest", "event.html"), "text/html; charset=utf-8");
        });

        app.MapGet("/e/{slug}/info", async (string slug, HttpContext ctx, GuestAccessService access, TimeProvider time, ICloudMedia cloud,
            AppPaths paths, CancellationToken ct) =>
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
            // D-065: with cloud delivery the player reads from the cloud and falls back to this PC if that fails.
            var local = GuestAccessService.MediaAllowed(e, now) ? LocalMediaUrl(e.Id, paths) : null;
            var remote = local is null ? null : cloud.PlaylistUrl(e.Id);
            return Results.Json(new GuestEventInfo(
                GuestAccessService.GuestState(e, now), false, e.Title, e.AccentColor, e.Type.ToString(), e.StartsAtUtc, e.TimeZoneId,
                e.DurationMin, e.HostMessage, e.CoverPath is not null,
                remote ?? local,
                options.BusinessName, options.LogoPath is { } logo && File.Exists(logo), e.ShowViewerCount,
                remote is null ? null : local));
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
            access.Cookie.Write(ctx, r.Event.Id, r.Access.Id, r.Access.PinHash);
            return Results.Ok(new { ok = true });
        });

        // SEC-04: playlists/segments need a valid cookie for this event; same 404 for everything else.
        app.MapGet("/media/{eventId}/live/{file}", (string eventId, string file, HttpContext ctx, GuestAccessService access,
            AppPaths paths, TimeProvider time, CancellationToken ct) =>
            AllowedMediaFile().IsMatch(file) ? MediaFile(eventId, null, file, ctx, access, paths, time, ct) : Task.FromResult(Results.NotFound()));
        // D-097: the lower copies for guests, each in its own folder.
        app.MapGet("/media/{eventId}/live/{copy}/{file}", (string eventId, string copy, string file, HttpContext ctx, GuestAccessService access,
            AppPaths paths, TimeProvider time, CancellationToken ct) =>
            IsAllowedCopyFile(copy, file) ? MediaFile(eventId, copy, file, ctx, access, paths, time, ct) : Task.FromResult(Results.NotFound()));

        // D-117: the same files for guests on the guest site, who carry its ticket instead of this PC's cookie. Chunks are
        // listed relative to their playlist, so they carry it too.
        app.MapGet("/media/{eventId}/t/{ticket}/live/{file}", (string eventId, string ticket, string file, HttpContext ctx,
            GuestAccessService access, EventService events, AppPaths paths, TimeProvider time, CancellationToken ct) =>
            AllowedMediaFile().IsMatch(file) ? TicketMediaFile(eventId, ticket, null, file, ctx, access, events, paths, time, ct) : Task.FromResult(Results.NotFound()));
        app.MapGet("/media/{eventId}/t/{ticket}/live/{copy}/{file}", (string eventId, string ticket, string copy, string file, HttpContext ctx,
            GuestAccessService access, EventService events, AppPaths paths, TimeProvider time, CancellationToken ct) =>
            IsAllowedCopyFile(copy, file) ? TicketMediaFile(eventId, ticket, copy, file, ctx, access, events, paths, time, ct) : Task.FromResult(Results.NotFound()));

        async Task<IResult> TicketMediaFile(string eventId, string ticket, string? copy, string file, HttpContext ctx,
            GuestAccessService access, EventService events, AppPaths paths, TimeProvider time, CancellationToken ct)
        {
            if (options.GuestSite() is not { } site || !Guid.TryParseExact(eventId, "N", out var id)
                || !GuestSiteKeys.Verify(site.Key, ticket, id, time.GetUtcNow()))
                return Results.NotFound();
            ctx.Response.Headers.AccessControlAllowOrigin = site.Origin; // the player there reads these with fetch (CORS)
            ctx.Response.Headers.Vary = "Origin";
            return await MediaFile(eventId, copy, file, ctx, access, paths, time, ct, await events.GetAsync(id, ct));
        }

        static async Task<IResult> MediaFile(string eventId, string? copy, string file, HttpContext ctx, GuestAccessService access,
            AppPaths paths, TimeProvider time, CancellationToken ct, LiveEvent? ticketed = null)
        {
            if (!Guid.TryParseExact(eventId, "N", out var id)) return Results.NotFound();
            var e = ticketed;
            if (e is null)
            {
                var r = await access.CheckAsync(ctx, id, ct);
                e = r.Decision == AccessDecision.Granted ? r.Event : null;
            }
            if (e is null || !GuestAccessService.MediaAllowed(e, time.GetUtcNow().UtcDateTime)) return Results.NotFound();

            var dir = copy is null ? paths.EventLiveDir(id) : Path.Combine(paths.EventLiveDir(id), copy);
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) return Results.NotFound();
            var isPlaylist = file.EndsWith(".m3u8", StringComparison.Ordinal);
            ctx.Response.Headers.CacheControl = isPlaylist ? "no-cache, no-store" : "private, max-age=31536000, immutable";
            if (!isPlaylist) return Results.File(path, "video/mp2t", enableRangeProcessing: true);
            // D-069: FFmpeg replaces the playlist by renaming a new copy over it, which Windows refuses while anyone has
            // the file open. Results.File kept it open for as long as the guest took to download it; read it in one go.
            // D-072: while live, guests get the newest 5 minutes (as from the cloud), read from disk once per change.
            // The master playlist (D-097) lists the qualities, not chunks: as written.
            var bytes = file == GuestRenditions.MasterName ? await SharedFile.ReadAllBytesAsync(path, ct) : await PlaylistCache.GetAsync(path, ct);
            return bytes is null ? Results.NotFound() : Results.Bytes(bytes, "application/vnd.apple.mpegurl");
        }

        // FR-WEB-02 "Add to calendar" (.ics, RFC 5545).
        app.MapGet("/e/{slug}/event.ics", async (string slug, HttpContext ctx, GuestAccessService access, CancellationToken ct) =>
        {
            var r = await access.CheckBySlugAsync(ctx, slug, ct);
            if (r.Decision != AccessDecision.Granted || r.Event is not { } e) return Results.NotFound();
            var url = $"{ctx.Request.Scheme}://{ctx.Request.Host}/e/{e.Slug}";
            var ics = Calendar.Build(e, url, options.BusinessName, DateTime.UtcNow);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(ics), "text/calendar; charset=utf-8", e.Slug + ".ics");
        });

        app.MapGet("/brand/logo", () =>
        {
            if (options.LogoPath is not { } logo || !File.Exists(logo)) return Results.NotFound();
            var type = Path.GetExtension(logo).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            return Results.File(logo, type);
        });

        app.MapGet("/privacy", () => Results.File(Path.Combine(options.WebRoot, "guest", "privacy.html"), "text/html; charset=utf-8"));
        app.MapGet("/", NotFoundPage);
    }

    /// <summary>
    /// The guests' view of each live playlist (<see cref="LivePlaylist.ForGuests"/>), rebuilt only when the playlist
    /// changed: a hundred guests reloading every 2 s cost one disk read per new chunk, not a hundred (D-072), and that
    /// read is shared with the cloud upload (D-115, <see cref="PlaylistFile"/>).
    /// </summary>
    internal static class PlaylistCache
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Source, byte[] Bytes)> Entries =
            new(StringComparer.OrdinalIgnoreCase);

        public static async Task<byte[]?> GetAsync(string path, CancellationToken ct)
        {
            var text = await PlaylistFile.ReadAsync(path, ct);
            if (text is null) return null;
            if (Entries.TryGetValue(path, out var e) && ReferenceEquals(e.Source, text)) return e.Bytes;
            var bytes = System.Text.Encoding.UTF8.GetBytes(LivePlaylist.ForGuests(text));
            Entries[path] = (text, bytes);
            if (Entries.Count > 16) foreach (var k in Entries.Keys.Where(k => k != path)) Entries.TryRemove(k, out _);
            return bytes;
        }
    }

    /// <summary>Random per-browser viewer id for chat/mute/viewer count (FR-WEB-05/06, FR-MOD-02). Not a secret.</summary>
    private static void EnsureViewerCookie(HttpContext ctx, Guid eventId)
    {
        var name = GuestHub.ViewerCookie(eventId);
        if (ctx.Request.Cookies.ContainsKey(name)) return;
        ctx.Response.Cookies.Append(name, Tokens.Base64Url(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)), new CookieOptions
        {
            HttpOnly = true, Secure = ctx.Request.IsHttps, SameSite = SameSiteMode.Lax, Path = "/",
            Expires = DateTimeOffset.UtcNow.AddDays(90), IsEssential = true,
        });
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
