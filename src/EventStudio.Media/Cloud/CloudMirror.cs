using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Core.Security;
using EventStudio.Media.Pipeline;
using Microsoft.Extensions.Logging;

namespace EventStudio.Media.Cloud;

/// <summary>What the Studio shows about cloud delivery (D-065).</summary>
public sealed record CloudMirrorStatus(
    bool Active,
    bool Healthy,
    DateTimeOffset? LastUploadAt,
    int SegmentsUploaded,
    long BytesUploaded,
    string? LastError,
    CloudOffReason? OffReason = null)
{
    public static readonly CloudMirrorStatus Off = new(false, true, null, 0, 0, null);
}

/// <summary>
/// D-065: uploads the live event's HLS output to cloud storage so guests download it from there instead of from the
/// PC — one upload serves any number of guests. Each pass uploads every new chunk the playlist lists, THEN the
/// playlist itself, so a guest is never told about a chunk that is not there yet. Chunks are numbered and uploaded in
/// order; the last one uploaded is remembered in the live folder so a resumed event does not upload everything again.
/// While uploads keep failing (<see cref="UnhealthyAfter"/>) <see cref="PlaylistUrl"/> returns null and guests are sent
/// to the PC instead.
/// </summary>
public sealed partial class CloudMirror : ICloudMedia, ILiveMirror, IDisposable
{
    public const string UploadKeySecret = "cloud-upload-key";
    private const string PathKeySecret = "cloud-path-key";
    internal const string MarkerFile = ".cloud-uploaded";

    private readonly HttpClient _http;
    private readonly AppPaths _paths;
    private readonly Func<CloudDeliveryConfig?> _config;
    private readonly byte[] _pathKey;
    private readonly TimeProvider _time;
    private readonly ILogger<CloudMirror> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, DateTimeOffset> _complete = [];

    private Run? _run;
    private CloudMirrorStatus _status = CloudMirrorStatus.Off;

    public CloudMirror(HttpClient http, AppPaths paths, ISecretStore secrets, Func<CloudDeliveryConfig?> config,
        TimeProvider time, ILogger<CloudMirror> logger)
    {
        _http = http;
        _paths = paths;
        _config = config;
        _time = time;
        _logger = logger;
        _pathKey = secrets.GetOrCreate(PathKeySecret, () => RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>How often the live folder is checked for a new chunk (chunks are 2 s long).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Guests are sent to the PC when a new playlist has waited this long without reaching the cloud.</summary>
    public TimeSpan UnhealthyAfter { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>Delays between attempts of one upload.</summary>
    public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    /// <summary>
    /// While live the cloud playlist lists only the newest chunks (default 300 = 10 minutes): the full playlist grows to
    /// ~560 KB by hour 3 and is uploaded every 2 s and fetched by every guest every 2 s. At End the full playlist is
    /// uploaded for the replay. Guests can rewind within this window while live.
    /// </summary>
    public int LiveWindowSegments { get; set; } = 300;

    /// <summary>
    /// Finished events are served from the cloud this long; the bucket deletes objects after 7 days, so afterwards
    /// guests go to the PC instead of hitting missing files.
    /// </summary>
    public TimeSpan ReplayLifetime { get; set; } = TimeSpan.FromDays(6);

    /// <summary>
    /// Whether guests of this event should use the cloud changed (first upload, uploads failing, recovered). The app
    /// tells guests to re-check, so they move to the PC and back without waiting for their own player to fail.
    /// </summary>
    public event Action<Guid>? UsableChanged;

    /// <summary>How long <see cref="FinishAsync"/> keeps trying to upload the end of the event.</summary>
    public TimeSpan FinishTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Why cloud delivery is off, for the log and the Studio at Go Live (set by the app from Settings).</summary>
    public Func<CloudOffReason?>? OffReason { get; set; }

    public CloudMirrorStatus Status { get { lock (_lock) return _status; } }

    public event Action<CloudMirrorStatus>? StatusChanged;

    /// <summary>
    /// Unguessable folder name for an event in the bucket: the bucket is public, so the address itself is the secret
    /// (guests only learn it from the event page after the link/PIN check, SEC-04). Stable across restarts.
    /// </summary>
    public static string EventKey(byte[] pathKey, Guid eventId) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(pathKey, eventId.ToByteArray()).AsSpan(0, 16));

    internal string EventKey(Guid eventId) => EventKey(_pathKey, eventId);

    public string? Origin => _config()?.MediaOrigin;

    public string? PlaylistUrl(Guid eventId)
    {
        if (_config() is not { } c) return null;
        lock (_lock)
        {
            var live = _run is { } r && r.EventId == eventId && r.Ready && Healthy(r);
            var replay = _complete.TryGetValue(eventId, out var at) && _time.GetUtcNow() - at < ReplayLifetime;
            if (!live && !replay) return null;
        }
        return $"{c.MediaUrl.AbsoluteUri.TrimEnd('/')}/{EventKey(eventId)}/{PipelineBuilder.PlaylistName}";
    }

    public bool IsActive(Guid eventId)
    {
        lock (_lock) return _run?.EventId == eventId;
    }

    public bool IsReady(Guid eventId)
    {
        lock (_lock) return _run is { } r && r.EventId == eventId && r.Ready;
    }

    public void Start(Guid eventId)
    {
        _ = StopAsync(); // a different event (or a restart of this one): the old loop ends on its own
        if (_config() is not { } config)
        {
            // Say so: an unticked box or a missing key otherwise looks exactly like working cloud delivery.
            var why = OffReason?.Invoke() ?? new CloudOffReason("cloud delivery is off", false);
            _logger.Log(why.Problem ? LogLevel.Warning : LogLevel.Information,
                "Cloud delivery is off for event {EventId}: {Reason}. Guests watch from this PC", eventId, why.Text);
            SetStatus(CloudMirrorStatus.Off with { OffReason = why });
            return;
        }
        var run = new Run(eventId, config, _paths.EventLiveDir(eventId), ReadMarker(_paths.EventLiveDir(eventId)));
        // Health also changes with time alone (a stuck upload): re-check every second, not only after each attempt.
        run.HealthTimer = new Timer(_ => Publish(run), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        lock (_lock)
        {
            _complete.Remove(eventId);
            _run = run;
        }
        _logger.LogInformation("Cloud delivery: uploading event {EventId} to {Media} (from chunk {Next})", eventId,
            config.MediaOrigin, run.LastSegment + 1);
        SetStatus(new CloudMirrorStatus(true, true, null, 0, 0, null));
        run.Loop = Task.Run(() => LoopAsync(run));
    }

    public async Task FinishAsync(Guid eventId)
    {
        Run? run;
        lock (_lock) run = _run?.EventId == eventId ? _run : null;
        if (run is null) return;
        await run.CancelAsync().ConfigureAwait(false);

        // The playlist now ends with #EXT-X-ENDLIST: keep trying until that version is in the cloud.
        var deadline = _time.GetUtcNow() + FinishTimeout;
        var done = false;
        while (!done && _time.GetUtcNow() < deadline)
        {
            try
            {
                await PassAsync(run, CancellationToken.None).ConfigureAwait(false);
                done = run.UploadedPlaylist?.Contains(HlsPlaylist.EndTag, StringComparison.Ordinal) == true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                Fail(run, ex);
            }
            if (!done) await Task.Delay(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
        }
        bool idle;
        lock (_lock)
        {
            if (done) _complete[eventId] = _time.GetUtcNow();
            if (_run == run) _run = null;
            idle = _run is null;
        }
        if (done) _logger.LogInformation("Cloud delivery: event {EventId} finished ({Segments} chunks, {Mb:0} MB)", eventId, run.Segments, run.Bytes / 1e6);
        else _logger.LogWarning("Cloud delivery: could not upload the end of event {EventId}; guests watch the replay from this PC", eventId);
        if (idle) SetStatus(CloudMirrorStatus.Off);
    }

    public async Task StopAsync()
    {
        Run? run;
        lock (_lock)
        {
            run = _run;
            _run = null;
        }
        if (run is null) return;
        await run.CancelAsync().ConfigureAwait(false);
        lock (_lock)
        {
            if (_run is not null) return; // Start() began another event meanwhile: its status stands
        }
        SetStatus(CloudMirrorStatus.Off);
    }

    private async Task LoopAsync(Run run)
    {
        while (!run.Token.IsCancellationRequested)
        {
            try
            {
                await PassAsync(run, run.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                Fail(run, ex);
            }
            try
            {
                await Task.Delay(PollInterval, _time, run.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass: new chunks first, then the playlist that lists them.</summary>
    internal async Task PassAsync(Run run, CancellationToken ct)
    {
        var playlistPath = Path.Combine(run.Dir, PipelineBuilder.PlaylistName);
        var text = ReadShared(playlistPath);
        if (text is null || text == run.SourcePlaylist) return;
        lock (_lock) run.PendingSince ??= _time.GetUtcNow();

        var key = EventKey(run.EventId);
        foreach (var (name, number) in Segments(text))
        {
            if (number <= run.LastSegment) continue;
            var file = Path.Combine(run.Dir, name);
            var bytes = ReadSharedBytes(file);
            if (bytes is null)
            {
                _logger.LogWarning("Cloud delivery: {File} is listed but missing; skipped", name);
            }
            else
            {
                await PutAsync(run.Config, $"{key}/{name}", bytes, "video/mp2t", ct).ConfigureAwait(false);
                run.Bytes += bytes.Length;
                run.Segments++;
            }
            run.LastSegment = number;
            WriteMarker(run.Dir, number);
        }

        var upload = text.Contains(HlsPlaylist.EndTag, StringComparison.Ordinal) ? text : LiveWindow(text, LiveWindowSegments);
        await PutAsync(run.Config, $"{key}/{PipelineBuilder.PlaylistName}", Encoding.UTF8.GetBytes(upload), "application/vnd.apple.mpegurl", ct)
            .ConfigureAwait(false);
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            run.SourcePlaylist = text;
            run.UploadedPlaylist = upload;
            run.PendingSince = null;
            run.Ready = true;
            run.LastUploadAt = now;
            run.Failures = 0;
        }
        if (run.LastError is not null) _logger.LogInformation("Cloud delivery: uploads work again");
        run.LastError = null;
        Publish(run);
    }

    private async Task PutAsync(CloudDeliveryConfig config, string objectKey, byte[] body, string contentType, CancellationToken ct)
    {
        var url = new Uri($"{config.UploadUrl.AbsoluteUri.TrimEnd('/')}/{objectKey}");
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.UploadKey);
            try
            {
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return;
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new HttpRequestException("the upload key was refused — check it in Settings → Cloud delivery", null, response.StatusCode);
                if (attempt >= RetryDelays.Length || (int)response.StatusCode is >= 400 and < 500 and not 408 and not 429)
                    throw new HttpRequestException($"upload refused ({(int)response.StatusCode})", null, response.StatusCode);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null && attempt < RetryDelays.Length)
            {
                // network error: retry below
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < RetryDelays.Length)
            {
                // timeout: retry below
            }
            await Task.Delay(RetryDelays[attempt], _time, ct).ConfigureAwait(false);
        }
    }

    private void Fail(Run run, Exception ex)
    {
        int failures;
        lock (_lock) failures = ++run.Failures;
        var message = ex is HttpRequestException h ? h.Message : ex.GetType().Name + ": " + ex.Message;
        // Log the first failure of a streak and then every 20th, not one line every 250 ms.
        if (failures == 1 || failures % 20 == 0)
            _logger.LogWarning("Cloud delivery: upload failed ({Count} in a row): {Message}", failures, message);
        run.LastError = message;
        Publish(run);
    }

    private bool Healthy(Run r) => r.PendingSince is not { } since || _time.GetUtcNow() - since < UnhealthyAfter;

    private void Publish(Run run)
    {
        CloudMirrorStatus s;
        bool usableChanged;
        lock (_lock)
        {
            if (_run != run) return;
            var healthy = Healthy(run);
            s = new CloudMirrorStatus(true, healthy, run.LastUploadAt, run.Segments, run.Bytes, run.LastError);
            var usable = run.Ready && healthy;
            usableChanged = usable != run.Usable;
            run.Usable = usable;
        }
        SetStatus(s);
        if (usableChanged)
        {
            _logger.LogInformation("Cloud delivery: guests of event {EventId} now watch from {Where}", run.EventId, s.Healthy ? "the cloud" : "this PC");
            UsableChanged?.Invoke(run.EventId);
        }
    }

    /// <summary>
    /// Deletes the event's files from the cloud (event deleted on the PC). Cloudflare's edge may keep already-fetched
    /// chunks up to a day (cache rule). Returns false when cloud delivery isn't set up or the delete failed.
    /// </summary>
    public async Task<bool> DeleteEventAsync(Guid eventId, CancellationToken ct = default)
    {
        lock (_lock) _complete.Remove(eventId);
        if (_config() is not { } config) return false;
        var url = new Uri($"{config.UploadUrl.AbsoluteUri.TrimEnd('/')}/{EventKey(eventId)}");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.UploadKey);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Cloud delivery: deleted event {EventId} from the cloud", eventId);
                return true;
            }
            _logger.LogWarning("Cloud delivery: deleting event {EventId} from the cloud failed ({Status})", eventId, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Cloud delivery: deleting event {EventId} from the cloud failed: {Message}", eventId, ex.Message);
        }
        return false;
    }

    private static bool IsSegmentTag(string line) =>
        line.StartsWith("#EXTINF", StringComparison.Ordinal) || line.StartsWith("#EXT-X-PROGRAM-DATE-TIME", StringComparison.Ordinal)
        || line == "#EXT-X-DISCONTINUITY" || line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal) || line == "#EXT-X-GAP";

    /// <summary>
    /// The newest <paramref name="keep"/> chunks of a live playlist as a sliding-window playlist. Chunk sequence numbers
    /// (EXT-X-MEDIA-SEQUENCE, EXT-X-DISCONTINUITY-SEQUENCE) stay those of the full playlist, so players move seamlessly
    /// to the full playlist uploaded at End. EXT-X-PLAYLIST-TYPE:EVENT is dropped (an EVENT playlist may not lose chunks).
    /// </summary>
    internal static string LiveWindow(string playlist, int keep)
    {
        var header = new List<string>();
        var blocks = new List<List<string>>();
        var current = new List<string>();
        long mediaSequence = 0, discontinuitySequence = 0;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (blocks.Count == 0 && current.Count == 0 && line[0] == '#' && !IsSegmentTag(line))
            {
                if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)) long.TryParse(line.AsSpan(22), System.Globalization.CultureInfo.InvariantCulture, out mediaSequence);
                else if (line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:", StringComparison.Ordinal)) long.TryParse(line.AsSpan(30), System.Globalization.CultureInfo.InvariantCulture, out discontinuitySequence);
                else if (!line.StartsWith("#EXT-X-PLAYLIST-TYPE", StringComparison.Ordinal)) header.Add(line);
                continue;
            }
            if (line == HlsPlaylist.EndTag) continue;
            current.Add(line);
            if (line[0] != '#')
            {
                blocks.Add(current);
                current = [];
            }
        }

        var skip = Math.Max(0, blocks.Count - Math.Max(1, keep));
        for (var i = 0; i < skip; i++)
            if (blocks[i].Contains("#EXT-X-DISCONTINUITY")) discontinuitySequence++;
        var sb = new StringBuilder();
        foreach (var h in header) sb.Append(h).Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:").Append((mediaSequence + skip).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        if (discontinuitySequence > 0)
            sb.Append("#EXT-X-DISCONTINUITY-SEQUENCE:").Append(discontinuitySequence.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        for (var i = skip; i < blocks.Count; i++)
            foreach (var l in blocks[i]) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private void SetStatus(CloudMirrorStatus s)
    {
        lock (_lock)
        {
            if (_status == s) return;
            _status = s;
        }
        StatusChanged?.Invoke(s);
    }

    [GeneratedRegex(@"^seg_(\d{5,9})\.ts$")]
    private static partial Regex SegmentName();

    /// <summary>Chunk file names the playlist lists, in order, with their numbers.</summary>
    internal static IEnumerable<(string Name, int Number)> Segments(string playlist)
    {
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var m = SegmentName().Match(line);
            if (m.Success) yield return (line, int.Parse(m.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static string? ReadShared(string path)
    {
        var bytes = ReadSharedBytes(path);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Reads a file FFmpeg may be replacing at the same moment; null when it is missing or busy.</summary>
    private static byte[]? ReadSharedBytes(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static int ReadMarker(string dir)
    {
        try
        {
            var text = File.ReadAllText(Path.Combine(dir, MarkerFile)).Trim();
            return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return -1;
        }
    }

    private static void WriteMarker(string dir, int number) =>
        File.WriteAllText(Path.Combine(dir, MarkerFile), number.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public void Dispose() => _ = StopAsync();

    /// <summary>One event being uploaded.</summary>
    internal sealed class Run(Guid eventId, CloudDeliveryConfig config, string dir, int lastSegment)
    {
        private readonly CancellationTokenSource _cts = new();
        public Guid EventId { get; } = eventId;
        public CloudDeliveryConfig Config { get; } = config;
        public string Dir { get; } = dir;
        public int LastSegment { get; set; } = lastSegment;
        /// <summary>The local playlist last mirrored, and what was uploaded for it (a live window of it, or all of it).</summary>
        public string? SourcePlaylist { get; set; }
        public string? UploadedPlaylist { get; set; }
        public bool Usable { get; set; }
        public Timer? HealthTimer { get; set; }
        public DateTimeOffset? PendingSince { get; set; }
        public DateTimeOffset? LastUploadAt { get; set; }
        public bool Ready { get; set; }
        public int Failures { get; set; }
        public int Segments { get; set; }
        public long Bytes { get; set; }
        public string? LastError { get; set; }
        public Task? Loop { get; set; }
        public CancellationToken Token => _cts.Token;

        public async Task CancelAsync()
        {
            HealthTimer?.Dispose();
            if (!_cts.IsCancellationRequested) await _cts.CancelAsync().ConfigureAwait(false);
            if (Loop is { } loop)
            {
                try { await loop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
