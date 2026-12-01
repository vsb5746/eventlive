using System.Net.WebSockets;
using System.Text.RegularExpressions;
using EventStudio.Core.Phone;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.Camera;

/// <summary>
/// Phone camera routes (FR-PHONE-01…05): pairing, the camera page, a session check and the video WebSocket.
/// Same server and port as the guest pages; only a paired phone gets past the camera cookie.
/// </summary>
internal static partial class CameraEndpoints
{
    /// <summary>Largest single MediaRecorder chunk accepted (1 s of 1080p is ~1 MB; allows slow phones batching).</summary>
    public const int MaxChunkBytes = 16 * 1024 * 1024;

    [GeneratedRegex(@"^video/(mp4|webm)(;[ a-zA-Z0-9.,=_""-]{0,80})?$")]
    private static partial Regex AllowedMime();

    public static bool IsAllowedMime(string? mime) => mime is not null && AllowedMime().IsMatch(mime);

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

        app.MapGet("/camera/api/session", async (HttpContext ctx, CameraAccessService cameras, CancellationToken ct) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            var t = await cameras.AuthenticateAsync(ctx, ct);
            return t is null
                ? Results.Json(new { paired = false }, statusCode: StatusCodes.Status401Unauthorized)
                : Results.Json(new { paired = true, title = t.Event.Title, state = t.Event.State.ToString().ToLowerInvariant(), accent = t.Event.AccentColor });
        });

        app.Map("/camera/ingest", async (HttpContext ctx, CameraAccessService cameras, IServiceProvider services, ILogger<CameraHub> log) =>
        {
            var ct = ctx.RequestAborted;
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            if (!IsSameOrigin(ctx)) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            var ticket = await cameras.AuthenticateAsync(ctx, ct);
            if (ticket is null) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            var mime = ctx.Request.Query["mime"].ToString();
            if (!IsAllowedMime(mime)) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            if (services.GetService<IPhoneVideoSink>() is not { } sink) { ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }

            // Listen for "Disconnect phone" before accepting, then re-check access: a disconnect in between can't be missed.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            void OnDisconnected(Guid eventId) { if (eventId == ticket.EventId) cts.Cancel(); }
            cameras.Disconnected += OnDisconnected;
            try
            {
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                if (await cameras.AuthenticateAsync(ctx, ct) is null) cts.Cancel();
                await ReceiveAsync(ws, mime, sink, log, cts.Token);
            }
            finally
            {
                cameras.Disconnected -= OnDisconnected;
            }
        });
    }

    private static async Task ReceiveAsync(WebSocket ws, string mime, IPhoneVideoSink sink, ILogger log, CancellationToken token)
    {
        var gen = await sink.BeginStreamAsync(mime, CancellationToken.None);
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (message.Length > MaxChunkBytes)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "chunk too large", CancellationToken.None);
                    break;
                }
                if (!r.EndOfMessage) continue;
                if (r.MessageType == WebSocketMessageType.Binary)
                {
                    await sink.WriteAsync(gen, message.GetBuffer().AsMemory(0, (int)message.Length), token);
                }
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            log.LogInformation("Phone camera connection closed: {Reason}", ex.Message);
        }
        finally
        {
            sink.EndStream(gen);
            // Complete the close handshake (also when the phone started it), so the page sees a clean close, not 1006.
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); }
                catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException) { }
            }
        }
    }

    /// <summary>Cross-site WebSocket hijacking guard: browsers send Origin on WebSocket and SignalR requests.</summary>
    public static bool IsSameOrigin(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true; // non-browser clients; the cookie is still required
        return Uri.TryCreate(origin, UriKind.Absolute, out var o) &&
               string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
