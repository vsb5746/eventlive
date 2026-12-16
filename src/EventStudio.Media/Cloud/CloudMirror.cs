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

    /// <summary>D-102: lower copies that fell behind and are left out of the cloud master playlist ("720p, 480p").</summary>
    public string? CopiesBehind { get; init; }

    /// <summary>
    /// D-109: the lower copies are made but the cloud master playlist that lists them has not gone up (its upload keeps
    /// failing), so guests get only the phone's quality for now.
    /// </summary>
    public bool LowerQualitiesMissing { get; init; }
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
    /// <summary>Finished events in the cloud: when, and whether guests open the master playlist (D-097).</summary>
    private readonly Dictionary<Guid, (DateTimeOffset At, bool Master)> _complete = [];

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

    /// <summary>
    /// D-102: a lower copy (D-097) whose new playlist has waited this long leaves the cloud master playlist, so guests stop
    /// picking a quality that has stalled; it is listed again once it has kept up for <see cref="RecoverAfter"/>.
    /// </summary>
    public TimeSpan CopyBehindAfter { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Delays between attempts of one upload. D-102: the first retry goes straight away (a request that timed out has
    /// already waited its time limit), the second after a short pause.
    /// </summary>
    public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.Zero, TimeSpan.FromMilliseconds(500)];

    /// <summary>
    /// While live the cloud playlist lists only the newest chunks (default 150 = 5 minutes, D-072): the full playlist grows to
    /// ~560 KB by hour 3 and is uploaded every 2 s and fetched by every guest every 2 s. At End the full playlist is
    /// uploaded for the replay. Guests can rewind within this window while live.
    /// </summary>
    public int LiveWindowSegments { get; set; } = EventStudio.Core.Media.LivePlaylist.LiveWindowSegments;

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

    /// <summary>D-099: how often the log gets a line about the uploads (how far behind the PC the cloud is).</summary>
    public TimeSpan StatsEvery { get; set; } = TimeSpan.FromMinutes(1);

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

    /// <summary>
    /// D-097: folder of a lower copy for guests ("720p", "480p") or of the master playlist ("master"). Each is its own
    /// unguessable folder, so the upload Worker (which accepts only "&lt;32 hex&gt;/index.m3u8|seg_N.ts") needs no change.
    /// </summary>
    public static string PartKey(byte[] pathKey, Guid eventId, string part) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(pathKey, (byte[])[.. eventId.ToByteArray(), .. Encoding.UTF8.GetBytes("/" + part)]).AsSpan(0, 16));

    internal const string MasterPart = "master";

    public string? Origin => _config()?.MediaOrigin;

    public string? PlaylistUrl(Guid eventId)
    {
        if (_config() is not { } c) return null;
        bool master;
        lock (_lock)
        {
            var live = _run is { } r && r.EventId == eventId && r.Usable; // ready, healthy, and not still recovering (D-074)
            var replay = _complete.TryGetValue(eventId, out var done) && _time.GetUtcNow() - done.At < ReplayLifetime;
            if (!live && !replay) return null;
            // D-097: the master playlist once it and every quality it lists are in the cloud.
            master = live ? _run!.MasterUploaded : done.Master;
        }
        var folder = master ? PartKey(_pathKey, eventId, MasterPart) : EventKey(eventId);
        return $"{c.MediaUrl.AbsoluteUri.TrimEnd('/')}/{folder}/{PipelineBuilder.PlaylistName}";
    }

    public DateTime? CopyUntil(Guid eventId)
    {
        lock (_lock) return _complete.TryGetValue(eventId, out var done) ? (done.At + ReplayLifetime).UtcDateTime : null;
    }

    public bool IsActive(Guid eventId)
    {
        lock (_lock) return _run?.EventId == eventId;
    }

    public bool IsReady(Guid eventId)
    {
        lock (_lock) return _run is { } r && r.EventId == eventId && r.Ready;
    }

    public int LastUploadedSegment(Guid eventId)
    {
        lock (_lock) return _run is { } r && r.EventId == eventId && r.Top.SourcePlaylist is not null ? r.Top.LastSegment : -1;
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
        var dir = _paths.EventLiveDir(eventId);
        var run = new Run(eventId, config, new Track("the phone's own quality", dir, EventKey(eventId), ReadMarker(dir))) { StatsSince = _time.GetUtcNow() };
        // Health also changes with time alone (a stuck upload): re-check every second, not only after each attempt.
        run.HealthTimer = new Timer(_ => Publish(run), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        lock (_lock)
        {
            _complete.Remove(eventId);
            _run = run;
        }
        _logger.LogInformation("Cloud delivery: uploading event {EventId} to {Media} (from chunk {Next})", eventId,
            config.MediaOrigin, run.Top.LastSegment + 1);
        SetStatus(new CloudMirrorStatus(true, true, null, 0, 0, null));
        run.Loop = Task.Run(() => LoopAsync(run, run.Top, ct => TopPassAsync(run, ct)));
    }

    public async Task FinishAsync(Guid eventId)
    {
        Run? run;
        lock (_lock) run = _run?.EventId == eventId ? _run : null;
        if (run is null) return;
        // Let an upload in progress finish rather than cut it off half-sent (it would only be sent again below).
        await run.StopAfterPassAsync(ChunkTimeout).ConfigureAwait(false);

        // The playlists now end with #EXT-X-ENDLIST: keep trying until every quality's is in the cloud, all at once.
        var deadline = _time.GetUtcNow() + FinishTimeout;
        var done = false;
        while (!done && _time.GetUtcNow() < deadline)
        {
            var master = FindCopies(run, startLoops: false);
            List<Track> tracks;
            lock (_lock) tracks = [.. run.Tracks()];
            if ((await Task.WhenAll(tracks.Select(t => FinishTrackAsync(run, t))).ConfigureAwait(false)).Any(u => u)) Uploaded(run);
            await MasterPassAsync(run, master, CancellationToken.None).ConfigureAwait(false);
            // D-102: a copy that fell behind is left out of the replay's master playlist, so it does not hold it back.
            lock (_lock) done = run.Tracks().Where(t => !t.Dropped).All(t => t.UploadedPlaylist?.Contains(HlsPlaylist.EndTag, StringComparison.Ordinal) == true);
            if (!done) await Task.Delay(TimeSpan.FromSeconds(2), _time).ConfigureAwait(false);
        }
        bool idle;
        lock (_lock)
        {
            if (done) _complete[eventId] = (_time.GetUtcNow(), run.MasterUploaded);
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

    /// <summary>
    /// The upload loop of one quality (review of D-101/D-102: one shape for every quality). The phone's own quality runs
    /// <see cref="TopPassAsync"/>; each lower copy (D-097) just mirrors its folder, on its own, so a slow upload of one
    /// quality never holds back another (D-101), and ends when the copy is no longer listed (copies turned off).
    /// A failure counts against this quality only (D-102).
    /// </summary>
    private async Task LoopAsync(Run run, Track track, Func<CancellationToken, Task> pass)
    {
        while (!run.Token.IsCancellationRequested && !run.Stopping)
        {
            if (track != run.Top)
            {
                lock (_lock)
                {
                    if (!run.Copies.ContainsValue(track)) return;
                }
            }
            try
            {
                await pass(run.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (Transient(ex))
            {
                Fail(run, track, ex);
            }
            if (run.Stopping) return;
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

    private static bool Transient(Exception ex) => ex is HttpRequestException or IOException or TaskCanceledException;

    /// <summary>
    /// The phone's own quality (new chunks first, then the playlist that lists them), after starting a loop for any new
    /// lower copy; then the master playlist once every quality it lists is in the cloud.
    /// </summary>
    private async Task TopPassAsync(Run run, CancellationToken ct)
    {
        var master = FindCopies(run, startLoops: true);
        if (await MirrorAsync(run, run.Top, ct).ConfigureAwait(false)) Uploaded(run);
        await MasterPassAsync(run, master, ct).ConfigureAwait(false);
    }

    /// <summary>The master playlist, with its own failure count and label (it is not the phone's quality).</summary>
    private async Task MasterPassAsync(Run run, string? master, CancellationToken ct)
    {
        try
        {
            if (!await MirrorMasterAsync(run, master, ct).ConfigureAwait(false)) return;
            bool recovered;
            lock (_lock) recovered = run.Master.Worked();
            if (recovered) _logger.LogInformation("Cloud delivery: uploads of {Quality} work again", run.Master.Label);
            Uploaded(run);
        }
        catch (Exception ex) when (Transient(ex) && !ct.IsCancellationRequested)
        {
            Fail(run, run.Master, ex);
        }
    }

    /// <summary>One quality at the end of the event; a failure counts against that quality (and is retried).</summary>
    private async Task<bool> FinishTrackAsync(Run run, Track track)
    {
        try
        {
            return await MirrorAsync(run, track, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (Transient(ex))
        {
            Fail(run, track, ex);
            return false;
        }
    }

    /// <summary>Something new reached the cloud: guests can use it, the Studio and the log hear about it.</summary>
    private void Uploaded(Run run)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            run.Ready = run.Top.UploadedPlaylist is not null;
            run.LastUploadAt = now;
        }
        Publish(run);
        if (now - run.StatsSince >= StatsEvery)
        {
            if (run.Stats.Take(now - run.StatsSince) is { } line) _logger.LogInformation("Cloud upload last minute: {Stats}", line);
            run.StatsSince = now;
        }
    }

    /// <summary>Mirrors one quality's folder; true when a new playlist was uploaded.</summary>
    private async Task<bool> MirrorAsync(Run run, Track track, CancellationToken ct)
    {
        var playlistPath = Path.Combine(track.Dir, PipelineBuilder.PlaylistName);
        // D-072: only open the playlist when FFmpeg changed it (it runs every 250 ms; by hour 3 the file is ~560 KB, and
        // every open is another chance to block FFmpeg's rename, D-069).
        var info = new FileInfo(playlistPath);
        var stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
        if (info.Exists && stamp == track.MirroredStamp) return false;
        var text = PlaylistFile.Read(playlistPath); // D-115: shared with the guests' reads
        if (text is null) return false;
        if (text == track.SourcePlaylist) { track.MirroredStamp = stamp; return false; }
        lock (_lock) track.PendingSince ??= _time.GetUtcNow(); // D-102: each quality's own health

        var made = new List<DateTime>();
        // D-130 (review 2026-12-16, D7): new chunks go up in order, up to ParallelChunks at a time, so after a break in
        // the connection the waiting chunks catch up sooner (one at a time, 15 chunks took 15 round trips). While live
        // there is usually one new chunk per pass, as before. The marker moves only over chunks that are all up, so a
        // failure in a group leaves nothing behind it marked as done.
        var pending = EventStudio.Core.Media.LivePlaylist.Segments(text).Where(sg => sg.Number > track.LastSegment).ToList();
        for (var i = 0; i < pending.Count; i += Math.Max(1, ParallelChunks))
        {
            var group = pending.Skip(i).Take(Math.Max(1, ParallelChunks)).ToList();
            var results = await Task.WhenAll(group.Select(sg => UploadChunkAsync(run, track, sg.Name, ct))).ConfigureAwait(false);
            for (var k = 0; k < group.Count; k++)
            {
                // The first failure, as it was thrown (the loop's retry and health handling see the same as before); it
                // and the chunks after it go again on the next pass (a chunk that did go up is simply sent again).
                if (results[k].Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                if (results[k].Bytes > 0)
                {
                    made.Add(results[k].Written);
                    Interlocked.Add(ref run.Bytes, results[k].Bytes);
                    if (track == run.Top) run.Segments++;
                }
                track.LastSegment = group[k].Number;
                WriteMarker(track.Dir, group[k].Number);
            }
        }

        var upload = text.Contains(HlsPlaylist.EndTag, StringComparison.Ordinal) ? text : EventStudio.Core.Media.LivePlaylist.LiveWindow(text, LiveWindowSegments);
        await PutAsync(run, $"{track.Key}/{PipelineBuilder.PlaylistName}", Encoding.UTF8.GetBytes(upload), "application/vnd.apple.mpegurl", ct)
            .ConfigureAwait(false);
        // D-099: guests can load a chunk once the playlist listing it is up: that is when it counts as "in the cloud".
        var listed = _time.GetUtcNow().UtcDateTime;
        foreach (var w in made) run.Stats.Behind((listed - w).TotalSeconds);
        bool recovered;
        lock (_lock)
        {
            track.SourcePlaylist = text;
            track.MirroredStamp = stamp;
            track.UploadedPlaylist = upload;
            track.PendingSince = null;
            recovered = track.Worked();
        }
        if (recovered) _logger.LogInformation("Cloud delivery: uploads of {Quality} work again", track.Label);
        return true;
    }

    /// <summary>D-130: how many chunks of one quality go up at once while catching up.</summary>
    public int ParallelChunks { get; set; } = 3;

    private sealed record ChunkResult(long Bytes, DateTime Written, Exception? Error);

    /// <summary>One chunk; its failure is returned (not thrown) so the chunks before it in the group still count.</summary>
    private async Task<ChunkResult> UploadChunkAsync(Run run, Track track, string name, CancellationToken ct)
    {
        var file = Path.Combine(track.Dir, name);
        var written = File.GetLastWriteTimeUtc(file);
        var bytes = SharedFile.ReadAllBytes(file);
        if (bytes is null)
        {
            _logger.LogWarning("Cloud delivery: {File} is listed but missing; skipped", Path.GetRelativePath(run.Top.Dir, file));
            return new(0, written, null);
        }
        try
        {
            await PutAsync(run, $"{track.Key}/{name}", bytes, "video/mp2t", ct).ConfigureAwait(false);
            return new(bytes.Length, written, null);
        }
        catch (Exception ex)
        {
            return new(0, written, ex);
        }
    }

    /// <summary>
    /// D-097: the lower copies the live folder's master playlist lists (each becomes a track to mirror). Without a master
    /// (no copies, or they were turned off) guests get the phone's own playlist again.
    /// </summary>
    private string? FindCopies(Run run, bool startLoops)
    {
        var master = SharedFile.ReadAllText(Path.Combine(run.Top.Dir, GuestRenditions.MasterName));
        if (master is null)
        {
            if (run.Copies.Count == 0 && !run.MasterUploaded) return null;
            lock (_lock)
            {
                run.Copies.Clear();
                run.MasterUploaded = false;
                run.MasterSource = null;
            }
            return null;
        }
        foreach (var uri in GuestRenditions.Uris(master))
        {
            var name = uri.Split('/')[0];
            if (!GuestRenditions.AllNames.Contains(name) || run.Copies.ContainsKey(name)) continue;
            var dir = Path.Combine(run.Top.Dir, name);
            var track = new Track($"the {name} copy", dir, PartKey(_pathKey, run.EventId, name), ReadMarker(dir));
            lock (_lock)
            {
                run.Copies[name] = track;
                if (startLoops && !run.Stopping)
                {
                    lock (run.CopyLoops) run.CopyLoops.Add(Task.Run(() => LoopAsync(run, track, ct => MirrorAsync(run, track, ct))));
                }
            }
        }
        return master;
    }

    /// <summary>
    /// D-097: the master playlist, once every quality it lists is in the cloud; there it points to each quality's own
    /// folder. D-102: without the copies that fell behind (uploaded again when one drops out or comes back). True when it
    /// was uploaded.
    /// </summary>
    private async Task<bool> MirrorMasterAsync(Run run, string? master, CancellationToken ct)
    {
        if (master is null) return false;
        string text;
        int count;
        lock (_lock)
        {
            if (run.Top.UploadedPlaylist is null || run.Copies.Values.Any(c => !c.Dropped && c.UploadedPlaylist is null)) return false;
            (text, count) = CloudMaster(run, master);
        }
        if (text == run.MasterSource) return false;
        await PutAsync(run, $"{PartKey(_pathKey, run.EventId, MasterPart)}/{PipelineBuilder.PlaylistName}",
            Encoding.UTF8.GetBytes(text), "application/vnd.apple.mpegurl", ct).ConfigureAwait(false);
        bool first;
        lock (_lock)
        {
            first = !run.MasterUploaded;
            run.MasterSource = text;
            run.MasterUploaded = true;
        }
        if (first)
        {
            _logger.LogInformation("Cloud delivery: guests of event {EventId} can now choose between {Count} qualities", run.EventId, count);
            UsableChanged?.Invoke(run.EventId); // new guests get the master playlist; tell those watching to re-check
        }
        else
        {
            _logger.LogInformation("Cloud delivery: the master playlist of event {EventId} now lists {Count} qualities", run.EventId, count);
        }
        return true;
    }

    /// <summary>The local master playlist as the cloud has it: each quality in its own folder, minus dropped copies.</summary>
    private static (string Text, int Count) CloudMaster(Run run, string master)
    {
        var lines = new List<string>();
        string? inf = null;
        var count = 0;
        foreach (var raw in master.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) { inf = line; continue; }
            if (line.Length == 0 || line[0] == '#') { lines.Add(line); continue; }
            var name = line.Split('/')[0];
            var copy = run.Copies.GetValueOrDefault(name);
            if (copy is { Dropped: false } || (copy is null && name == PipelineBuilder.PlaylistName)) // "index.m3u8": the phone's own
            {
                if (inf is not null) lines.Add(inf);
                lines.Add($"../{(copy ?? run.Top).Key}/{PipelineBuilder.PlaylistName}");
                count++;
            }
            inf = null;
        }
        return (string.Join('\n', lines), count);
    }

    private async Task PutAsync(Run run, string objectKey, byte[] body, string contentType, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        await PutAsync(run.Config, objectKey, body, contentType, ct).ConfigureAwait(false);
        run.Stats.Upload(body.Length, _time.GetElapsedTime(started).TotalSeconds);
    }

    private async Task PutAsync(CloudDeliveryConfig config, string objectKey, byte[] body, string contentType, CancellationToken ct)
    {
        var url = new Uri($"{config.UploadUrl.AbsoluteUri.TrimEnd('/')}/{objectKey}");
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.UploadKey);
            // D-074: a playlist is tiny, a chunk ~1 MB: give each its own time limit, so one hung request no longer
            // holds the mirror for the HttpClient's 20 s × 3 attempts.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(contentType == "video/mp2t" ? ChunkTimeout : PlaylistTimeout);
            try
            {
                using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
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

    private void Fail(Run run, UploadHealth track, Exception ex)
    {
        int failures;
        var message = ex is HttpRequestException h ? h.Message : ex.GetType().Name + ": " + ex.Message;
        lock (_lock) failures = track.Failed(message, _time.GetUtcNow());
        // Log the first failure of a streak and then every 20th, not one line every 250 ms.
        if (failures == 1 || failures % 20 == 0)
            _logger.LogWarning("Cloud delivery: upload of {Quality} failed ({Count} in a row): {Message}", track.Label, failures, message);
        Publish(run);
    }

    /// <summary>Time limits per upload request (D-074).</summary>
    public TimeSpan PlaylistTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// D-102: 3 × the chunk length. A 2 s chunk that takes longer to upload is already making the cloud fall behind;
    /// the 15 s it was gave a hung request ~46 s (3 attempts) before anyone noticed.
    /// </summary>
    public TimeSpan ChunkTimeout { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>
    /// D-074 (review F-11): after guests were moved to the PC, uploads must work this long before they move back. Every
    /// move rebuilds every guest's player, so a link that fails on and off no longer bounces guests back and forth.
    /// </summary>
    public TimeSpan RecoverAfter { get; set; } = TimeSpan.FromSeconds(30);

    private bool Healthy(Run r) => r.Top.PendingSince is not { } since || _time.GetUtcNow() - since < UnhealthyAfter;

    /// <summary>
    /// D-102 (review): each lower copy on its own. One that is <see cref="CopyBehindAfter"/> behind is dropped from the
    /// cloud master playlist (the main loop uploads it again without that copy); it comes back after keeping up for
    /// <see cref="RecoverAfter"/>, so a copy that fails on and off does not change the list every few seconds. Guests
    /// already on a dropped copy pick the new list up when their player starts again (it does when the picture stands
    /// still, D-085). Returns the copies behind now ("720p, 480p"), or null. Called under the lock.
    /// </summary>
    private string? CheckCopies(Run run, DateTimeOffset now, List<string> log)
    {
        List<string>? behind = null;
        foreach (var (name, copy) in run.Copies)
        {
            var late = copy.PendingSince is { } since && now - since >= CopyBehindAfter;
            if (late)
            {
                copy.KeptUpSince = null;
                (behind ??= []).Add(name);
                if (copy.Dropped) continue;
                copy.Dropped = true;
                log.Add($"Cloud delivery: {copy.Label} is {(now - copy.PendingSince!.Value).TotalSeconds:0} s behind ({copy.Failures} failed uploads in a row); guests no longer get it");
                continue;
            }
            copy.KeptUpSince ??= now;
            if (copy.Dropped && now - copy.KeptUpSince >= RecoverAfter)
            {
                copy.Dropped = false;
                log.Add($"Cloud delivery: {copy.Label} keeps up again; guests get it again");
            }
            else if (copy.Dropped) (behind ??= []).Add(name);
        }
        return behind is null ? null : string.Join(", ", behind);
    }

    private void Publish(Run run)
    {
        CloudMirrorStatus s;
        bool usableChanged;
        var log = new List<string>();
        lock (_lock)
        {
            if (_run != run) return;
            var healthy = Healthy(run);
            var now = _time.GetUtcNow();
            var copiesBehind = CheckCopies(run, now, log);
            if (!healthy) run.HealthySince = null;
            else run.HealthySince ??= now;
            if (!healthy && run.Usable) run.MovedToPc = true;
            // D-109: the master failing is shown in the Studio, not to guests: they keep watching the phone's quality.
            var lowerMissing = run.Copies.Count > 0 && !run.MasterUploaded
                && run.Master.FailingSince is { } failing && now - failing >= CopyBehindAfter;
            s = new CloudMirrorStatus(true, healthy, run.LastUploadAt, run.Segments, run.Bytes, run.Top.LastError ?? run.Master.LastError)
            { CopiesBehind = copiesBehind, LowerQualitiesMissing = lowerMissing };
            var usable = run.Ready && healthy && (run.Usable || !run.MovedToPc || now - run.HealthySince >= RecoverAfter);
            usableChanged = usable != run.Usable;
            run.Usable = usable;
        }
        foreach (var line in log) _logger.LogWarning("{Line}", line);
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
        // The phone's own quality, then the lower copies and the master playlist (D-097), each in its own folder.
        var folders = new List<string> { EventKey(eventId) };
        folders.AddRange(GuestRenditions.AllNames.Append(MasterPart).Select(part => PartKey(_pathKey, eventId, part)));
        try
        {
            foreach (var folder in folders)
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"{config.UploadUrl.AbsoluteUri.TrimEnd('/')}/{folder}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.UploadKey);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) continue;
                _logger.LogWarning("Cloud delivery: deleting event {EventId} from the cloud failed ({Status})", eventId, (int)response.StatusCode);
                return false;
            }
            _logger.LogInformation("Cloud delivery: deleted event {EventId} from the cloud", eventId);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("Cloud delivery: deleting event {EventId} from the cloud failed: {Message}", eventId, ex.Message);
        }
        return false;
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

    /// <summary>
    /// D-102/D-109: one upload's own health — its failure streak, last error and since when it fails. Each quality has
    /// one (<see cref="Track"/>), and so does the master playlist. Used under the lock.
    /// </summary>
    internal class UploadHealth(string label)
    {
        /// <summary>For the log: "the phone's own quality", "the 720p copy", "the master playlist".</summary>
        public string Label { get; } = label;
        public int Failures { get; private set; }
        public string? LastError { get; private set; }
        public DateTimeOffset? FailingSince { get; private set; }

        /// <summary>One more failure in the streak (another upload's success doesn't reset it); returns the streak.</summary>
        public int Failed(string error, DateTimeOffset now)
        {
            LastError = error;
            FailingSince ??= now;
            return ++Failures;
        }

        /// <summary>An upload worked: the streak ends. Returns whether it was failing (to log "works again").</summary>
        public bool Worked()
        {
            var was = LastError is not null;
            (Failures, LastError, FailingSince) = (0, null, null);
            return was;
        }
    }

    /// <summary>One quality's folder being mirrored: the phone's own, or a lower copy (D-097).</summary>
    internal sealed class Track(string label, string dir, string key, int lastSegment) : UploadHealth(label)
    {
        public string Dir { get; } = dir;
        public string Key { get; } = key;
        public int LastSegment { get; set; } = lastSegment;
        /// <summary>The local playlist last mirrored, and what was uploaded for it (a live window of it, or all of it).</summary>
        public string? SourcePlaylist { get; set; }
        public string? UploadedPlaylist { get; set; }
        /// <summary>Time and size of the local playlist when <see cref="SourcePlaylist"/> was read from it.</summary>
        public (DateTime Written, long Length) MirroredStamp { get; set; }
        /// <summary>D-102: a new playlist of this quality waiting to go up since then.</summary>
        public DateTimeOffset? PendingSince { get; set; }
        /// <summary>D-102: a lower copy left out of the cloud master playlist, and since when it has kept up.</summary>
        public bool Dropped { get; set; }
        public DateTimeOffset? KeptUpSince { get; set; }
    }

    /// <summary>One event being uploaded.</summary>
    internal sealed class Run(Guid eventId, CloudDeliveryConfig config, Track top)
    {
        private readonly CancellationTokenSource _cts = new();
        public Guid EventId { get; } = eventId;
        public CloudDeliveryConfig Config { get; } = config;
        public Track Top { get; } = top;
        /// <summary>The master playlist's own health (D-102 review: not counted against the phone's quality).</summary>
        public UploadHealth Master { get; } = new("the master playlist");
        /// <summary>D-097: lower copies by folder name, the master playlist last uploaded (as the cloud has it), and whether it is up.</summary>
        public Dictionary<string, Track> Copies { get; } = [];
        /// <summary>D-101: each copy's own upload loop (<see cref="Loop"/> is the phone's own quality's).</summary>
        public List<Task> CopyLoops { get; } = [];
        public string? MasterSource { get; set; }
        public bool MasterUploaded { get; set; }
        public IEnumerable<Track> Tracks() => Copies.Values.Prepend(Top);
        public bool Usable { get; set; }
        public Timer? HealthTimer { get; set; }
        /// <summary>Uploads have worked since then (null while failing); guests were moved to the PC at least once.</summary>
        public DateTimeOffset? HealthySince { get; set; }
        public bool MovedToPc { get; set; }
        public DateTimeOffset? LastUploadAt { get; set; }
        public bool Ready { get; set; }
        public int Segments { get; set; }
        public long Bytes; // D-101: added to by the qualities' uploads at the same time (Interlocked)
        /// <summary>D-099: the uploads since <see cref="StatsSince"/>, logged once a minute.</summary>
        public UploadStats Stats { get; } = new();
        public DateTimeOffset StatsSince { get; set; }
        public Task? Loop { get; set; }
        public CancellationToken Token => _cts.Token;
        /// <summary>Set by <see cref="StopAfterPassAsync"/>: the loop ends after the pass it is in.</summary>
        public volatile bool Stopping;

        /// <summary>Ends the loop after its current pass (waiting at most <paramref name="max"/>), then cancels.</summary>
        public async Task StopAfterPassAsync(TimeSpan max)
        {
            Stopping = true;
            if (Loop is { } loop) await Task.WhenAny(loop, Task.Delay(max)).ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(CopyLoopsNow()), Task.Delay(max)).ConfigureAwait(false);
            await CancelAsync().ConfigureAwait(false);
        }

        public async Task CancelAsync()
        {
            HealthTimer?.Dispose();
            if (!_cts.IsCancellationRequested) await _cts.CancelAsync().ConfigureAwait(false);
            if (Loop is { } loop)
            {
                try { await loop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            // The main loop starts the copies' loops, so once it has ended none is added.
            foreach (var copy in CopyLoopsNow())
            {
                try { await copy.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }

        private Task[] CopyLoopsNow()
        {
            lock (CopyLoops) return [.. CopyLoops];
        }
    }
}
