using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EventStudio.Core;
using EventStudio.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Web.Tests;

/// <summary>
/// D-060 with real sockets: the HTTPS listener passes a phone's WebRTC connectivity checks through to the relay's media
/// port, and everything else — real HTTPS, plain HTTP, junk — behaves exactly as before.
/// </summary>
public sealed class PhoneTcpFallbackTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private TcpListener _relay = null!;   // stands in for MediaMTX's ICE-TCP port: echoes what it receives
    private int _httpsPort;
    private bool _fallbackOn = true;
    private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _relayReceived = new();
    private readonly ErrorLog _errors = new();

    /// <summary>RFC 4571 frame (2-byte length) around a 20-byte STUN Binding request with the magic cookie.</summary>
    private static readonly byte[] StunFrame = Frame();

    private static byte[] Frame()
    {
        var stun = new byte[20];
        stun[0] = 0x00; stun[1] = 0x01;                         // Binding request
        stun[4] = 0x21; stun[5] = 0x12; stun[6] = 0xA4; stun[7] = 0x42; // magic cookie
        RandomNumberGenerator.Fill(stun.AsSpan(8));             // transaction id
        return [0x00, 0x14, .. stun];
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public async ValueTask InitializeAsync()
    {
        _relay = new TcpListener(IPAddress.Loopback, 0);
        _relay.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await _relay.AcceptTcpClientAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    using var _ = c;
                    var s = c.GetStream();
                    var buf = new byte[4096];
                    int n;
                    try
                    {
                        while ((n = await s.ReadAsync(buf)) > 0)
                        {
                            _relayReceived.Enqueue(buf[..n]);
                            await s.WriteAsync(buf.AsMemory(0, n)); // echo
                        }
                    }
                    catch (IOException) { }
                });
            }
        });

        var paths = new AppPaths(Directory.CreateTempSubdirectory("es-443").FullName);
        Directory.CreateDirectory(paths.DataRoot);
        var options = new DbContextOptionsBuilder<EventStudioDbContext>().UseSqlite(DatabaseSetup.ConnectionString(paths.DatabaseFile)).Options;
        var factory = new CameraTestsFactory(options);
        await DatabaseSetup.InitializeAsync(factory, paths.DatabaseFile, NullLogger.Instance);
        var events = new EventService(factory, new SecretStore(paths.SecretsFile), paths, TimeProvider.System, NullLogger<EventService>.Instance);

        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var self = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null);

        _httpsPort = FreePort();
        var relayPort = ((IPEndPoint)_relay.LocalEndpoint).Port;
        _app = GuestWebHost.Build(new WebServerOptions
        {
            HttpPort = FreePort(), PublicHttpPort = FreePort(), PublicHttpsPort = _httpsPort, InternetMode = true,
            Certificate = () => cert, WebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            PhoneFallbackPort = () => _fallbackOn ? relayPort : null,
        }, b =>
        {
            b.Services.AddSingleton(events);
            b.Services.AddSingleton(paths);
            b.Logging.AddProvider(_errors);
        });
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _relay.Stop();
    }

    private async Task<string> HttpsGetAsync(string path, CancellationToken ct)
    {
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new HttpClient(handler);
        return await http.GetStringAsync($"https://localhost:{_httpsPort}{path}", ct);
    }

    [Fact]
    public async Task Https_pages_work_as_before_with_the_fallback_on()
    {
        var ct = TestContext.Current.CancellationToken;
        (await HttpsGetAsync("/healthz", ct)).Should().Be("ok");
        (await HttpsGetAsync("/healthz", ct)).Should().Be("ok");
        _relayReceived.Should().BeEmpty("HTTPS never reaches the phone relay");
    }

    [Theory]
    [InlineData(1)]   // the whole check in one packet
    [InlineData(3)]   // arriving in pieces: the splitter waits for enough bytes
    public async Task A_phone_connectivity_check_is_passed_to_the_relay_and_answered(int firstPiece)
    {
        var ct = TestContext.Current.CancellationToken;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _httpsPort, ct);
        var s = tcp.GetStream();
        var pieces = firstPiece == 1 ? [StunFrame] : new[] { StunFrame[..firstPiece], StunFrame[firstPiece..] };
        foreach (var p in pieces) { await s.WriteAsync(p, ct); await s.FlushAsync(ct); await Task.Delay(100, ct); }
        var echo = new byte[StunFrame.Length];
        await s.ReadExactlyAsync(echo, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        echo.Should().Equal(StunFrame, "the relay received the check and its answer came back over the same connection");
        // Video data after the check keeps flowing both ways.
        var media = RandomNumberGenerator.GetBytes(3000);
        await s.WriteAsync(media, ct);
        var back = new byte[media.Length];
        await s.ReadExactlyAsync(back, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        back.Should().Equal(media);
    }

    [Fact]
    public async Task Plain_http_or_junk_on_the_https_port_never_reaches_the_relay()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var payload in new[] { "GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray(), new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B } })
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, _httpsPort, ct);
            var s = tcp.GetStream();
            await s.WriteAsync(payload, ct);
            var buf = new byte[256];
            // HTTPS rejects it as before: the connection is closed (or answered with a TLS alert), never relayed.
            try { await s.ReadAsync(buf, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct); } catch (IOException) { }
        }
        await Task.Delay(300, ct);
        _relayReceived.Should().BeEmpty();
        (await HttpsGetAsync("/healthz", ct)).Should().Be("ok", "the site is unaffected afterwards");
    }

    [Fact]
    public async Task With_the_fallback_off_nothing_is_diverted()
    {
        var ct = TestContext.Current.CancellationToken;
        _fallbackOn = false;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _httpsPort, ct);
        var s = tcp.GetStream();
        await s.WriteAsync(StunFrame, ct);
        var buf = new byte[64];
        try { await s.ReadAsync(buf, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct); } catch (IOException) { }
        _relayReceived.Should().BeEmpty();
        (await HttpsGetAsync("/healthz", ct)).Should().Be("ok");
    }

    [Fact]
    public async Task A_visitor_that_leaves_before_sending_anything_is_not_an_error()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 3; i++)
        {
            using var tcp = new TcpClient { LingerState = new LingerOption(true, 0) }; // close = reset, like a dropped phone
            await tcp.ConnectAsync(IPAddress.Loopback, _httpsPort, ct);
            await Task.Delay(100, ct);
            tcp.Close();
        }
        await Task.Delay(500, ct);
        _errors.Messages.Should().BeEmpty("a connection reset during the first-bytes check is normal on the internet");
        (await HttpsGetAsync("/healthz", ct)).Should().Be("ok");
    }

    [Fact]
    public async Task A_reset_during_the_first_bytes_check_ends_the_connection_quietly()
    {
        // Windows reports a visitor that drops the connection before sending anything as a failed read (seen in a
        // real log as an unhandled error); Linux reports it as a normal close, so this is checked on the middleware.
        var input = new System.IO.Pipelines.Pipe();
        input.Writer.Complete(new Microsoft.AspNetCore.Connections.ConnectionResetException("forcibly closed by the remote host"));
        var output = new System.IO.Pipelines.Pipe();
        var ctx = new Microsoft.AspNetCore.Connections.DefaultConnectionContext("c1",
            new Duplex(input.Reader, output.Writer), new Duplex(output.Reader, input.Writer));
        var nextCalled = false;
        var app = PhoneTcpFallback.Middleware(() => 9, NullLogger.Instance)(_ => { nextCalled = true; return Task.CompletedTask; });

        await app(ctx); // must not throw: the web server would log it as an error

        nextCalled.Should().BeFalse("there is nothing for HTTPS to serve");
        _relayReceived.Should().BeEmpty();
    }

    private sealed record Duplex(System.IO.Pipelines.PipeReader Input, System.IO.Pipelines.PipeWriter Output) : System.IO.Pipelines.IDuplexPipe;

    /// <summary>Collects error-level log entries (with their exception) from the web host.</summary>
    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Messages.Enqueue(formatter(state, exception) + " " + exception?.GetType().Name);
        }
    }

    private sealed class CameraTestsFactory(DbContextOptions<EventStudioDbContext> o) : IDbContextFactory<EventStudioDbContext>
    {
        public EventStudioDbContext CreateDbContext() => new(o);
    }
}
