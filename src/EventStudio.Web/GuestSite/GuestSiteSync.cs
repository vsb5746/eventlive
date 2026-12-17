using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Media;
using EventStudio.Data;
using EventStudio.Web.Engagement;
using EventStudio.Web.Guest;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.GuestSite;

/// <summary>What <see cref="GuestSiteSync"/> reads from Settings, on every pass (changes apply at once).</summary>
public sealed class GuestSiteSettings
{
    /// <summary>The guest site and key; null: off (guests use this PC, as before D-117).</summary>
    public Func<GuestSiteTarget?> Target { get; init; } = () => null;
    /// <summary>This PC's public address (https://live.example.com) for the video fallback; null: LAN only, no fallback.</summary>
    public Func<string?> PcOrigin { get; init; } = () => null;
    public Func<string?> BusinessName { get; init; } = () => null;
    public Func<string?> LogoPath { get; init; } = () => null;
    public Func<IReadOnlyList<string>> Words { get; init; } = () => [];
}

/// <summary>
/// D-117: keeps the guest site in step with this PC. Publishes every event (what guests see, link and PIN hashes) when it
/// changes, the business name and logo; follows the room of each event on air (and for a while after) for chat, viewers
/// and the guests' players, into the same services the guest hub feeds; passes the host's messages and moderation on.
/// Everything is retried on the next pass when the guest site can't be reached.
/// </summary>
public sealed class GuestSiteSync : IChatRoom, IAsyncDisposable
{
    public static readonly TimeSpan Pass = TimeSpan.FromSeconds(2);
    /// <summary>Events are re-checked at least this often (cloud copy usable or not, video address).</summary>
    public static readonly TimeSpan PublishEvery = TimeSpan.FromSeconds(10);
    /// <summary>A room is followed this long after its event was last on air (last messages, watch time).</summary>
    public static readonly TimeSpan FollowAfterEnd = TimeSpan.FromMinutes(15);
    /// <summary>
    /// D-127: how often the site's list of events is compared with this PC's (also once after each start). Not every pass:
    /// listing KV counts against the free plan's 1,000 lists a day.
    /// </summary>
    public static readonly TimeSpan SweepEvery = TimeSpan.FromHours(1);
    private sealed record Cursor(long After, long Since);

    private readonly GuestSiteClient _client;
    private readonly EventService _events;
    private readonly EngagementStore _store;
    private readonly ChatService _chat;
    private readonly ViewerTracker _viewers;
    private readonly GuestPlaybackTracker _playback;
    private readonly ICloudMedia _cloud;
    private readonly AppPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly GuestSiteSettings _settings;

    private readonly GuestSiteOutbox _ops;
    private readonly Dictionary<Guid, string> _sent = [];          // event → snapshot JSON the guest site has
    private readonly Dictionary<Guid, string?> _covers = [];        // event → cover sent ("" none)
    private readonly Dictionary<Guid, DateTimeOffset> _follow = []; // event → follow its room until
    private readonly Dictionary<Guid, Cursor> _cursors = [];
    private string? _brand;
    private DateTimeOffset _lastPublish = DateTimeOffset.MinValue;
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;
    private bool _foreignLogged;
    private bool _sweepUnsupportedLogged;
    private volatile bool _publishNow = true;
    private Uri? _site;
    private string? _lastProblem;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public GuestSiteSync(GuestSiteClient client, EventService events, EngagementStore store, ChatService chat, ViewerTracker viewers,
        GuestPlaybackTracker playback, ICloudMedia cloud, AppPaths paths, TimeProvider time, ILogger<GuestSiteSync> logger,
        GuestSiteSettings settings)
    {
        _client = client;
        _events = events;
        _store = store;
        _chat = chat;
        _viewers = viewers;
        _playback = playback;
        _cloud = cloud;
        _paths = paths;
        _time = time;
        _logger = logger;
        _settings = settings;
        _ops = new GuestSiteOutbox(Path.Combine(paths.DataRoot, "guest-site-outbox.json"), logger);
        events.EventChanged += _ => _publishNow = true;
        events.AccessRevoked += _ => _publishNow = true; // FR-EVT-04: a revoked link stops working there too
        chat.Room = this;
    }

    /// <summary>For the Studio and Settings: null while all is well (or off), else what went wrong last.</summary>
    public string? Problem => _lastProblem;

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = RunAsync(_cts.Token);
    }

    /// <summary>Publish now (e.g. Settings saved: business name, logo, word list).</summary>
    public void PublishSoon() => _publishNow = true;

    // ---- IChatRoom (ChatService → the room) ----
    public bool Handles(Guid eventId) => _settings.Target() is not null;
    public void HostPosted(Guid eventId, long messageId) => _ops.Enqueue(new GuestSiteOp(eventId, "post", messageId));
    public void Deleted(Guid eventId, long messageId) => _ops.Enqueue(new GuestSiteOp(eventId, "delete", messageId));
    public void Pinned(Guid eventId, long? messageId) => _ops.Enqueue(new GuestSiteOp(eventId, "pin", messageId));
    public void Muted(Guid eventId, string viewerId, bool muted) => _ops.Enqueue(new GuestSiteOp(eventId, "mute", Viewer: viewerId, Muted: muted));

    /// <summary>Host actions not yet taken by the guest site (D-127).</summary>
    public int Waiting => _ops.Count;

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Pass, _time);
        try
        {
            do
            {
                try { await PassAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Fail(ex); }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { /* stopping */ }
    }

    /// <summary>One pass: moderation first (so the room's answers below already include it), then publish, then follow.</summary>
    internal async Task PassAsync(CancellationToken ct)
    {
        if (_settings.Target() is not { } t)
        {
            Reset(null);
            return;
        }
        if (_site != t.SiteUrl) Reset(t.SiteUrl); // another guest site: publish everything there
        await SendOpsAsync(t, ct);
        var now = _time.GetUtcNow();
        if (_publishNow || now - _lastPublish >= PublishEvery)
        {
            _publishNow = false;
            await PublishAsync(t, now, ct);
            _lastPublish = now;
        }
        foreach (var id in _follow.Where(f => f.Value > now).Select(f => f.Key).ToList()) await FollowAsync(t, id, ct);
        if (_lastProblem is not null)
        {
            _logger.LogInformation("Guest site: in touch again");
            _lastProblem = null;
        }
    }

    private void Reset(Uri? site)
    {
        _site = site;
        _sent.Clear();
        _covers.Clear();
        _brand = null;
        _publishNow = true;
        _nextSweep = DateTimeOffset.MinValue;
    }

    private async Task SendOpsAsync(GuestSiteTarget t, CancellationToken ct)
    {
        while (_ops.TryPeek(out var op))
        {
            try { await SendOpAsync(t, op, ct); }
            catch (HttpRequestException ex) when (Refused(ex.StatusCode))
            {
                // D-127: the site will never take it (the event is gone there, or the action is refused): drop it rather
                // than hold up every action after it, now that the queue outlives restarts.
                _logger.LogWarning("Guest site: dropped the host's {Kind} for event {EventId}: {Problem}", op.Kind, op.EventId, ex.Message);
            }
            _ops.Done(op);
        }
    }

    /// <summary>An answer that trying again won't change (not: the key, rate limits, time-outs, the site's own errors).</summary>
    internal static bool Refused(System.Net.HttpStatusCode? status) => status is { } s && (int)s is >= 400 and < 500
        && s is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests);

    private async Task SendOpAsync(GuestSiteTarget t, GuestSiteOp op, CancellationToken ct)
    {
        switch (op.Kind)
        {
            case "post":
                if (await _store.GetMessageAsync(op.MessageId!.Value, ct) is { CloudId: null } m)
                {
                    var cloudId = await _client.PostHostAsync(t, op.EventId, m.AuthorName, m.Text, ct);
                    await _store.SetCloudIdAsync(m.Id, cloudId, ct);
                }
                break;
            case "delete":
                if (await CloudIdAsync(op.MessageId, ct) is { } del) await _client.ModerateAsync(t, op.EventId, "delete", new { id = del }, ct);
                break;
            case "pin":
                await _client.ModerateAsync(t, op.EventId, "pin", new { id = await CloudIdAsync(op.MessageId, ct) ?? 0 }, ct);
                break;
            case "mute":
                await _client.ModerateAsync(t, op.EventId, "mute", new { viewer = op.Viewer, muted = op.Muted }, ct);
                break;
        }
    }

    private async Task<long?> CloudIdAsync(long? messageId, CancellationToken ct) =>
        messageId is { } id ? (await _store.GetMessageAsync(id, ct))?.CloudId : null;

    private async Task PublishAsync(GuestSiteTarget t, DateTimeOffset now, CancellationToken ct)
    {
        var brand = $"{_settings.BusinessName()}|{FileStamp(_settings.LogoPath())}";
        if (brand != _brand)
        {
            await _client.PutBrandAsync(t, _settings.BusinessName(), ct);
            var logo = _settings.LogoPath();
            await _client.PutImageAsync(t, "/pc/brand/logo", logo is not null && File.Exists(logo) ? logo : null, ct);
            _brand = brand;
        }

        var list = await _events.ListAsync(EventFilter.All, ct: ct);
        foreach (var e in list)
        {
            if (EventStateMachine.IsOnAir(e.State)) _follow[e.Id] = now + FollowAfterEnd;
            var snapshot = GuestSnapshot.Build(e, await _events.ListActiveAccessAsync(e.Id, ct), _settings.PcOrigin(),
                GuestEndpoints.LocalMediaUrl(e.Id, _paths), _cloud.PlaylistUrl(e.Id), _cloud.CopyUntil(e.Id), _settings.Words());
            var json = snapshot.ToJson();
            if (!_sent.TryGetValue(e.Id, out var old) || old != json)
            {
                await _client.PutEventAsync(t, snapshot, ct);
                _sent[e.Id] = json;
            }
            var cover = e.CoverPath is null ? null : Path.Combine(_paths.EventAssetsDir(e.Id), Path.GetFileName(e.CoverPath));
            var coverStamp = cover is not null && File.Exists(cover) ? FileStamp(cover) : "";
            if (!_covers.TryGetValue(e.Id, out var sentCover) || sentCover != coverStamp)
            {
                await _client.PutImageAsync(t, $"/pc/events/{e.Id:N}/cover", coverStamp.Length > 0 ? cover : null, ct);
                _covers[e.Id] = coverStamp;
            }
        }
        // Deleted here: deleted there (FR-EVT-07 / PRIV-03), chat and all.
        foreach (var gone in _sent.Keys.Except(list.Select(e => e.Id)).ToList()) await DeleteThereAsync(t, gone, ct);

        // D-127: what this PC no longer has but the site still does (deleted while the guest site was off, unreachable
        // before a restart, …): compare the site's own list, after each start and then every hour. D-132: only events
        // this PC's audit log says were deleted here; an event this database just doesn't know (a new or rebuilt PC, an
        // empty database, a test laptop with the same key) is left alone.
        if (now >= _nextSweep)
        {
            var held = await _client.ListEventsAsync(t, ct);
            if (held is null)
            {
                if (!_sweepUnsupportedLogged) _logger.LogInformation("Guest site: it can't list its events yet (redeploy the guest Worker); deleted events are removed only while EventStudio runs");
                _sweepUnsupportedLogged = true;
            }
            else
            {
                var here = list.Select(e => e.Id).ToHashSet();
                var unknown = held.Where(id => !here.Contains(id)).ToList();
                var deletedHere = unknown.Count == 0 ? new HashSet<Guid>() : await _events.DeletedIdsAsync(ct);
                foreach (var gone in unknown)
                {
                    if (!deletedHere.Contains(gone)) continue;
                    _logger.LogInformation("Guest site: removing event {EventId}, which was deleted here", gone);
                    await DeleteThereAsync(t, gone, ct);
                }
                var foreign = unknown.Count(id => !deletedHere.Contains(id));
                if (foreign > 0 && !_foreignLogged)
                {
                    _logger.LogWarning("Guest site: it holds {Count} event(s) this PC doesn't know; left as they are (another PC or an earlier database uses the same guest site)", foreign);
                    _foreignLogged = true;
                }
            }
            _nextSweep = now + SweepEvery;
        }
    }

    private async Task DeleteThereAsync(GuestSiteTarget t, Guid gone, CancellationToken ct)
    {
        await _client.DeleteEventAsync(t, gone, ct);
        _sent.Remove(gone);
        _covers.Remove(gone);
        _follow.Remove(gone);
        _cursors.Remove(gone);
    }

    private async Task FollowAsync(GuestSiteTarget t, Guid eventId, CancellationToken ct)
    {
        var cursor = _cursors.GetValueOrDefault(eventId) ?? new Cursor(0, 0);
        var room = await _client.GetRoomAsync(t, eventId, cursor.After, cursor.Since, ct);
        var after = cursor.After;
        foreach (var m in room.Messages)
        {
            await _chat.ImportAsync(new ChatMessage
            {
                EventId = eventId, CloudId = m.Id, ViewerId = m.Viewer, AuthorName = m.Author, Text = m.Text, SentAtUtc = m.SentAtUtc,
                IsHost = m.IsHost, DeletedAtUtc = m.Deleted ? m.SentAtUtc : null,
            }, ct);
            after = Math.Max(after, m.Id);
        }
        foreach (var v in room.Viewers)
        {
            await _store.SyncViewerAsync(new Viewer
            {
                EventId = eventId, Id = v.Id, DisplayName = v.Name, FirstSeenUtc = v.FirstSeenUtc, LastSeenUtc = v.LastSeenUtc,
                WatchSeconds = v.WatchS, IpHash = v.IpHash, UserAgentFamily = v.Ua, Muted = v.Muted,
            }, ct);
        }
        foreach (var b in room.Beacons) _playback.Measure(eventId, b); // D-088 (checked again here)
        _playback.SetRoom(eventId, new GuestPlayback(room.Playback.Watching, room.Playback.Buffering)); // D-086
        await _viewers.SetRoomCountAsync(eventId, room.ViewerCount, room.Peak);
        // More than one page of messages waiting: the next pass reads on from here.
        _cursors[eventId] = new Cursor(after, room.Messages.Count >= 500 ? cursor.Since : room.Now - 1000);
    }

    private static string FileStamp(string? path)
    {
        if (path is null || !File.Exists(path)) return "";
        var f = new FileInfo(path);
        return $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
    }

    private void Fail(Exception ex)
    {
        var problem = ex is HttpRequestException or TaskCanceledException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
        if (problem != _lastProblem) _logger.LogWarning("Guest site: {Problem} — trying again every {Seconds} s", problem, Pass.TotalSeconds);
        _lastProblem = problem;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        if (_loop is not null) await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _cts.Dispose();
    }
}
