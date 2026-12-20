using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using EventStudio.Core.Updates;
using Microsoft.Extensions.Logging;

namespace EventStudio.Network.Updates;

/// <summary>
/// D-139: hands a checked installer to Windows' update task (installed by the setup, runs as SYSTEM) and closes
/// EventStudio; implemented in the app (<c>WindowsUpdateInstaller</c>), faked in tests.
/// </summary>
public interface IUpdateInstaller
{
    /// <summary>Why this copy can't update itself (null = it can): not signed, installed for one user only, …</summary>
    string? WhyUnavailable { get; }

    /// <summary>SHA-1 thumbprint of the certificate that signed this copy of EventStudio (upper-case hex).</summary>
    string? SignerThumbprint { get; }

    /// <summary>Starts the update task for the request written in the update folder; null = started, else why not.</summary>
    Task<string?> StartAsync(UpdateRequest request, CancellationToken ct);
}

/// <summary>request.json in the update folder, read by tools/update/apply-update.ps1.</summary>
public sealed record UpdateRequest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("automatic")] bool Automatic,
    [property: JsonPropertyName("requestedAt")] DateTimeOffset RequestedAt);

/// <summary>result.json, written by the update task when it is done (installed, refused or failed).</summary>
public sealed record UpdateResult(
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("from")] string? From,
    [property: JsonPropertyName("to")] string? To,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("at")] DateTimeOffset? At);

public sealed class AppUpdaterOptions
{
    /// <summary>GitHub repository whose releases are EventStudio's (release.yml).</summary>
    public string Repo { get; init; } = "vsb5746/eventlive";
    public Uri ApiBase { get; init; } = new("https://api.github.com/");
    /// <summary>This copy's version, e.g. 0.22.0.</summary>
    public required string CurrentVersion { get; init; }
    /// <summary>%ProgramData%\EventStudio\update: downloads, request.json, result.json (the update task reads it there).</summary>
    public required string UpdateDir { get; init; }
}

/// <summary>
/// D-139: EventStudio updating itself from its GitHub releases. A release is used only when its installer's SHA-256 is
/// the one GitHub lists, and its public certificate (EventStudio-Live.cer) is the one that signed this copy; the update
/// task then checks the installer's own signature against the installed copy's before running it (the real check).
/// Automatic: in the first 15 minutes after EventStudio starts, when nothing is live, no phone is connected and no event
/// starts within 2 hours. Update now (control page, Settings): any time but live or with a phone connected.
/// </summary>
public sealed class AppUpdater : IAppUpdater
{
    public const string CertificateAsset = "EventStudio-Live.cer";
    public const string RequestFile = "request.json";
    public const string ResultFile = "result.json";
    private static readonly TimeSpan CheckFresh = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly HttpClient _http;
    private readonly AppUpdaterOptions _o;
    private readonly IUpdateInstaller _installer;
    private readonly Func<CancellationToken, Task<UpdateContext>> _context;
    private readonly Func<bool> _autoEnabled;
    private readonly TimeProvider _time;
    private readonly ILogger<AppUpdater> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly DateTimeOffset _startedAt;
    private Release? _latest;
    private volatile UpdateStatus _status;

    public AppUpdater(HttpClient http, AppUpdaterOptions options, IUpdateInstaller installer, Func<CancellationToken, Task<UpdateContext>> context,
        Func<bool> autoEnabled, TimeProvider time, ILogger<AppUpdater> log)
    {
        _http = http;
        _o = options;
        _installer = installer;
        _context = context;
        _autoEnabled = autoEnabled;
        _time = time;
        _log = log;
        _startedAt = time.GetUtcNow();
        _status = UpdateStatus.Initial(options.CurrentVersion);
    }

    public UpdateStatus Status => _status;

    /// <summary>The newest release as GitHub lists it.</summary>
    internal sealed record Release(string Version, Uri Installer, long Size, string Sha256, Uri? Certificate);

    /// <summary>The release's installer and certificate from GitHub's "latest release" answer; null if unusable.</summary>
    internal static Release? ParseRelease(JsonElement r, string repo)
    {
        if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        if (UpdateRules.ParseVersion(r.TryGetProperty("tag_name", out var t) ? t.GetString() : null) is not { } v) return null;
        var version = UpdateRules.Text(v);
        if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        var prefix = $"https://github.com/{repo}/releases/download/";
        Uri? Url(JsonElement a) => a.TryGetProperty("browser_download_url", out var u) && u.GetString() is { } s
            && s.StartsWith(prefix, StringComparison.Ordinal) && Uri.TryCreate(s, UriKind.Absolute, out var uri) ? uri : null;
        Release? found = null;
        Uri? cert = null;
        foreach (var a in assets.EnumerateArray())
        {
            var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (name == CertificateAsset) cert = Url(a);
            if (name != UpdateRules.InstallerName(version) || Url(a) is not { } url) continue;
            // GitHub lists each file's SHA-256 ("sha256:…"); without it the download can't be checked.
            var digest = a.TryGetProperty("digest", out var g) ? g.GetString() : null;
            if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 7 + 64) continue;
            var size = a.TryGetProperty("size", out var z) && z.TryGetInt64(out var zz) ? zz : 0;
            found = new Release(version, url, size, digest[7..].ToLowerInvariant(), null);
        }
        return found is null ? null : found with { Certificate = cert };
    }

    public async Task<UpdateStatus> CheckAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await CheckLockedAsync(ct); }
        finally { _gate.Release(); }
    }

    private async Task<UpdateStatus> CheckLockedAsync(CancellationToken ct)
    {
        if (_installer.WhyUnavailable is { } why) return Set(UpdateState.Unavailable, null, why);
        if (_status.State == UpdateState.Installing) return _status;
        var keepMessage = _status.State == UpdateState.Idle ? _status.Message : null; // e.g. "Updated from …" after a restart
        Set(UpdateState.Checking, _status.Latest, keepMessage ?? "Checking for updates…");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_o.ApiBase, $"repos/{_o.Repo}/releases/latest"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("EventStudio", _o.CurrentVersion));
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return Set(UpdateState.Failed, null, $"GitHub answered {(int)res.StatusCode} when asked for the latest version.", checkedNow: true);
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            _latest = ParseRelease(doc.RootElement, _o.Repo);
            if (_latest is null) return Set(UpdateState.Failed, null, "The latest release has no installer this version can check.", checkedNow: true);
            if (!UpdateRules.IsNewer(_latest.Version, _o.CurrentVersion))
                return Set(UpdateState.UpToDate, _latest.Version, keepMessage ?? $"EventStudio {_o.CurrentVersion} is the latest version.", checkedNow: true);
            return Set(UpdateState.Available, _latest.Version, $"EventStudio {_latest.Version} is available (this PC has {_o.CurrentVersion}).", checkedNow: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            _log.LogInformation("Update check failed: {Error}", ex.Message);
            return Set(UpdateState.Failed, null, "Could not reach GitHub to check for updates.", checkedNow: true);
        }
    }

    public Task<UpdateStartResult> UpdateNowAsync(CancellationToken ct = default) => UpdateAsync(automatic: false, ct);

    internal async Task<UpdateStartResult> UpdateAsync(bool automatic, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return new(false, "An update check or download is already running.");
        try
        {
            if (_status.State == UpdateState.Installing) return new(false, "The update is already being installed.");
            if (await BlockedAsync(automatic, ct) is { } blocked) return new(false, blocked);
            if (_latest is null || _status.CheckedAt is not { } at || _time.GetUtcNow() - at > CheckFresh) await CheckLockedAsync(ct);
            if (_status.State is UpdateState.Unavailable or UpdateState.Failed or UpdateState.UpToDate) return new(false, _status.Message);
            var release = _latest!;

            // The release must be signed with this copy's certificate, or the update task would refuse it after a long
            // download (and EventStudio would have closed for nothing): compare the public certificate first (1 KB).
            if (await CertificateProblemAsync(release, ct) is { } certProblem)
            {
                _log.LogWarning("Update to {Version} not possible: {Problem}", release.Version, certProblem);
                return Fail(release, certProblem);
            }

            Directory.CreateDirectory(_o.UpdateDir);
            var file = UpdateRules.InstallerName(release.Version);
            var path = Path.Combine(_o.UpdateDir, file);
            if (!await HasFileAsync(path, release.Sha256, ct))
            {
                Set(UpdateState.Downloading, release.Version, $"Downloading EventStudio {release.Version}…");
                _log.LogInformation("Update: downloading {Version} ({Size:N0} bytes)", release.Version, release.Size);
                if (await DownloadAsync(release, path, ct) is { } downloadProblem) return Fail(release, downloadProblem);
            }
            foreach (var old in Directory.EnumerateFiles(_o.UpdateDir, "EventStudio-Setup-*.exe"))
                if (!string.Equals(Path.GetFileName(old), file, StringComparison.OrdinalIgnoreCase)) TryDelete(old);

            // The download takes a while: check again that nothing went live meanwhile.
            if (await BlockedAsync(automatic, ct) is { } nowBlocked)
            {
                Set(UpdateState.Available, release.Version, nowBlocked);
                return new(false, nowBlocked);
            }

            var request = new UpdateRequest(release.Version, file, release.Sha256, _o.CurrentVersion, automatic, _time.GetUtcNow());
            TryDelete(Path.Combine(_o.UpdateDir, ResultFile));
            WriteAtomic(Path.Combine(_o.UpdateDir, RequestFile), JsonSerializer.Serialize(request, Json));
            if (await _installer.StartAsync(request, ct) is { } startProblem) return Fail(release, startProblem);
            _log.LogInformation("Update: installing {Version} over {Current} ({How}); EventStudio closes and opens again",
                release.Version, _o.CurrentVersion, automatic ? "automatic, after start" : "Update now");
            Set(UpdateState.Installing, release.Version, $"Installing EventStudio {release.Version}. EventStudio closes and opens again in about a minute.");
            return new(true, _status.Message);
        }
        finally { _gate.Release(); }
    }

    private async Task<string?> BlockedAsync(bool automatic, CancellationToken ct)
    {
        if (_installer.WhyUnavailable is { } why) return why;
        return UpdateRules.Blocker(await _context(ct), _time.GetUtcNow().UtcDateTime, automatic);
    }

    private UpdateStartResult Fail(Release release, string why)
    {
        Set(UpdateState.Failed, release.Version, why);
        return new(false, why);
    }

    private async Task<string?> CertificateProblemAsync(Release release, CancellationToken ct)
    {
        if (_installer.SignerThumbprint is not { Length: > 0 } mine) return "This copy of EventStudio isn't signed, so updates can't be checked as genuine.";
        if (release.Certificate is null) return $"Release {release.Version} has no {CertificateAsset}, so it can't be checked.";
        try
        {
            var bytes = await _http.GetByteArrayAsync(release.Certificate, ct);
            using var cert = X509CertificateLoader.LoadCertificate(bytes);
            return string.Equals(cert.Thumbprint, mine, StringComparison.OrdinalIgnoreCase) ? null
                : $"EventStudio {release.Version} is signed with a different certificate than this copy, so it can't install by itself. " +
                  "Install it by hand once (the permanent signing certificate must be set up for releases, see the operator guide).";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or CryptographicException && !ct.IsCancellationRequested)
        {
            return "Could not read the release's certificate: " + ex.Message;
        }
    }

    private static async Task<bool> HasFileAsync(string path, string sha256, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var f = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct)) == sha256;
    }

    private async Task<string?> DownloadAsync(Release release, string path, CancellationToken ct)
    {
        var part = path + ".part";
        try
        {
            using var res = await _http.GetAsync(release.Installer, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return $"The download failed (GitHub answered {(int)res.StatusCode}).";
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var src = await res.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buf = new byte[1 << 16];
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    sha.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }
            var got = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (got != release.Sha256)
            {
                TryDelete(part);
                _log.LogWarning("Update download of {Version} does not match GitHub's SHA-256 ({Got} ≠ {Want})", release.Version, got, release.Sha256);
                return "The download was damaged (its SHA-256 doesn't match the release). Try again.";
            }
            File.Move(part, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            TryDelete(part);
            return "The download failed: " + ex.Message;
        }
    }

    /// <summary>
    /// What the update task said last time (result.json, then kept as result-last.json): logged once and shown until
    /// the next check, e.g. "Updated from 0.22.0 to 0.23.0".
    /// </summary>
    public UpdateResult? TakeLastResult()
    {
        var path = Path.Combine(_o.UpdateDir, ResultFile);
        try
        {
            if (!File.Exists(path)) return null;
            var r = JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(path));
            File.Move(path, Path.Combine(_o.UpdateDir, "result-last.json"), overwrite: true);
            if (r is null) return null;
            var text = r.Result switch
            {
                "installed" => $"Updated from {r.From} to {r.To}{(r.At is { } at ? " on " + at.ToLocalTime().ToString("d MMM HH:mm") : "")}.",
                "refused" => $"The last update was refused: {r.Message}",
                _ => $"The last update failed: {r.Message}",
            };
            if (r.Result == "installed") _log.LogInformation("Update: {Text}", text);
            else _log.LogWarning("Update: {Text}", text);
            _status = _status with { Message = text };
            return r;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _log.LogWarning("Update: could not read the update task's result: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The background part: once a minute after start, check and (when allowed) install; afterwards check every hour
    /// and only show what's available (it installs at the next start, or with Update now).
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        TakeLastResult();
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), _time, ct);
            while (!ct.IsCancellationRequested)
            {
                await CheckAsync(ct);
                if (_status.State == UpdateState.Available && _autoEnabled() && UpdateRules.InAutoWindow(_startedAt, _time.GetUtcNow()))
                {
                    var r = await UpdateAsync(automatic: true, ct);
                    if (!r.Started) _log.LogInformation("Automatic update not now: {Why}", r.Message);
                    else return;
                }
                await Task.Delay(TimeSpan.FromHours(1), _time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private UpdateStatus Set(UpdateState state, string? latest, string message, bool checkedNow = false) =>
        _status = new UpdateStatus(state, _o.CurrentVersion, latest ?? _status.Latest, message, checkedNow ? _time.GetUtcNow() : _status.CheckedAt);

    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
    }
}
