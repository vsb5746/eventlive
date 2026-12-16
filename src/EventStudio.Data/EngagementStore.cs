using EventStudio.Core.Events;
using Microsoft.EntityFrameworkCore;

namespace EventStudio.Data;

/// <summary>Persistence for viewers, chat and the post-event report (FR-WEB-05/06, FR-MOD-*, FR-EVT-09).</summary>
public sealed class EngagementStore(IDbContextFactory<EventStudioDbContext> dbFactory, TimeProvider time)
{
    public const int RecentMessages = 200; // FR-WEB-05: last 200 loaded on join

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    // ---- viewers ----
    public async Task<Viewer> TouchViewerAsync(Guid eventId, string viewerId, string? displayName, string? ipHash, string? uaFamily, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var v = await db.Viewers.FirstOrDefaultAsync(x => x.EventId == eventId && x.Id == viewerId, ct);
        if (v is null)
        {
            v = new Viewer { EventId = eventId, Id = viewerId, FirstSeenUtc = Now };
            db.Viewers.Add(v);
        }
        v.LastSeenUtc = Now;
        if (displayName is not null) v.DisplayName = displayName;
        v.IpHash = ipHash ?? v.IpHash;
        v.UserAgentFamily = uaFamily ?? v.UserAgentFamily;
        await db.SaveChangesAsync(ct);
        return v;
    }

    public async Task AddWatchTimeAsync(Guid eventId, string viewerId, long seconds, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var v = await db.Viewers.FirstOrDefaultAsync(x => x.EventId == eventId && x.Id == viewerId, ct);
        if (v is null) return;
        v.WatchSeconds += Math.Max(0, seconds);
        v.LastSeenUtc = Now;
        await db.SaveChangesAsync(ct);
    }

    public async Task<Viewer?> GetViewerAsync(Guid eventId, string viewerId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Viewers.AsNoTracking().FirstOrDefaultAsync(x => x.EventId == eventId && x.Id == viewerId, ct);
    }

    public async Task SetMutedAsync(Guid eventId, string viewerId, bool muted, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var v = await db.Viewers.FirstOrDefaultAsync(x => x.EventId == eventId && x.Id == viewerId, ct);
        if (v is null) return;
        v.Muted = muted;
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordPeakAsync(Guid eventId, int viewers, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var s = await db.StreamSessions.Where(x => x.EventId == eventId && x.EndedAtUtc == null)
            .OrderByDescending(x => x.StartedAtUtc).FirstOrDefaultAsync(ct);
        if (s is null || viewers <= s.PeakViewers) return;
        s.PeakViewers = viewers;
        await db.SaveChangesAsync(ct);
    }

    // ---- chat ----
    public async Task<ChatMessage> AddMessageAsync(ChatMessage m, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        m.SentAtUtc = Now;
        db.ChatMessages.Add(m);
        await db.SaveChangesAsync(ct);
        return m;
    }

    public async Task<IReadOnlyList<ChatMessage>> RecentAsync(Guid eventId, int count = RecentMessages, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var list = await db.ChatMessages.AsNoTracking()
            .Where(m => m.EventId == eventId && m.DeletedAtUtc == null)
            .OrderByDescending(m => m.Id).Take(count).ToListAsync(ct);
        list.Reverse();
        return list;
    }

    public async Task<IReadOnlyList<ChatMessage>> AllAsync(Guid eventId, bool includeDeleted, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ChatMessages.AsNoTracking()
            .Where(m => m.EventId == eventId && (includeDeleted || m.DeletedAtUtc == null))
            .OrderBy(m => m.Id).ToListAsync(ct);
    }

    public async Task<ChatMessage?> GetPinnedAsync(Guid eventId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(m => m.EventId == eventId && m.IsPinned && m.DeletedAtUtc == null, ct);
    }

    /// <summary>Soft delete (kept out of the guest view and exports unless asked).</summary>
    public async Task<ChatMessage?> DeleteMessageAsync(long id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var m = await db.ChatMessages.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null || m.DeletedAtUtc is not null) return null;
        m.DeletedAtUtc = Now;
        m.IsPinned = false;
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>FR-MOD-04: one pinned message per event; null unpins.</summary>
    public async Task<ChatMessage?> PinAsync(Guid eventId, long? messageId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var p in await db.ChatMessages.Where(m => m.EventId == eventId && m.IsPinned).ToListAsync(ct)) p.IsPinned = false;
        ChatMessage? pinned = null;
        if (messageId is { } id)
        {
            pinned = await db.ChatMessages.FirstOrDefaultAsync(m => m.Id == id && m.EventId == eventId && m.DeletedAtUtc == null, ct);
            if (pinned is not null) pinned.IsPinned = true;
        }
        await db.SaveChangesAsync(ct);
        return pinned;
    }

    // ---- the guest site's room (D-117) ----

    /// <summary>Keeps a message from the room once (by its number there). Returns it and whether it is new here.</summary>
    public async Task<(ChatMessage Message, bool IsNew)> ImportMessageAsync(ChatMessage m, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(x => x.EventId == m.EventId && x.CloudId == m.CloudId, ct);
        if (existing is not null) return (existing, false);
        db.ChatMessages.Add(m);
        await db.SaveChangesAsync(ct);
        return (m, true);
    }

    public async Task<ChatMessage?> GetMessageAsync(long id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.ChatMessages.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    }

    public async Task SetCloudIdAsync(long id, long cloudId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var m = await db.ChatMessages.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null) return;
        m.CloudId = cloudId;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A viewer as the room knows them (the room counts their watch time).</summary>
    public async Task SyncViewerAsync(Viewer from, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var v = await db.Viewers.FirstOrDefaultAsync(x => x.EventId == from.EventId && x.Id == from.Id, ct);
        if (v is null)
        {
            v = new Viewer { EventId = from.EventId, Id = from.Id, FirstSeenUtc = from.FirstSeenUtc };
            db.Viewers.Add(v);
        }
        v.DisplayName = from.DisplayName ?? v.DisplayName;
        v.LastSeenUtc = from.LastSeenUtc > v.LastSeenUtc ? from.LastSeenUtc : v.LastSeenUtc;
        v.WatchSeconds = Math.Max(v.WatchSeconds, from.WatchSeconds);
        v.IpHash = from.IpHash ?? v.IpHash;
        v.UserAgentFamily = from.UserAgentFamily ?? v.UserAgentFamily;
        v.Muted = from.Muted;
        await db.SaveChangesAsync(ct);
    }

    // ---- report ----
    public async Task<EventReport?> BuildReportAsync(Guid eventId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var e = await db.Events.AsNoTracking().FirstOrDefaultAsync(x => x.Id == eventId, ct);
        if (e is null) return null;
        var sessions = await db.StreamSessions.AsNoTracking().Where(s => s.EventId == eventId).ToListAsync(ct);
        var sessionIds = sessions.Select(s => s.Id).ToList();
        var incidents = await db.Incidents.AsNoTracking().Where(i => sessionIds.Contains(i.SessionId)).ToListAsync(ct);
        var viewers = await db.Viewers.AsNoTracking().Where(v => v.EventId == eventId).ToListAsync(ct);
        var chat = await db.ChatMessages.CountAsync(m => m.EventId == eventId && m.DeletedAtUtc == null, ct);

        var live = TimeSpan.FromSeconds(sessions.Sum(s => ((s.EndedAtUtc ?? Now) - s.StartedAtUtc).TotalSeconds));
        return new EventReport(eventId, e.Title,
            sessions.Count == 0 ? null : sessions.Min(s => s.StartedAtUtc),
            sessions.Where(s => s.EndedAtUtc is not null).Select(s => s.EndedAtUtc).DefaultIfEmpty().Max(),
            live, sessions.Count,
            sessions.Count == 0 ? 0 : sessions.Max(s => s.PeakViewers),
            viewers.Count,
            TimeSpan.FromSeconds(viewers.Sum(v => v.WatchSeconds)),
            chat, incidents.Count, incidents.OrderBy(i => i.AtUtc).ToList());
    }
}
