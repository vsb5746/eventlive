namespace EventStudio.Web;

/// <summary>SEC-07: strict CSP (self only), no framing, no referrer. Applied to every response.</summary>
internal static class SecurityHeaders
{
    public const string Csp =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; " +
        "media-src 'self' blob:; connect-src 'self'; worker-src 'self' blob:; font-src 'self'; " +
        "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

    /// <summary>
    /// D-065: guest pages may also load media from the cloud delivery address (and only that one), so hls.js can fetch
    /// the playlist and chunks from it. Scripts, styles and fonts stay self-only (NFR-08).
    /// </summary>
    public static string CspFor(string? mediaOrigin) => string.IsNullOrEmpty(mediaOrigin)
        ? Csp
        : Csp.Replace("media-src 'self' blob:;", $"media-src 'self' blob: {mediaOrigin};", StringComparison.Ordinal)
             .Replace("connect-src 'self';", $"connect-src 'self' {mediaOrigin};", StringComparison.Ordinal);

    internal static bool IsCameraPath(PathString path) =>
        path.Equals("/camera", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/camera", StringComparison.OrdinalIgnoreCase);

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, Func<string?>? mediaOrigin = null) => app.Use(async (ctx, next) =>
    {
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            h.ContentSecurityPolicy = ctx.Request.Path.StartsWithSegments("/e", StringComparison.Ordinal) ? CspFor(mediaOrigin?.Invoke()) : Csp;
            h.XFrameOptions = "DENY";
            h.XContentTypeOptions = "nosniff";
            // no-referrer keeps private-link tokens out of other sites' logs. A page that must POST a same-origin form
            // sets "same-origin" itself: under no-referrer browsers send "Origin: null", which the CSRF check refuses.
            if (string.IsNullOrEmpty(h["Referrer-Policy"])) h["Referrer-Policy"] = "no-referrer";
            // Only the phone camera page may ask for the camera and microphone (FR-PHONE-02); guest pages never can.
            h["Permissions-Policy"] = IsCameraPath(ctx.Request.Path)
                ? "camera=(self), microphone=(self), geolocation=()"
                : "camera=(), microphone=(), geolocation=()";
            return Task.CompletedTask;
        });
        await next();
    });
}
