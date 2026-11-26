using System.Text.RegularExpressions;
using EventStudio.Core;
using Microsoft.AspNetCore.Http.HttpResults;

namespace EventStudio.Web;

/// <summary>
/// Serves HLS playlists/segments (§10.3 MediaEndpoints). Only exact, expected file names are served —
/// no directory listing, no path traversal (SEC-04). The per-event access cookie check is added in M1.
/// </summary>
internal static partial class MediaEndpoints
{
    [GeneratedRegex(@"^(index\.m3u8|seg_\d{5,9}\.ts)$")]
    private static partial Regex AllowedFile();

    public static void MapMediaEndpoints(this IEndpointRouteBuilder app, WebServerOptions options)
    {
        app.MapGet("/media/{eventId}/live/{file}", Results<PhysicalFileHttpResult, NotFound> (string eventId, string file, HttpContext ctx) =>
        {
            string dir;
            try
            {
                dir = Path.Combine(options.EventsDir, AppPaths.SafeId(eventId), "live");
            }
            catch (ArgumentException)
            {
                return TypedResults.NotFound();
            }
            if (!AllowedFile().IsMatch(file)) return TypedResults.NotFound();

            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) return TypedResults.NotFound();

            var isPlaylist = file.EndsWith(".m3u8", StringComparison.Ordinal);
            ctx.Response.Headers.CacheControl = isPlaylist
                ? "no-cache, no-store"
                : "private, max-age=31536000, immutable";
            return TypedResults.PhysicalFile(
                path,
                isPlaylist ? "application/vnd.apple.mpegurl" : "video/mp2t",
                enableRangeProcessing: !isPlaylist);
        });
    }

    internal static bool IsAllowedFileName(string name) => AllowedFile().IsMatch(name);
}
