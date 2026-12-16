using System.Diagnostics;
using SysProcess = System.Diagnostics.Process;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EventStudio.Core;
using EventStudio.Core.Phone;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Phone;

/// <summary>
/// Runs the bundled MediaMTX for the phone camera (FR-PHONE-03, D-050) and keeps it running: the phone publishes
/// over WebRTC (WHIP, relayed by the web server after its pairing check), FFmpeg reads <see cref="ReadUrl"/>.
/// Polls MediaMTX's local API once a second for <see cref="Status"/> (is a phone sending, is FFmpeg reading).
/// </summary>
public sealed class PhoneRelay : IPhoneRelay, IAsyncDisposable
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly MediaMtxLocator _locator;
    private readonly AppPaths _paths;
    private readonly ILogger _logger;
    private readonly MediaMtxOptions _options;
    private readonly HttpClient _http;
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;
    private Task _supervisor = Task.CompletedTask;
    private Task _poller = Task.CompletedTask;
    private SysProcess? _process;
    private TaskCompletionSource _restart = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyList<string> _publicHosts = [];
    private (string Host, int Port)? _tcpFallback;

    /// <summary>
    /// D-060: offer phones a last-resort route on the HTTPS port (the web server passes it through to the media port).
    /// <paramref name="host"/> is the domain or public IP; null turns it off.
    /// </summary>
    public void SetTcpFallback(string? host, int port) => _tcpFallback = string.IsNullOrWhiteSpace(host) ? null : (host.Trim(), port);
    // D-121: one status and byte history per camera (index: Slot(role)); all under _lock.
    private readonly PhoneFeedStatus[] _statuses = [PhoneFeedStatus.None, PhoneFeedStatus.None];
    private CameraRole _active = CameraRole.Main;
    private DateTimeOffset? _mainTroubleAt; // the main phone's camera stalled on air (it then has to prove itself again)
    private DateTimeOffset _lastNotified; // D-076: last StatusChanged (Update runs on the single poll loop)
    private string? _unavailable = "The phone camera relay has not started yet.";

    public PhoneRelay(MediaMtxLocator locator, AppPaths paths, ILogger<PhoneRelay>? logger = null, MediaMtxOptions? options = null,
        HttpClient? http = null)
    {
        _locator = locator;
        _paths = paths;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _options = options ?? new MediaMtxOptions();
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public event Action? StatusChanged;
    public event Action<CameraRole>? CameraRestartRequested;

    /// <summary>D-121: the camera on air changed (<see cref="Active"/>); a live pipeline restarts on the new one.</summary>
    public event Action? ActiveChanged;

    /// <summary>
    /// D-121: how long the main phone must send video steadily (since it connected, or since its camera stalled on air)
    /// before it replaces the backup phone on air again. Each switch costs guests a few seconds, so a main phone whose
    /// connection comes and goes doesn't take the picture back at every return.
    /// </summary>
    public TimeSpan ReturnAfter { get; set; } = TimeSpan.FromSeconds(30);
    public event Action? LimitsChanged;
    private PhoneLimits? _limits;

    /// <summary>Limits for the phone (pass-through: the Studio's preset, D-061); null lets the phone choose.</summary>
    public PhoneLimits? Limits => _limits;

    public void SetLimits(PhoneLimits? limits)
    {
        if (limits == _limits) return;
        _limits = limits;
        _logger.LogInformation(limits is null ? "Phone quality: chosen on the phone" : "Phone quality set by the Studio: {Width}×{Height}, up to {Kbps} kbps",
            limits?.Width, limits?.Height, limits?.MaxKbps);
        LimitsChanged?.Invoke();
    }

    /// <summary>
    /// No video frames from a connected phone (the live stall watchdog). An iPhone can stop its camera (Control Center,
    /// an interruption) while the connection and the sound carry on (D-056): then only a camera restart helps. But when
    /// the phone is still sending video, FFmpeg is the one stuck (D-067): the pipeline restart alone fixes it in about
    /// 2 seconds, while a camera restart takes the phone about 20. A second stall within a minute restarts the camera.
    /// D-096: a start that got no picture at all while the phone was already sending (<paramref name="warmStartFailed"/>)
    /// goes straight to a camera restart: in three logged cases (the phone turned at Go live) the pipeline restart never
    /// helped and the camera restart always did.
    /// D-121: when the other phone is sending video, it goes on air at once instead of waiting for the camera restart.
    /// </summary>
    public void OnPipelineStalled(bool warmStartFailed = false)
    {
        var now = DateTimeOffset.UtcNow;
        CameraRole role;
        double? kbps;
        bool otherReady;
        lock (_lock)
        {
            role = _active;
            if (!_statuses[Slot(role)].Connected) return;
            kbps = Kbps(_samples[Slot(role)], now, RateWindow);
            otherReady = _statuses[Slot(Other(role))].IsSendingVideo(now);
        }
        if (!RestartCamera(kbps, _lastPipelineOnlyRestart, now, warmStartFailed))
        {
            _lastPipelineOnlyRestart = now;
            _logger.LogWarning("The phone is still sending video ({Kbps:0} kbps): restarting only the pipeline, not the phone's camera", kbps);
            return;
        }
        _logger.LogWarning(kbps is { } k
            ? "No video from the {Phone} although it is connected ({Kbps:0} kbps arriving): asking it to restart its camera"
            : "No video from the {Phone} although it is connected: asking it to restart its camera", Name(role), kbps);
        if (otherReady)
        {
            lock (_lock)
            {
                _active = Other(role);
                if (role == CameraRole.Main) _mainTroubleAt = now;
            }
            _logger.LogWarning("The {Other} is on air now (the {Phone}'s camera stalled)", Name(Other(role)), Name(role));
            ActiveChanged?.Invoke();
            StatusChanged?.Invoke();
        }
        CameraRestartRequested?.Invoke(role);
    }

    internal static int Slot(CameraRole role) => role == CameraRole.Backup ? 1 : 0;
    private static CameraRole Other(CameraRole role) => role == CameraRole.Backup ? CameraRole.Main : CameraRole.Backup;
    /// <summary>For log lines: "phone" stays the main phone's name, as in earlier logs.</summary>
    internal static string Name(CameraRole role) => role == CameraRole.Backup ? "backup phone" : "phone";

    /// <summary>
    /// D-121: which camera goes on air (pure, unit-tested). The main phone unless it sends no video and the backup does;
    /// the backup stays on until it stops, or the main phone has sent video (not only sound) steadily for
    /// <paramref name="returnAfter"/>, counted from its connection and from its last camera stall on air.
    /// </summary>
    internal static CameraRole Choose(CameraRole active, PhoneFeedStatus main, PhoneFeedStatus backup, double? mainKbps,
        DateTimeOffset? mainTroubleAt, DateTimeOffset now, TimeSpan returnAfter)
    {
        var mainOk = main.IsSendingVideo(now);
        var backupOk = backup.IsSendingVideo(now);
        if (active == CameraRole.Main) return !mainOk && backupOk ? CameraRole.Backup : CameraRole.Main;
        if (!backupOk) return mainOk ? CameraRole.Main : CameraRole.Backup;
        var since = mainTroubleAt is { } t && (main.ConnectedAt is not { } c || t > c) ? mainTroubleAt : main.ConnectedAt;
        return mainOk && mainKbps >= VideoKbps && since is { } s && now - s >= returnAfter ? CameraRole.Main : CameraRole.Backup;
    }

    /// <summary>Sound alone (Opus) is well below this; any video is well above it.</summary>
    internal const double VideoKbps = 300;
    internal static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PipelineOnlyCooldown = TimeSpan.FromMinutes(1);
    private DateTimeOffset? _lastPipelineOnlyRestart;
    private readonly Queue<(DateTimeOffset At, long Bytes)>[] _samples = [new(), new()]; // per camera, under _lock

    /// <summary>Whether a stall needs the phone's camera restarted (pure, unit-tested).</summary>
    internal static bool RestartCamera(double? kbps, DateTimeOffset? lastPipelineOnlyRestart, DateTimeOffset now, bool warmStartFailed = false) =>
        warmStartFailed || kbps is not { } k || k < VideoKbps || (lastPipelineOnlyRestart is { } last && now - last < PipelineOnlyCooldown);

    /// <summary>D-096: connected this long and sending video = a pipeline starting now should see frames within seconds.</summary>
    internal static readonly TimeSpan WarmAfter = TimeSpan.FromSeconds(15);

    /// <summary>D-096: whether the phone is already sending video, long enough that it isn't still starting (pure).</summary>
    public static bool Warm(PhoneFeedStatus s, DateTimeOffset now) =>
        s.IsSendingVideo(now) && s.ConnectedAt is { } since && now - since >= WarmAfter;

    /// <summary>What the phone sent over the last <paramref name="window"/>, from the once-a-second byte counts.</summary>
    internal static double? Kbps(IEnumerable<(DateTimeOffset At, long Bytes)> samples, DateTimeOffset now, TimeSpan window)
    {
        var recent = samples.Where(x => now - x.At <= window + TimeSpan.FromSeconds(1)).ToList();
        if (recent.Count < 2) return null;
        var (first, last) = (recent[0], recent[^1]);
        var seconds = (last.At - first.At).TotalSeconds;
        return seconds < 1 || last.Bytes < first.Bytes ? null : (last.Bytes - first.Bytes) * 8 / seconds / 1000;
    }
    public PhoneFeedStatus Status { get { lock (_lock) return _statuses[Slot(_active)]; } }
    public PhoneFeeds Feeds { get { lock (_lock) return new PhoneFeeds(_statuses[0], _statuses[1], _active); } }
    /// <summary>D-121: the camera on air.</summary>
    public CameraRole Active { get { lock (_lock) return _active; } }
    public string? UnavailableReason { get { lock (_lock) return _unavailable; } }
    public MediaMtxOptions Options => _options;

    /// <summary>Where FFmpeg reads the phone on air (local only).</summary>
    public string ReadUrl => ReadUrlFor(Active);

    /// <remarks>D-110: SRT (MPEG-TS) keeps sound and picture on one clock; 50 ms latency is plenty on this PC.</remarks>
    public string ReadUrlFor(CameraRole role) =>
        $"srt://127.0.0.1:{_options.SrtPort}?streamid=read:{MediaMtxConfig.PathFor(role)}&latency=50000";

    /// <summary>Local publish address with the relay's credentials — for tests and diagnostics, never shown to phones.</summary>
    public string LocalPublishUrl => LocalPublishUrlFor(CameraRole.Main);

    public string LocalPublishUrlFor(CameraRole role) =>
        $"rtsp://{MediaMtxConfig.PublishUser}:{_password}@127.0.0.1:{_options.RtspPort}/{MediaMtxConfig.PathFor(role)}";

    private Uri Api(string path) => new($"http://127.0.0.1:{_options.ApiPort}/v3/{path}");
    private Uri Whip(CameraRole role, string? session = null) =>
        new($"http://127.0.0.1:{_options.WebRtcHttpPort}/{MediaMtxConfig.PathFor(role)}/whip{(session is null ? "" : "/" + session)}");

    /// <param name="publicHosts">Domain and/or public IP for phones on mobile data (see <see cref="MediaMtxConfig.Build"/>).</param>
    public void Start(IEnumerable<string>? publicHosts = null)
    {
        if (_cts is not null) return;
        _publicHosts = publicHosts?.ToList() ?? [];
        _cts = new CancellationTokenSource();
        _supervisor = Task.Run(() => SuperviseAsync(_cts.Token));
        _poller = Task.Run(() => PollAsync(_cts.Token));
    }

    /// <summary>New domain / public IP (Settings): MediaMTX restarts with them unless a phone is sending right now.</summary>
    public void SetPublicHosts(IEnumerable<string> hosts)
    {
        var list = hosts.ToList();
        if (list.SequenceEqual(_publicHosts)) return;
        _publicHosts = list;
        if (Feeds is { } f && (f.Main.Connected || f.Backup.Connected))
        {
            _logger.LogInformation("Phone relay: new public address takes effect when the phone reconnects");
            return;
        }
        _restart.TrySetResult();
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var exe = _locator.Find();
            if (exe is null)
            {
                SetUnavailable("The phone camera relay (MediaMTX) is missing. Reinstall EventStudio.");
                _logger.LogWarning("MediaMTX not found: the phone camera is unavailable");
                return;
            }
            var started = DateTime.UtcNow;
            try
            {
                var dir = Path.Combine(_paths.DataRoot, "mediamtx");
                Directory.CreateDirectory(dir);
                StopLeftoverRelay(dir);
                var config = Path.Combine(dir, "mediamtx.yml");
                await File.WriteAllTextAsync(config, MediaMtxConfig.Build(_options, _password, _publicHosts), ct).ConfigureAwait(false);
                var psi = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = dir,
                };
                psi.ArgumentList.Add(config);
                var p = SysProcess.Start(psi) ?? throw new InvalidOperationException("MediaMTX did not start.");
                _process = p;
                // Ends with the app, even after a crash: never leaves the ports taken (D-056).
                if (OperatingSystem.IsWindows() && !EventStudio.Media.Process.ChildProcessJob.Attach(p))
                    _logger.LogWarning("Phone relay could not be tied to EventStudio's lifetime");
                await File.WriteAllTextAsync(Path.Combine(dir, "relay.pid"), $"{p.Id} {Environment.ProcessId}", ct).ConfigureAwait(false);
                _restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = PumpAsync(p.StandardOutput);
                _ = PumpAsync(p.StandardError);
                _logger.LogInformation("Phone relay started (MediaMTX, media port {Port} UDP/TCP, public hosts: {Hosts})",
                    _options.MediaPort, _publicHosts.Count == 0 ? "none (same Wi-Fi only)" : string.Join(", ", _publicHosts));
                SetUnavailable(null);

                var exited = p.WaitForExitAsync(ct);
                var which = await Task.WhenAny(exited, _restart.Task).ConfigureAwait(false);
                if (which == _restart.Task && !p.HasExited)
                {
                    _logger.LogInformation("Phone relay: restarting with new settings");
                    Kill(p);
                    failures = 0;
                    continue;
                }
                await exited.ConfigureAwait(false);
                _logger.LogWarning("Phone relay (MediaMTX) exited (code {Code})", p.ExitCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Phone relay (MediaMTX) failed to start");
            }
            SetUnavailable("The phone camera relay stopped — restarting. If this repeats, another program may be using port " +
                           $"{_options.MediaPort}, {_options.RtspPort}, {_options.SrtPort}, {_options.WebRtcHttpPort} or {_options.ApiPort}.");
            failures = DateTime.UtcNow - started > TimeSpan.FromMinutes(1) ? 1 : failures + 1;
            try { await Task.Delay(Backoff[Math.Min(failures - 1, Backoff.Length - 1)], ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PumpAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Contains(" ERR ", StringComparison.Ordinal) || line.Contains(" WAR ", StringComparison.Ordinal))
                    _logger.LogWarning("[mediamtx] {Line}", line);
                else
                    _logger.LogInformation("[mediamtx] {Line}", line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* process ended */ }
    }

    /// <summary>
    /// A MediaMTX left behind by a crash of the app would hold the ports: stop it — but only one this data folder's
    /// app started (relay.pid: relay pid + app pid) and only if that app is gone. Two copies of EventStudio used to stop
    /// each other's relay in a loop (D-056).
    /// </summary>
    private void StopLeftoverRelay(string dir)
    {
        var file = Path.Combine(dir, "relay.pid");
        if (!File.Exists(file)) return;
        try
        {
            var parts = File.ReadAllText(file).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], out var relayPid) || !int.TryParse(parts[1], out var appPid)) return;
            if (appPid != Environment.ProcessId && IsRunning(appPid)) return; // its app still runs: not ours to stop
            using var relay = SysProcess.GetProcessById(relayPid);
            if (!relay.ProcessName.Equals("mediamtx", StringComparison.OrdinalIgnoreCase)) return;
            _logger.LogInformation("Stopping a phone relay left over from an earlier run (pid {Pid})", relayPid);
            Kill(relay);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                                       or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { /* gone */ }
    }

    private static bool IsRunning(int pid)
    {
        try { using var p = SysProcess.GetProcessById(pid); return !p.HasExited; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static void Kill(SysProcess p)
    {
        try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
        catch (InvalidOperationException) { }
    }

    private void SetUnavailable(string? reason)
    {
        bool changed;
        lock (_lock)
        {
            changed = _unavailable != reason;
            _unavailable = reason;
        }
        if (changed) StatusChanged?.Invoke();
    }

    // ------------------------------------------------------------------ status
    private static readonly CameraRole[] Roles = [CameraRole.Main, CameraRole.Backup];

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var tell = false;
                foreach (var role in Roles)
                {
                    if (_process is null || _process.HasExited) { tell |= Update(role, null); continue; }
                    try
                    {
                        using var doc = JsonDocument.Parse(await _http.GetStringAsync(Api($"paths/get/{MediaMtxConfig.PathFor(role)}"), ct).ConfigureAwait(false));
                        tell |= Update(role, doc.RootElement);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
                    {
                        tell |= Update(role, null); // starting up, or restarting
                    }
                }
                ChooseActive(tell);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One camera's status from MediaMTX; true when the Studio and phone pages should hear of it now.</summary>
    private bool Update(CameraRole role, JsonElement? path)
    {
        PhoneFeedStatus before, after;
        var slot = Slot(role);
        lock (_lock)
        {
            before = _statuses[slot];
            if (path is not { } p || !p.TryGetProperty("online", out var online) || !online.GetBoolean())
            {
                after = before.Connected || before.FeedingPipeline ? PhoneFeedStatus.None : before;
                _samples[slot].Clear();
            }
            else
            {
                var tracks = p.TryGetProperty("tracks", out var t) && t.ValueKind == JsonValueKind.Array
                    ? string.Join(" + ", t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Order())
                    : null;
                var bytes = p.TryGetProperty("inboundBytes", out var b) || p.TryGetProperty("bytesReceived", out b) ? (long)b.GetUInt64() : 0;
                // readerCount from MediaMTX 1.22; the "readers" list in earlier versions.
                var readers = p.TryGetProperty("readerCount", out var r) ? r.GetUInt64()
                    : p.TryGetProperty("readers", out var rl) && rl.ValueKind == JsonValueKind.Array ? (ulong)rl.GetArrayLength() : 0;
                var since = p.TryGetProperty("onlineTime", out var ot) && ot.ValueKind == JsonValueKind.String ? ot.GetDateTimeOffset() : before.ConnectedAt;
                var now = DateTimeOffset.UtcNow;
                after = new PhoneFeedStatus(true, string.IsNullOrEmpty(tracks) ? null : tracks, since,
                    bytes > before.BytesReceived ? now : before.LastDataAt, bytes, readers > 0);
                if (bytes < before.BytesReceived) _samples[slot].Clear(); // a new phone session counts from 0
                _samples[slot].Enqueue((now, bytes));
                while (_samples[slot].Count > 20) _samples[slot].Dequeue();
            }
            _statuses[slot] = after;
        }
        if (after == before) return false;
        var name = role == CameraRole.Backup ? "Backup phone camera" : "Phone camera";
        if (after.Connected != before.Connected)
        {
            if (after.Connected) _ = LogSessionAsync(role);
            else _logger.LogInformation("{Name} stopped sending ({Bytes:0.0} MB received)", name, before.BytesReceived / 1_000_000.0);
        }
        if (after.FeedingPipeline != before.FeedingPipeline)
            _logger.LogInformation(after.FeedingPipeline ? "FFmpeg is reading the {Phone} camera" : "FFmpeg stopped reading the {Phone} camera", Name(role));
        return ShouldNotify(before, after, _lastNotified, DateTimeOffset.UtcNow);
    }

    /// <summary>D-121: puts the right camera on air (see <see cref="Choose"/>), then tells the Studio and phones.</summary>
    private void ChooseActive(bool tell)
    {
        CameraRole before, after;
        PhoneFeedStatus main, backup;
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            before = _active;
            (main, backup) = (_statuses[0], _statuses[1]);
            after = Choose(before, main, backup, Kbps(_samples[0], now, RateWindow), _mainTroubleAt, now, ReturnAfter);
            _active = after;
        }
        if (after != before)
        {
            if (after == CameraRole.Backup)
                _logger.LogWarning("No video from the main phone: the backup phone is on air now");
            else if (backup.IsSendingVideo(DateTimeOffset.UtcNow))
                _logger.LogInformation("The main phone has sent video steadily for {Seconds:0} s: it is on air again", ReturnAfter.TotalSeconds);
            else
                _logger.LogWarning("No video from the backup phone: the main phone is on air again");
            ActiveChanged?.Invoke();
            tell = true;
        }
        if (!tell) return;
        _lastNotified = DateTimeOffset.UtcNow;
        StatusChanged?.Invoke();
    }

    /// <summary>D-081: see <see cref="PhoneFeedStatus.IsSendingVideo"/>.</summary>
    public static bool SendingVideo(PhoneFeedStatus s, DateTimeOffset now) => s.IsSendingVideo(now);

    /// <summary>How often the received-data counter alone is passed on (Studio text, phone page) (D-076, F-15c).</summary>
    internal static readonly TimeSpan CounterInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// D-076 (F-15c): the status is polled every second and its byte counter changes every time, which used to send an
    /// update to the phone page and the Studio every second. Now: at once when something people see changes (connected,
    /// tracks, video started, FFmpeg reading), otherwise at most every <see cref="CounterInterval"/>.
    /// </summary>
    internal static bool ShouldNotify(PhoneFeedStatus before, PhoneFeedStatus after, DateTimeOffset lastNotified, DateTimeOffset now) =>
        after.Connected != before.Connected
        || after.MimeType != before.MimeType
        || after.ConnectedAt != before.ConnectedAt
        || after.FeedingPipeline != before.FeedingPipeline
        || after.LastDataAt.HasValue != before.LastDataAt.HasValue
        || now - lastNotified >= CounterInterval;

    /// <summary>Diagnosis: how the phone is connected (Wi-Fi or internet address, UDP or TCP) and its stream.</summary>
    private async Task LogSessionAsync(CameraRole role)
    {
        var name = role == CameraRole.Backup ? "Backup phone camera" : "Phone camera";
        var tracks = Feeds.Of(role).MimeType;
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync(Api("webrtcsessions/list")).ConfigureAwait(false));
            foreach (var s in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                if (s.GetProperty("state").GetString() != "publish" || s.GetProperty("path").GetString() != MediaMtxConfig.PathFor(role)) continue;
                _logger.LogInformation("{Name} connected over WebRTC: {Tracks}; phone {Remote} -> PC {Local}",
                    name, tracks, s.GetProperty("remoteCandidate").GetString(), s.GetProperty("localCandidate").GetString());
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogInformation("{Name} connected over WebRTC: {Tracks}", name, tracks);
        }
    }

    // ------------------------------------------------------------------ WHIP relay
    public async Task<WhipResult> PublishAsync(string offerSdp, string? userAgent, CameraRole role, CancellationToken ct = default)
    {
        if (UnavailableReason is { } why) return new WhipResult(503, null, null, why);
        using var req = new HttpRequestMessage(HttpMethod.Post, Whip(role)) { Content = new StringContent(offerSdp, Encoding.UTF8) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
        Authorize(req);
        if (!string.IsNullOrWhiteSpace(userAgent)) req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.Created)
            {
                _logger.LogWarning("Phone camera WebRTC offer refused by the relay: {Status} {Body}", (int)resp.StatusCode, Trim(body));
                return new WhipResult(resp.StatusCode == HttpStatusCode.BadRequest ? 400 : 502, null, null,
                    "The PC could not accept this phone's video format.");
            }
            var location = resp.Headers.Location?.OriginalString ?? "";
            var session = location[(location.LastIndexOf('/') + 1)..];
            _logger.LogInformation(role == CameraRole.Backup ? "Backup phone camera WebRTC session {Session} accepted"
                : "Phone camera WebRTC session {Session} accepted", session);
            if (_tcpFallback is { } fallback) body = await AddTcpFallbackAsync(body, fallback.Host, fallback.Port, ct).ConfigureAwait(false);
            return new WhipResult(201, body, session, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Phone relay did not answer the WebRTC offer");
            return new WhipResult(503, null, null, "The phone camera relay on the PC is not answering. Try again in a moment.");
        }
    }

    private async Task<string> AddTcpFallbackAsync(string answer, string host, int port, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var ips = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
            return SdpCandidates.AddTcpFallback(answer, ips, port);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Phone video fallback on port {Port} not offered: {Host} didn't resolve ({Reason})", port, host, ex.Message);
            return answer;
        }
    }

    public async Task EndPublishAsync(string sessionId, CameraRole role, CancellationToken ct = default)
    {
        if (!Guid.TryParse(sessionId, out var id)) return;
        using var req = new HttpRequestMessage(HttpMethod.Delete, Whip(role, id.ToString()));
        Authorize(req);
        try { using var _ = await _http.SendAsync(req, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { /* already gone */ }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync(Api("webrtcsessions/list"), ct).ConfigureAwait(false));
            foreach (var s in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                if (s.GetProperty("path").GetString() is not (MediaMtxConfig.PathName or MediaMtxConfig.BackupPathName)) continue;
                using var _ = await _http.PostAsync(Api($"webrtcsessions/kick/{s.GetProperty("id").GetString()}"), null, ct).ConfigureAwait(false);
                _logger.LogInformation("Phone camera disconnected by the PC");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogInformation("Phone relay: nothing to disconnect ({Reason})", ex.Message);
        }
    }

    private void Authorize(HttpRequestMessage req) =>
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{MediaMtxConfig.PublishUser}:{_password}")));

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;

    public async ValueTask DisposeAsync()
    {
        if (_cts is { } cts)
        {
            cts.Cancel();
            try { await Task.WhenAll(_supervisor, _poller).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            cts.Dispose();
            _cts = null;
        }
        if (_process is { } p) { Kill(p); p.Dispose(); _process = null; }
    }
}
