using EventStudio.Core;
using EventStudio.Core.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EventStudio.Data;

public sealed record RetentionResult(int ReplaysExpired, int ViewerIpsCleared, int OldFilesDeleted);

/// <summary>
/// Daily housekeeping (§10.3 RetentionJob): expired replays → video files deleted (FR-REC-04) together with that event's
/// chat and viewer records (PRIV-03); viewer IP hashes cleared after 30 days (PRIV-01); crash reports older than
/// 30 days removed (FR-OPS-01; daily logs roll off by themselves). Master recordings are never touched here.
/// </summary>
public sealed class RetentionService(IDbContextFactory<EventStudioDbContext> dbFactory, AppPaths paths, TimeProvider time, ILogger<RetentionService> logger)
{
    public static readonly TimeSpan IpRetention = TimeSpan.FromDays(30);
    public static readonly TimeSpan FileRetention = TimeSpan.FromDays(30);

    public async Task<RetentionResult> RunAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var expired = await db.Events
            .Where(e => (e.State == EventState.Ended || e.State == EventState.Archived) && e.ReplayExpiresAtUtc != null && e.ReplayExpiresAtUtc < now)
            .ToListAsync(ct);
        var replays = 0;
        foreach (var e in expired)
        {
            var dir = paths.EventLiveDir(e.Id);
            var hadFiles = Directory.Exists(dir);
            if (hadFiles) Directory.Delete(dir, recursive: true);
            var chat = await db.ChatMessages.Where(m => m.EventId == e.Id).ExecuteDeleteAsync(ct);
            var viewers = await db.Viewers.Where(v => v.EventId == e.Id).ExecuteDeleteAsync(ct);
            if (!hadFiles && chat == 0 && viewers == 0) continue;
            replays++;
            db.AuditLog.Add(new AuditEntry { AtUtc = now, Actor = "System", Action = "ReplayExpired", EntityId = e.Id,
                Detail = $"Replay files removed; {chat} chat messages and {viewers} viewer records deleted" });
            logger.LogInformation("Replay of {EventId} expired: files removed, {Chat} chat / {Viewers} viewer records deleted", e.Id, chat, viewers);
        }

        var ipCutoff = now - IpRetention;
        var ips = await db.Viewers.Where(v => v.IpHash != null && v.LastSeenUtc < ipCutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.IpHash, (string?)null), ct);
        await db.SaveChangesAsync(ct);

        var old = 0;
        if (Directory.Exists(paths.LogsDir))
        {
            foreach (var f in Directory.EnumerateFiles(paths.LogsDir, "crash-*.txt"))
            {
                if (File.GetLastWriteTimeUtc(f) < now - FileRetention)
                {
                    File.Delete(f);
                    old++;
                }
            }
        }
        return new RetentionResult(replays, ips, old);
    }
}
