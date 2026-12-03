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
    string? LastError)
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
    private readonly HashSet<Guid> _complete = [];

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

    /// <summary>How long <see cref="FinishAsync"/> keeps trying to upload the end of the event.</summary>
    public TimeSpan FinishTimeout { get; set; } = TimeSpan.FromSeconds(60);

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
            if (!live && !_complete.Contains(eventId)) return null;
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
            SetStatus(CloudMirrorStatus.Off);
            return;
        }
        var run = new Run(eventId, config, _paths.EventLiveDir(eventId), ReadMarker(_paths.EventLiveDir(eventId)));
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
            if (done) _complete.Add(eventId);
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
        if (text is null || text == run.UploadedPlaylist) return;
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

        await PutAsync(run.Config, $"{key}/{PipelineBuilder.PlaylistName}", Encoding.UTF8.GetBytes(text), "application/vnd.apple.mpegurl", ct)
            .ConfigureAwait(false);
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            run.UploadedPlaylist = text;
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
        lock (_lock)
        {
            if (_run != run) return;
            s = new CloudMirrorStatus(true, Healthy(run), run.LastUploadAt, run.Segments, run.Bytes, run.LastError);
        }
        SetStatus(s);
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
        public string? UploadedPlaylist { get; set; }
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
            if (!_cts.IsCancellationRequested) await _cts.CancelAsync().ConfigureAwait(false);
            if (Loop is { } loop)
            {
                try { await loop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
