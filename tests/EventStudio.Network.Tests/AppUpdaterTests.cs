using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EventStudio.Core.Updates;
using EventStudio.Network.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EventStudio.Network.Tests;

/// <summary>D-139: EventStudio updating itself from its GitHub releases (GitHub and the Windows update task are fakes).</summary>
public sealed class AppUpdaterTests : IDisposable
{
    private const string Repo = "vsb5746/eventlive";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "es-update-" + Guid.NewGuid().ToString("N"));
    private readonly X509Certificate2 _ours = Cert("CN=EventStudio Live");
    private readonly X509Certificate2 _other = Cert("CN=EventStudio Live");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));
    private readonly byte[] _installer = Encoding.UTF8.GetBytes("pretend installer " + new string('x', 5000));
    private UpdateContext _ctx = new(false, false, null);
    private int _downloads;

    public void Dispose()
    {
        _ours.Dispose();
        _other.Dispose();
        try { Directory.Delete(_dir, true); } catch (DirectoryNotFoundException) { }
    }

    private static X509Certificate2 Cert(string subject)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private sealed class FakeInstaller : IUpdateInstaller
    {
        public string? WhyUnavailable { get; set; }
        public string? SignerThumbprint { get; set; }
        public string? StartProblem { get; set; }
        public List<UpdateRequest> Started { get; } = [];
        public Task<string?> StartAsync(UpdateRequest request, CancellationToken ct)
        {
            Started.Add(request);
            return Task.FromResult(StartProblem);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    private string ReleaseJson(string tag, string? sha = null, bool withCert = true, bool prerelease = false)
    {
        var v = tag.TrimStart('v');
        var dl = $"https://github.com/{Repo}/releases/download/{tag}/";
        var assets = new List<object>
        {
            new { name = $"EventStudio-Setup-{v}.exe", size = _installer.Length, digest = "sha256:" + (sha ?? Convert.ToHexStringLower(SHA256.HashData(_installer))), browser_download_url = dl + $"EventStudio-Setup-{v}.exe" },
        };
        if (withCert) assets.Add(new { name = "EventStudio-Live.cer", size = 1000, digest = "sha256:" + new string('0', 64), browser_download_url = dl + "EventStudio-Live.cer" });
        return JsonSerializer.Serialize(new { tag_name = tag, draft = false, prerelease, assets });
    }

    private (AppUpdater updater, FakeInstaller installer) Make(string latestJson, X509Certificate2? releaseCert = null, byte[]? served = null)
    {
        var installer = new FakeInstaller { SignerThumbprint = _ours.Thumbprint };
        var http = new HttpClient(new Handler(req =>
        {
            var u = req.RequestUri!.AbsoluteUri;
            if (u == $"https://api.github.com/repos/{Repo}/releases/latest")
            {
                req.Headers.UserAgent.ToString().Should().Contain("EventStudio", "GitHub's API needs a User-Agent");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(latestJson) };
            }
            if (u.EndsWith("/EventStudio-Live.cer")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent((releaseCert ?? _ours).Export(X509ContentType.Cert)) };
            if (u.EndsWith(".exe")) { _downloads++; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served ?? _installer) }; }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        var updater = new AppUpdater(http, new AppUpdaterOptions { CurrentVersion = "0.22.0", UpdateDir = _dir }, installer,
            _ => Task.FromResult(_ctx), () => true, _time, NullLogger<AppUpdater>.Instance);
        return (updater, installer);
    }

    [Fact]
    public void Versions_and_rules()
    {
        UpdateRules.ParseVersion("v0.23.0")!.ToString(3).Should().Be("0.23.0");
        UpdateRules.ParseVersion("0.22.0+4f2a")!.ToString(3).Should().Be("0.22.0");
        UpdateRules.ParseVersion("0.22").Should().BeNull();
        UpdateRules.ParseVersion("latest").Should().BeNull();
        UpdateRules.IsNewer("0.23.0", "0.22.0").Should().BeTrue();
        UpdateRules.IsNewer("0.22.0.1", "0.22.0").Should().BeTrue();
        UpdateRules.IsNewer("0.22.0", "0.22.0").Should().BeFalse();
        UpdateRules.IsNewer("0.21.9", "0.22.0").Should().BeFalse("never a downgrade");
        UpdateRules.IsNewer("0.10.0", "0.9.0").Should().BeTrue("numbers, not text");
        UpdateRules.InstallerName("0.23.0").Should().Be("EventStudio-Setup-0.23.0.exe");

        var now = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        UpdateRules.Blocker(new(false, false, null), now, automatic: true).Should().BeNull();
        UpdateRules.Blocker(new(true, false, null), now, automatic: false).Should().Contain("live");
        UpdateRules.Blocker(new(false, true, null), now, automatic: false).Should().Contain("phone camera");
        UpdateRules.Blocker(new(false, false, now.AddMinutes(90)), now, automatic: true).Should().Contain("2 hours");
        UpdateRules.Blocker(new(false, false, now.AddMinutes(90)), now, automatic: false).Should().BeNull("Update now, pressed by a person");
        UpdateRules.Blocker(new(false, false, now.AddHours(3)), now, automatic: true).Should().BeNull();
        var start = new DateTimeOffset(now);
        UpdateRules.InAutoWindow(start, start.AddMinutes(14)).Should().BeTrue();
        UpdateRules.InAutoWindow(start, start.AddMinutes(16)).Should().BeFalse();
    }

    [Fact]
    public void Release_must_be_final_from_this_repository_with_a_listed_sha256()
    {
        static AppUpdater.Release? P(string json) => AppUpdater.ParseRelease(JsonDocument.Parse(json).RootElement, Repo);
        P(ReleaseJson("v0.23.0"))!.Version.Should().Be("0.23.0");
        P(ReleaseJson("v0.23.0"))!.Certificate.Should().NotBeNull();
        P(ReleaseJson("v0.23.0", prerelease: true)).Should().BeNull();
        P(ReleaseJson("v0.23.0").Replace("sha256:", "md5:")).Should().BeNull("no SHA-256: can't be checked");
        P(ReleaseJson("v0.23.0").Replace($"github.com/{Repo}/", "github.com/someone/else/")).Should().BeNull("only this repository's files");
        P(ReleaseJson("v0.23.0").Replace("EventStudio-Setup-0.23.0.exe\",\"size", "Other.exe\",\"size")).Should().BeNull();
    }

    [Fact]
    public async Task Newer_release_is_downloaded_checked_and_handed_to_the_update_task()
    {
        var (u, installer) = Make(ReleaseJson("v0.23.0"));
        (await u.CheckAsync()).State.Should().Be(UpdateState.Available);
        u.Status.Latest.Should().Be("0.23.0");

        var r = await u.UpdateNowAsync();
        r.Started.Should().BeTrue(r.Message);
        u.Status.State.Should().Be(UpdateState.Installing);
        installer.Started.Should().ContainSingle().Which.Should().Match<UpdateRequest>(q => q.Version == "0.23.0" && q.From == "0.22.0" && !q.Automatic);
        File.ReadAllBytes(Path.Combine(_dir, "EventStudio-Setup-0.23.0.exe")).Should().Equal(_installer);
        var req = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "request.json"))).RootElement;
        req.GetProperty("file").GetString().Should().Be("EventStudio-Setup-0.23.0.exe");
        req.GetProperty("sha256").GetString().Should().Be(Convert.ToHexStringLower(SHA256.HashData(_installer)));
        (await u.UpdateNowAsync()).Started.Should().BeFalse("already installing");
    }

    [Fact]
    public async Task Up_to_date_or_older_does_nothing()
    {
        var (u, installer) = Make(ReleaseJson("v0.22.0"));
        (await u.CheckAsync()).State.Should().Be(UpdateState.UpToDate);
        (await u.UpdateNowAsync()).Started.Should().BeFalse();
        var (old, _) = Make(ReleaseJson("v0.21.1"));
        (await old.CheckAsync()).State.Should().Be(UpdateState.UpToDate, "never a downgrade");
        installer.Started.Should().BeEmpty();
        _downloads.Should().Be(0);
    }

    [Fact]
    public async Task Release_signed_with_another_certificate_is_not_downloaded()
    {
        var (u, installer) = Make(ReleaseJson("v0.23.0"), releaseCert: _other);
        var r = await u.UpdateNowAsync();
        r.Started.Should().BeFalse();
        r.Message.Should().Contain("different certificate").And.Contain("by hand once");
        u.Status.State.Should().Be(UpdateState.Failed);
        _downloads.Should().Be(0, "checked before the 180 MB download");
        installer.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task Damaged_download_is_refused_and_removed()
    {
        var (u, installer) = Make(ReleaseJson("v0.23.0"), served: Encoding.UTF8.GetBytes("something else"));
        var r = await u.UpdateNowAsync();
        r.Started.Should().BeFalse();
        r.Message.Should().Contain("SHA-256");
        installer.Started.Should().BeEmpty();
        Directory.GetFiles(_dir).Should().BeEmpty("nothing half-downloaded is left");
    }

    [Fact]
    public async Task Never_while_live_or_with_a_phone_connected_and_unsigned_copies_cant_update()
    {
        var (u, installer) = Make(ReleaseJson("v0.23.0"));
        _ctx = new(true, false, null);
        (await u.UpdateNowAsync()).Message.Should().Contain("live");
        _ctx = new(false, true, null);
        (await u.UpdateNowAsync()).Message.Should().Contain("phone camera");
        installer.Started.Should().BeEmpty();
        _downloads.Should().Be(0);

        _ctx = new(false, false, null);
        installer.SignerThumbprint = null;
        (await u.UpdateNowAsync()).Message.Should().Contain("isn't signed");
        installer.WhyUnavailable = "Installed for one user only.";
        (await u.CheckAsync()).State.Should().Be(UpdateState.Unavailable);
        installer.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task Automatic_update_only_right_after_start_and_not_before_an_event()
    {
        var (u, installer) = Make(ReleaseJson("v0.23.0"));
        _ctx = new(false, false, _time.GetUtcNow().UtcDateTime.AddMinutes(30));
        using var cts = new CancellationTokenSource();
        var run = u.RunAsync(cts.Token);
        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitFor(() => u.Status.State == UpdateState.Available);
        installer.Started.Should().BeEmpty("an event starts within 2 hours");

        // An hour later: outside the first 15 minutes, so it only shows what's available.
        _ctx = new(false, false, null);
        _time.Advance(TimeSpan.FromHours(1));
        await WaitFor(() => u.Status.CheckedAt == _time.GetUtcNow());
        installer.Started.Should().BeEmpty();
        cts.Cancel();
        await run;

        var (fresh, installer2) = Make(ReleaseJson("v0.23.0"));
        var run2 = fresh.RunAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(1));
        await run2.WaitAsync(TimeSpan.FromSeconds(10)); // returns once the update task has it
        installer2.Started.Should().ContainSingle().Which.Automatic.Should().BeTrue();
    }

    [Fact]
    public async Task The_update_tasks_result_is_reported_once_after_the_restart()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "result.json"),
            """{"result":"installed","from":"0.22.0","to":"0.23.0","message":"","at":"2026-12-20T09:02:00+00:00"}""");
        var (u, _) = Make(ReleaseJson("v0.23.0"));
        u.TakeLastResult()!.To.Should().Be("0.23.0");
        u.Status.Message.Should().StartWith("Updated from 0.22.0 to 0.23.0");
        File.Exists(Path.Combine(_dir, "result.json")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "result-last.json")).Should().BeTrue();
        u.TakeLastResult().Should().BeNull("reported once");

        File.WriteAllText(Path.Combine(_dir, "result.json"), """{"result":"refused","message":"signed by a different certificate"}""");
        u.TakeLastResult();
        u.Status.Message.Should().Be("The last update was refused: signed by a different certificate");
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(20);
        condition().Should().BeTrue();
    }
}
