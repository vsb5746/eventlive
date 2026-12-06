using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media.Cloud;

/// <summary>Where log copies go: the logs Worker and the key it checks (the cloud upload key, D-079).</summary>
public sealed record LogShipTarget(Uri Url, string Key);

/// <summary>
/// D-079: keeps a copy of this PC's log files in a private Cloudflare R2 bucket (through the "eventstudio-logs"
/// Worker), so problems can be reviewed without copying logs off the PC. The files on the PC are untouched (FR-OPS-01).
/// Every <see cref="Interval"/>, each log or crash file changed in the last two days is uploaded whole, gzipped, with
/// links that grant access (pairing, host login, guest links) blanked out. A failed upload is retried on the next pass.
/// </summary>
public sealed partial class LogShipper : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RecentFiles = TimeSpan.FromDays(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly string _logsDir;
    private readonly Func<LogShipTarget?> _target;
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _pc;
    private readonly Dictionary<string, (DateTime Written, long Length)> _shipped = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private string? _lastProblem;

    /// <param name="target">Read on every pass, so a change in Settings applies at once; null: log copies are off.</param>
    public LogShipper(string logsDir, Func<LogShipTarget?> target, HttpClient http, ILogger<LogShipper> logger, string? pcName = null)
    {
        _logsDir = logsDir;
        _target = target;
        _http = http;
        _logger = logger;
        _pc = PcFolder(pcName ?? Environment.MachineName);
    }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = RunAsync(_cts.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try { await ShipOnceAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Problem("log copy pass failed: " + ex.Message); }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One pass: uploads every recent log/crash file that changed since its last upload. Returns how many.</summary>
    public async Task<int> ShipOnceAsync(CancellationToken ct = default)
    {
        if (_target() is not { } target || !Directory.Exists(_logsDir)) return 0;
        var shipped = 0;
        var since = DateTime.UtcNow - RecentFiles;
        foreach (var file in Directory.EnumerateFiles(_logsDir).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (!LogName().IsMatch(name)) continue;
            var info = new FileInfo(file);
            if (info.LastWriteTimeUtc < since) continue;
            var stamp = (info.LastWriteTimeUtc, info.Length);
            if (_shipped.TryGetValue(name, out var last) && last == stamp) continue;

            if (!await UploadAsync(target, file, name, ct).ConfigureAwait(false)) return shipped; // retried next pass
            _shipped[name] = stamp;
            shipped++;
        }
        if (shipped > 0 && _lastProblem is not null)
        {
            _lastProblem = null;
            _logger.LogInformation("Log copies to the cloud work again");
        }
        return shipped;
    }

    private async Task<bool> UploadAsync(LogShipTarget target, string file, string name, CancellationToken ct)
    {
        byte[] body;
        try { body = Gzip(Redact(await ReadSharedAsync(file, ct).ConfigureAwait(false))); }
        catch (IOException ex) { Problem($"could not read {name}: {ex.Message}"); return false; }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(target.Url, $"{_pc}/{name}.gz"))
            {
                Content = new ByteArrayContent(body),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Key);
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return true;
            Problem($"the logs Worker answered {(int)response.StatusCode}" +
                    (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ? " (its LOG_KEY isn't the cloud upload key)" : ""));
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Problem("could not reach the logs Worker: " + ex.Message);
            return false;
        }
    }

    /// <summary>Logged once per kind of problem (not every minute), so the log copies don't fill the log itself.</summary>
    private void Problem(string what)
    {
        if (what == _lastProblem) return;
        _lastProblem = what;
        _logger.LogWarning("Log copies to the cloud: {Problem}", what);
    }

    private static async Task<string> ReadSharedAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    internal static byte[] Gzip(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }

    /// <summary>
    /// Blanks out the part of a link that grants access: phone pairing codes, host login codes, reachability codes and
    /// guest link keys (/e/&lt;slug&gt;-&lt;token&gt;), and any bearer token. Everything else stays as written.
    /// </summary>
    internal static string Redact(string text) => Bearer().Replace(SecretLink().Replace(text, "$1…"), "Bearer …");

    /// <summary>Folder name for this PC in the bucket: letters, digits and hyphens only (the Worker checks it).</summary>
    internal static string PcFolder(string name)
    {
        var clean = Regex.Replace(name, "[^A-Za-z0-9-]", "-").Trim('-');
        if (clean.Length > 40) clean = clean[..40];
        return clean.Length == 0 ? "pc" : clean;
    }

    // app-YYYYMMDD.log (Serilog daily files, plus _NNN when a day's file grew too large is not used here) and crash files.
    [GeneratedRegex(@"^(app-\d{8}\.log|crash-\d{8}-\d{6}\.txt)$")]
    private static partial Regex LogName();

    [GeneratedRegex(@"(/(?:camera/pair|host/login|reach)/|/e/)[A-Za-z0-9_-]+")]
    private static partial Regex SecretLink();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._~+/=-]+")]
    private static partial Regex Bearer();

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts.Dispose();
    }
}
