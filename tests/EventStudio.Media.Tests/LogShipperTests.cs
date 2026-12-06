using System.IO.Compression;
using System.Net;
using System.Text;
using EventStudio.Media.Cloud;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>D-079: copies of the log files go to the logs Worker — only changed files, gzipped, access links blanked.</summary>
public sealed class LogShipperTests : IDisposable
{
    private static readonly LogShipTarget Target = new(new Uri("https://logs.example.test"), "k3y");
    private readonly string _dir = Directory.CreateTempSubdirectory("es-logs").FullName;
    private readonly FakeWorker _worker = new();
    private LogShipTarget? _target = Target;

    private LogShipper Shipper() =>
        new(_dir, () => _target, new HttpClient(_worker), NullLogger<LogShipper>.Instance, pcName: "EVENT PC_1");

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task Changed_logs_and_crash_files_are_sent_gzipped_with_access_links_blanked()
    {
        Write("app-20261206.log", "Phone paired via https://live.example.com/camera/pair/91FVkWXkeUG4eHrt-oAnrQ ok\n" +
                                  "guest http://localhost:8080/e/self-test-2026-12-05-KxmIl-CuMSKjlvihPNwMog\n" +
                                  "host /host/login/AbC_123-xyz, Authorization: Bearer s3cr3t.token\n");
        Write("crash-20261206-101500.txt", "boom");
        Write("notes.txt", "not a log");
        File.SetLastWriteTimeUtc(Write("app-20261101.log", "old"), DateTime.UtcNow.AddDays(-30));

        (await Shipper().ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(2);

        _worker.Puts.Keys.Should().BeEquivalentTo("/EVENT-PC-1/app-20261206.log.gz", "/EVENT-PC-1/crash-20261206-101500.txt.gz");
        _worker.Auth.Should().AllBe("Bearer k3y");
        var log = _worker.Text("/EVENT-PC-1/app-20261206.log.gz");
        log.Should().Contain("/camera/pair/… ok").And.Contain("/e/…").And.Contain("/host/login/…,").And.Contain("Bearer …")
            .And.NotContain("91FVkWXkeUG4eHrt").And.NotContain("CuMSKjlvihPNwMog").And.NotContain("s3cr3t").And.NotContain("AbC_123");
        _worker.Text("/EVENT-PC-1/crash-20261206-101500.txt.gz").Should().Be("boom");
    }

    [Fact]
    public async Task Unchanged_files_are_not_sent_again_and_a_growing_log_is()
    {
        var path = Write("app-20261206.log", "line 1\n");
        var shipper = Shipper();
        (await shipper.ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        (await shipper.ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(0);

        File.AppendAllText(path, "line 2\n");
        (await shipper.ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        _worker.Text("/EVENT-PC-1/app-20261206.log.gz").Should().Be("line 1\nline 2\n");
    }

    [Fact]
    public async Task A_refused_upload_is_tried_again_on_the_next_pass()
    {
        Write("app-20261206.log", "x");
        var shipper = Shipper();
        _worker.Status = HttpStatusCode.Unauthorized;
        (await shipper.ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        _worker.Status = HttpStatusCode.NoContent;
        (await shipper.ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    [Fact]
    public async Task Nothing_is_sent_while_log_copies_are_off()
    {
        Write("app-20261206.log", "x");
        _target = null;
        (await Shipper().ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        _worker.Puts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_log_still_open_for_writing_is_read()
    {
        var path = Path.Combine(_dir, "app-20261206.log");
        await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite); // as Serilog holds it
        writer.Write("open\n"u8);
        writer.Flush();
        (await Shipper().ShipOnceAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        _worker.Text("/EVENT-PC-1/app-20261206.log.gz").Should().Be("open\n");
    }

    [Theory]
    [InlineData("EVENT PC_1", "EVENT-PC-1")]
    [InlineData("  ", "pc")]
    [InlineData("a-very-long-machine-name-that-goes-on-and-on-and-on", "a-very-long-machine-name-that-goes-on-an")]
    public void Pc_folder_is_what_the_Worker_accepts(string name, string folder) => LogShipper.PcFolder(name).Should().Be(folder);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeWorker : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.NoContent;
        public Dictionary<string, byte[]> Puts { get; } = [];
        public List<string> Auth { get; } = [];

        public string Text(string path)
        {
            using var gz = new GZipStream(new MemoryStream(Puts[path]), CompressionMode.Decompress);
            using var reader = new StreamReader(gz, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Auth.Add(request.Headers.Authorization?.ToString() ?? "");
            if (Status == HttpStatusCode.NoContent && request.Method == HttpMethod.Put)
                Puts[request.RequestUri!.AbsolutePath] = await request.Content!.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(Status);
        }
    }
}
