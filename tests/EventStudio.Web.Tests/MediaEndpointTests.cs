using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace EventStudio.Web.Tests;

public sealed class MediaEndpointTests : IAsyncLifetime
{
    private readonly string _events = Directory.CreateTempSubdirectory("es-web").FullName;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var live = Directory.CreateDirectory(Path.Combine(_events, "spike", "live")).FullName;
        await File.WriteAllTextAsync(Path.Combine(live, "index.m3u8"), "#EXTM3U\n");
        await File.WriteAllBytesAsync(Path.Combine(live, "seg_00000.ts"), new byte[1000]);
        await File.WriteAllTextAsync(Path.Combine(live, "secret.txt"), "nope");

        _app = GuestWebHost.Build(new WebServerOptions { EventsDir = _events, HttpPort = 0 }, b => b.WebHost.UseTestServer());
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Playlist_is_served_uncached_with_hls_mime()
    {
        var r = await _client.GetAsync("/media/spike/live/index.m3u8", TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.apple.mpegurl");
        r.Headers.CacheControl!.NoCache.Should().BeTrue();
    }

    [Fact]
    public async Task Segment_is_immutable_and_supports_ranges()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/media/spike/live/seg_00000.ts");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 99);
        var r = await _client.SendAsync(req, TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        r.Content.Headers.ContentType!.MediaType.Should().Be("video/mp2t");
        r.Headers.CacheControl!.ToString().Should().Contain("immutable");
        (await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length.Should().Be(100);
    }

    [Theory]
    [InlineData("/media/spike/live/secret.txt")]
    [InlineData("/media/spike/live/..%2F..%2Fsettings.json")]
    [InlineData("/media/..%2Fspike/live/index.m3u8")]
    [InlineData("/media/spike/live/seg_1.ts")]
    [InlineData("/media/nope/live/index.m3u8")]
    [InlineData("/media/spike/live/")]
    public async Task Anything_else_is_404(string url)
    {
        var r = await _client.GetAsync(url, TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Security_headers_are_set()
    {
        var r = await _client.GetAsync("/healthz", TestContext.Current.CancellationToken);
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        r.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("default-src 'self'");
        r.Headers.GetValues("X-Frame-Options").Single().Should().Be("DENY");
        r.Headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        r.Headers.Contains("Server").Should().BeFalse();
    }
}
