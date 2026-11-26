using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.FileProviders;

namespace EventStudio.Web;

/// <summary>
/// Builds the Kestrel web server hosted inside the desktop app (§10.1). Exposes ONLY guest routes
/// and media files — never admin functions (SEC-01).
/// </summary>
public static class GuestWebHost
{
    public static WebApplication Build(WebServerOptions options, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.ListenAnyIP(options.HttpPort);
            k.Limits.MaxRequestBodySize = 64 * 1024; // guests never upload (SEC-06)
        });
        builder.Services.AddResponseCompression(o =>
        {
            // FR-WEB-09: page weight is measured as transferred bytes; hls.js is ~120 KB gzipped.
            o.Providers.Add<GzipCompressionProvider>();
            o.Providers.Add<BrotliCompressionProvider>();
            o.MimeTypes = ["text/html", "text/css", "text/javascript", "application/javascript", "application/vnd.apple.mpegurl"];
        });
        builder.Services.AddSingleton(options);
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseSecurityHeaders();
        app.UseResponseCompression();

        if (Directory.Exists(options.WebRoot))
        {
            var files = new PhysicalFileProvider(options.WebRoot);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files, RequestPath = "" });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
            });
        }

        app.MapGet("/healthz", () => Results.Text("ok"));
        app.MapGet("/", () => Results.Redirect("/spike/"));
        app.MapMediaEndpoints(options);
        return app;
    }
}
