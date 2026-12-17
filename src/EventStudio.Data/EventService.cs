using EventStudio.Core;
using EventStudio.Core.Events;
using EventStudio.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace EventStudio.Data;

public enum EventFilter { All, Upcoming, Live, Past }

/// <summary>Resolved guest access: the event plus the link (access row) that granted it.</summary>
public sealed record GuestAccess(LiveEvent Event, EventAccess Access);

/// <summary>
/// Event management (FR-EVT-01…10), private links and PINs (FR-EVT-03/04, SEC-03), QR codes (FR-EVT-05),
/// invite text (FR-EVT-06), deletion (FR-EVT-08) and the persistence side of going live.
/// </summary>
public sealed class EventService(
    IDbContextFactory<EventStudioDbContext> dbFactory,
    SecretStore secrets,
    AppPaths paths,
    TimeProvider time,
    ILogger<EventService> logger) : ILiveEventStore
{
    private const string LinkKeyName = "link-key";
    private const string CookieKeyName = "cookie-key";

    /// <summary>Raised when a link is revoked so caches (web cookie checks) drop it immediately (FR-EVT-04).</summary>
    public event Action<Guid>? AccessRevoked;

    /// <summary>Raised after any change to an event (UI refresh).</summary>
    public event Action<Guid>? EventChanged;

    /// <summary>The database this service uses (lets companion stores share it).</summary>
    public IDbContextFactory<EventStudioDbContext> DbFactory => dbFactory;

    private byte[] LinkKey => secrets.GetOrCreateKey(LinkKeyName);

    /// <summary>Key the web layer uses to sign guest access cookies.</summary>
    public byte[] CookieKey => secrets.GetOrCreateKey(CookieKeyName);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    // ---- queries -------------------------------------------------------------------------
    public async Task<IReadOnlyList<LiveEvent>> ListAsync(EventFilter filter = EventFilter.All, string? search = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        IQueryable<LiveEvent> q = db.Events.AsNoTracking();
        q = filter switch
        {
            EventFilter.Upcoming => q.Where(e => e.State == EventState.Draft || e.State == EventState.Scheduled),
            EventFilter.Live => q.Where(e => e.State == EventState.Live || e.State == EventState.Paused),
            EventFilter.Past => q.Where(e => e.State == EventState.Ended || e.State == EventState.Archived),
            _ => q.Where(e => e.State != EventState.Deleted),
        };
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(e => e.Title.ToLower().Contains(s) || (e.ClientName != null && e.ClientName.ToLower().Contains(s)) ||
                             (e.VenueName != null && e.VenueName.ToLower().Contains(s)));
        }
        var list = await q.ToListAsync(ct);
        // Upcoming: soonest first; past: most recent first.
        return filter == EventFilter.Past
            ? list.OrderByDescending(e => e.StartsAtUtc).ToList()
            : list.OrderBy(e => e.StartsAtUtc).ToList();
    }

    public async Task<LiveEvent?> GetAsync(Guid eventId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Id == eventId, ct);
    }

    public async Task<LiveEvent?> GetBySlugAsync(string slug, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Slug == slug && e.State != EventState.Deleted, ct);
    }

    public async Task<LiveEvent?> GetOnAirAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.State == EventState.Live || e.State == EventState.Paused, ct);
    }

    // ---- create / edit / duplicate / delete ------------------------------------------
    /// <summary>Creates a Scheduled event with a fresh private link (FR-EVT-01/03).</summary>
    public async Task<LiveEvent> CreateAsync(LiveEvent draft, string? pin = null, CancellationToken ct = default)
    {
        Validate(draft);
        if (pin is not null && !PinHasher.IsValidPin(pin)) throw new ArgumentException("PIN must be 4–8 digits.", nameof(pin));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = Copy(draft, new LiveEvent());
        e.Id = Guid.NewGuid();
        e.State = EventState.Scheduled;
        e.CreatedAtUtc = e.UpdatedAtUtc = Now;
        e.Slug = await UniqueSlugAsync(db, EventText.Slugify(e.Title), ct);
        db.Events.Add(e);
        db.EventAccess.Add(NewAccess(e.Id, AccessKind.View, pin));
        Audit(db, "EventCreated", e.Id, e.Title);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Created event {EventId} '{Title}'", e.Id, e.Title);
        EventChanged?.Invoke(e.Id);
        return e;
    }

    /// <summary>Saves editable fields. The slug never changes so existing links keep working.</summary>
    public async Task<LiveEvent> UpdateAsync(LiveEvent edited, CancellationToken ct = default)
    {
        Validate(edited);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Events.FirstOrDefaultAsync(x => x.Id == edited.Id, ct) ?? throw new KeyNotFoundException("Event not found.");
        Copy(edited, e);
        e.UpdatedAtUtc = Now;
        if (e.State is EventState.Ended or EventState.Archived)
        {
            // FR-REC-04: expiry counts from when the event ended (last session end).
            var endedAt = await db.StreamSessions.Where(x => x.EventId == e.Id && x.EndedAtUtc != null)
                .MaxAsync(x => x.EndedAtUtc, ct) ?? e.UpdatedAtUtc;
            e.ReplayExpiresAtUtc = ReplayExpiry(e, endedAt);
        }
        Audit(db, "EventUpdated", e.Id, null);
        await db.SaveChangesAsync(ct);
        EventChanged?.Invoke(e.Id);
        return e;
    }

    public async Task<LiveEvent> DuplicateAsync(Guid eventId, CancellationToken ct = default)
    {
        var src = await GetAsync(eventId, ct) ?? throw new KeyNotFoundException("Event not found.");
        var copy = Copy(src, new LiveEvent());
        copy.Title = Truncate(src.Title + " (copy)", 200);
        copy.CoverPath = null;
        return await CreateAsync(copy, null, ct);
    }

    /// <summary>
    /// FR-EVT-08: removes HLS files, assets, (optionally) master recordings, and all rows. Irreversible.
    /// The UI requires the operator to type the event title first.
    /// </summary>
    public async Task DeleteAsync(Guid eventId, bool deleteRecordings, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Events.FirstOrDefaultAsync(x => x.Id == eventId, ct) ?? throw new KeyNotFoundException("Event not found.");
        if (EventStateMachine.IsOnAir(e.State)) throw new InvalidOperationException("End the live stream before deleting the event.");

        var revoked = await db.EventAccess.Where(a => a.EventId == eventId).Select(a => a.Id).ToListAsync(ct);
        db.Events.Remove(e); // cascades access, sessions, incidents, recordings rows
        Audit(db, "EventDeleted", eventId, $"{e.Title}; recordings {(deleteRecordings ? "deleted" : "kept")}");
        await db.SaveChangesAsync(ct);

        TryDelete(paths.EventLiveDir(eventId));
        TryDelete(paths.EventAssetsDir(eventId));
        TryDelete(paths.EventExportsDir(AppPaths.Folder(eventId)));
        if (deleteRecordings)
        {
            TryDelete(paths.EventMasterDir(eventId));
            TryDelete(paths.EventDir(eventId));
        }
        foreach (var id in revoked) AccessRevoked?.Invoke(id);
        logger.LogInformation("Deleted event {EventId} (recordings deleted: {Deleted})", eventId, deleteRecordings);
        EventChanged?.Invoke(eventId);
    }

    /// <summary>
    /// D-132: the ids of events deleted on this PC (from the audit log), for the guest-site check: only these may be
    /// removed from the site, never events this database simply doesn't know (a new PC, an empty database, a laptop).
    /// </summary>
    public async Task<IReadOnlySet<Guid>> DeletedIdsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.AuditLog.Where(a => a.Action == "EventDeleted" && a.EntityId != null).Select(a => a.EntityId!.Value).ToListAsync(ct);
        return ids.ToHashSet();
    }

    /// <summary>Copies a cover image into the event's assets folder (FR-EVT-01, FR-WEB-11).</summary>
    public async Task SetCoverAsync(Guid eventId, string sourceImagePath, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp")) throw new ArgumentException("Cover must be a JPG, PNG or WebP image.");
        if (new FileInfo(sourceImagePath).Length > 5 * 1024 * 1024) throw new ArgumentException("Cover image must be smaller than 5 MB.");

        var dir = paths.EventAssetsDir(eventId);
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, "cover.*")) File.Delete(old);
        var name = "cover" + (ext == ".jpeg" ? ".jpg" : ext);
        File.Copy(sourceImagePath, Path.Combine(dir, name), overwrite: true);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Events.FirstAsync(x => x.Id == eventId, ct);
        e.CoverPath = name;
        e.UpdatedAtUtc = Now;
        await db.SaveChangesAsync(ct);
        EventChanged?.Invoke(eventId);
    }

    // ---- links & PINs ----------------------------------------------------------------
    public async Task<EventAccess?> GetActiveAccessAsync(Guid eventId, AccessKind kind = AccessKind.View, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.EventAccess.AsNoTracking()
            .Where(a => a.EventId == eventId && a.Kind == kind && a.RevokedAtUtc == null)
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>D-117: every link of an event that works now (for the guest site).</summary>
    public async Task<IReadOnlyList<EventAccess>> ListActiveAccessAsync(Guid eventId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.EventAccess.AsNoTracking().Where(a => a.EventId == eventId && a.RevokedAtUtc == null).ToListAsync(ct);
    }

    public string TokenFor(EventAccess access) => Tokens.Derive(LinkKey, access.Kind.ToString().ToLowerInvariant(), access.Id);

    /// <summary><c>{base}/e/{slug}-{token}</c> (FR-EVT-03).</summary>
    public string LinkUrl(string baseUrl, LiveEvent e, EventAccess access) =>
        $"{baseUrl.TrimEnd('/')}/{(access.Kind == AccessKind.Download ? "download" : "e")}/{e.Slug}-{TokenFor(access)}";

    public string? PinFor(EventAccess access) => SecretBox.Decrypt(LinkKey, access.PinProtected);

    /// <summary>FR-EVT-04: new link (old one stops working immediately). The PIN is kept unless replaced.</summary>
    public async Task<EventAccess> RegenerateLinkAsync(Guid eventId, AccessKind kind = AccessKind.View, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var old = await db.EventAccess.Where(a => a.EventId == eventId && a.Kind == kind && a.RevokedAtUtc == null).ToListAsync(ct);
        var keepPin = old.OrderByDescending(a => a.CreatedAtUtc).FirstOrDefault();
        foreach (var a in old) a.RevokedAtUtc = Now;

        var fresh = NewAccess(eventId, kind, null);
        fresh.PinHash = keepPin?.PinHash;
        fresh.PinProtected = keepPin?.PinProtected;
        db.EventAccess.Add(fresh);
        Audit(db, "LinkRegenerated", eventId, kind.ToString());
        await db.SaveChangesAsync(ct);
        foreach (var a in old) AccessRevoked?.Invoke(a.Id);
        EventChanged?.Invoke(eventId);
        return fresh;
    }

    /// <summary>
    /// D-121: a new access of <paramref name="kind"/> next to the existing ones (a main and a backup phone camera):
    /// <paramref name="replacing"/> (the same device pairing again) and all but the newest <paramref name="keep"/> − 1
    /// others are revoked.
    /// </summary>
    public async Task<EventAccess> AddAccessAsync(Guid eventId, AccessKind kind, Guid? replacing, int keep, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = await db.EventAccess.Where(a => a.EventId == eventId && a.Kind == kind && a.RevokedAtUtc == null).ToListAsync(ct);
        var others = active.Where(a => a.Id != replacing).OrderByDescending(a => a.CreatedAtUtc).ToList();
        var revoked = active.Where(a => a.Id == replacing).Concat(others.Skip(Math.Max(0, keep - 1))).ToList();
        foreach (var a in revoked) a.RevokedAtUtc = Now;
        var fresh = NewAccess(eventId, kind, null);
        db.EventAccess.Add(fresh);
        Audit(db, "AccessAdded", eventId, kind.ToString());
        await db.SaveChangesAsync(ct);
        foreach (var a in revoked) AccessRevoked?.Invoke(a.Id);
        EventChanged?.Invoke(eventId);
        return fresh;
    }

    /// <summary>Revokes every active access of one kind (e.g. "Disconnect phone", FR-PHONE-06). Returns how many.</summary>
    public async Task<int> RevokeAccessAsync(Guid eventId, AccessKind kind, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = await db.EventAccess.Where(a => a.EventId == eventId && a.Kind == kind && a.RevokedAtUtc == null).ToListAsync(ct);
        if (active.Count == 0) return 0;
        foreach (var a in active) a.RevokedAtUtc = Now;
        Audit(db, "AccessRevoked", eventId, kind.ToString());
        await db.SaveChangesAsync(ct);
        foreach (var a in active) AccessRevoked?.Invoke(a.Id);
        return active.Count;
    }

    /// <summary>Sets or clears (null) the PIN on the active view link. Guests must enter the new PIN (FR-EVT-04).</summary>
    public async Task SetPinAsync(Guid eventId, string? pin, CancellationToken ct = default)
    {
        if (pin is not null && !PinHasher.IsValidPin(pin)) throw new ArgumentException("PIN must be 4–8 digits.", nameof(pin));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var access = await db.EventAccess
            .Where(a => a.EventId == eventId && a.Kind == AccessKind.View && a.RevokedAtUtc == null)
            .OrderByDescending(a => a.CreatedAtUtc).FirstOrDefaultAsync(ct) ?? throw new KeyNotFoundException("No active link.");
        access.PinHash = pin is null ? null : PinHasher.Hash(pin);
        access.PinProtected = pin is null ? null : SecretBox.Encrypt(LinkKey, pin);
        Audit(db, pin is null ? "PinRemoved" : "PinSet", eventId, null);
        await db.SaveChangesAsync(ct);
        AccessRevoked?.Invoke(access.Id); // cached "PIN ok" decisions must be re-checked
        EventChanged?.Invoke(eventId);
    }

    /// <summary>Validates a private link. Returns null for unknown, revoked, mismatched or deleted links.</summary>
    public async Task<GuestAccess?> ResolveLinkAsync(string slug, string token, AccessKind kind = AccessKind.View, CancellationToken ct = default)
    {
        if (!Tokens.LooksLikeToken(token)) return null;
        var hash = Tokens.Hash(token);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var access = await db.EventAccess.AsNoTracking().FirstOrDefaultAsync(a => a.TokenHash == hash, ct);
        if (access is null || access.RevokedAtUtc is not null || access.Kind != kind) return null;
        if (!Tokens.HashEquals(token, access.TokenHash)) return null;
        var e = await db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == access.EventId, ct);
        if (e is null || e.State == EventState.Deleted || !string.Equals(e.Slug, slug, StringComparison.Ordinal)) return null;
        return new GuestAccess(e, access);
    }

    /// <summary>Re-checks an access row named in a cookie: still active and for this event?</summary>
    public async Task<EventAccess?> GetValidAccessAsync(Guid accessId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.EventAccess.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accessId && a.RevokedAtUtc == null, ct);
    }

    public static bool VerifyPin(EventAccess access, string pin) =>
        access.PinHash is null || (PinHasher.IsValidPin(pin) && PinHasher.Verify(pin, access.PinHash));

    // ---- QR & invite ---------------------------------------------------------------------
    /// <summary>FR-EVT-05: printable PNG generated locally.</summary>
    public static byte[] QrPng(string url, int pixelsPerModule = 12)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule);
    }

    public async Task<string> SaveQrAsync(LiveEvent e, string url, CancellationToken ct = default)
    {
        var dir = paths.EventAssetsDir(e.Id);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "qr.png");
        await File.WriteAllBytesAsync(file, QrPng(url), ct);
        return file;
    }

    public string InviteText(LiveEvent e, EventAccess access, string baseUrl, string? businessName) =>
        EventText.Invite(e, LinkUrl(baseUrl, e, access), PinFor(access), businessName);

    // ---- ILiveEventStore (going live) ---------------------------------------------------
    public async Task<LiveEvent> SetStateAsync(Guid eventId, EventState state, string actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Events.FirstOrDefaultAsync(x => x.Id == eventId, ct) ?? throw new KeyNotFoundException("Event not found.");
        if (state == EventState.Live && e.State != EventState.Paused)
        {
            // FR-EVT-10: one live event at a time.
            var other = await db.Events.AnyAsync(x => x.Id != eventId && (x.State == EventState.Live || x.State == EventState.Paused), ct);
            if (other) throw new InvalidOperationException("Another event is already live. End it before going live with this one.");
        }
        var from = e.State;
        e.State = EventStateMachine.Transition(from, state);
        e.UpdatedAtUtc = Now;
        if (state == EventState.Ended) e.ReplayExpiresAtUtc = ReplayExpiry(e, Now);
        db.AuditLog.Add(new AuditEntry { AtUtc = Now, Actor = actor, Action = "StateChanged", EntityId = eventId, Detail = $"{from} -> {state}" });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Event {EventId} state {From} -> {To}", eventId, from, state);
        EventChanged?.Invoke(eventId);
        return e;
    }

    public async Task<StreamSession> StartSessionAsync(StreamSession session, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.StreamSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session;
    }

    public async Task EndSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var s = await db.StreamSessions.FirstOrDefaultAsync(x => x.Id == sessionId, ct);
        if (s is null) return;
        s.EndedAtUtc = Now;
        await db.SaveChangesAsync(ct);
    }

    public async Task AddIncidentAsync(Incident incident, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.Incidents.Add(incident);
        var s = await db.StreamSessions.FirstOrDefaultAsync(x => x.Id == incident.SessionId, ct);
        if (s is not null) s.Incidents++;
        await db.SaveChangesAsync(ct);
    }

    public async Task UpsertRecordingAsync(Recording recording, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Recordings.FirstOrDefaultAsync(r => r.Path == recording.Path, ct);
        if (existing is null)
        {
            db.Recordings.Add(recording);
        }
        else
        {
            existing.SizeBytes = recording.SizeBytes;
            existing.DurationSec = recording.DurationSec;
            existing.Finalized = recording.Finalized;
        }
        await db.SaveChangesAsync(ct);
        EventChanged?.Invoke(recording.EventId);
    }

    public async Task<IReadOnlyList<Recording>> GetRecordingsAsync(Guid eventId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Recordings.AsNoTracking().Where(r => r.EventId == eventId).ToListAsync(ct);
    }

    // ---- helpers -----------------------------------------------------------------------
    private EventAccess NewAccess(Guid eventId, AccessKind kind, string? pin)
    {
        var a = new EventAccess { Id = Guid.NewGuid(), EventId = eventId, Kind = kind, CreatedAtUtc = Now };
        a.TokenHash = Tokens.Hash(TokenFor(a));
        if (pin is not null)
        {
            a.PinHash = PinHasher.Hash(pin);
            a.PinProtected = SecretBox.Encrypt(LinkKey, pin);
        }
        return a;
    }

    private static DateTime? ReplayExpiry(LiveEvent e, DateTime endedAt) =>
        e.ReplayExpiry == Core.Events.ReplayExpiry.Never ? null : endedAt.AddDays((int)e.ReplayExpiry);

    private static async Task<string> UniqueSlugAsync(EventStudioDbContext db, string baseSlug, CancellationToken ct)
    {
        var slug = baseSlug;
        for (var i = 2; await db.Events.AnyAsync(e => e.Slug == slug, ct); i++) slug = $"{baseSlug}-{i}";
        return slug;
    }

    private void Audit(EventStudioDbContext db, string action, Guid? id, string? detail) =>
        db.AuditLog.Add(new AuditEntry { AtUtc = Now, Actor = "Operator", Action = action, EntityId = id, Detail = detail });

    private static void Validate(LiveEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.Title)) throw new ArgumentException("Please enter a title.");
        if (e.Title.Length > 200) throw new ArgumentException("Title is too long (max 200 characters).");
        if (e.DurationMin is < 10 or > 24 * 60) throw new ArgumentException("Duration must be between 10 minutes and 24 hours.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(e.AccentColor ?? "", "^#[0-9A-Fa-f]{6}$"))
            throw new ArgumentException("Accent colour must look like #E0457B.");
        if (e.ExpectedViewers < 0) throw new ArgumentException("Expected viewers can't be negative.");
        if (e.HostMessage?.Length > 2000) throw new ArgumentException("Host message is too long (max 2000 characters).");
    }

    /// <summary>Copies operator-editable fields only (never Id/Slug/State/timestamps).</summary>
    private static LiveEvent Copy(LiveEvent from, LiveEvent to)
    {
        to.Title = from.Title.Trim();
        to.Type = from.Type;
        to.StartsAtUtc = DateTime.SpecifyKind(from.StartsAtUtc, DateTimeKind.Utc);
        to.TimeZoneId = from.TimeZoneId;
        to.DurationMin = from.DurationMin;
        to.ClientName = from.ClientName;
        to.ClientPhone = from.ClientPhone;
        to.ClientEmail = from.ClientEmail;
        to.VenueName = from.VenueName;
        to.VenueAddress = from.VenueAddress;
        to.HostMessage = from.HostMessage;
        to.AccentColor = from.AccentColor;
        to.ExpectedViewers = from.ExpectedViewers;
        to.ViewerCap = from.ViewerCap;
        to.ShowViewerCount = from.ShowViewerCount;
        to.ChatEnabled = from.ChatEnabled;
        to.SlowModeSec = from.SlowModeSec;
        to.ReplayEnabled = from.ReplayEnabled;
        to.ReplayExpiry = from.ReplayExpiry;
        to.Notes = from.Notes;
        to.CoverPath ??= from.CoverPath;
        return to;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Could not delete {Dir}", dir);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Could not delete {Dir}", dir);
        }
    }
}
