using System.IO.Compression;
using EventStudio.Core.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Data.Tests;

public class RetentionAndBackupTests
{
    [Fact]
    public async Task Expired_replays_lose_files_chat_and_viewers_but_keep_master()
    {
        var f = await DataFixture.CreateAsync();
        var store = new EngagementStore(f.Db, f.Time);
        var e = await f.Events.CreateAsync(new LiveEvent { Title = "Old party", StartsAtUtc = DateTime.UtcNow, ReplayExpiry = ReplayExpiry.Days7 });
        await f.Events.SetStateAsync(e.Id, EventState.Live, "t");
        await f.Events.SetStateAsync(e.Id, EventState.Ended, "t");
        Directory.CreateDirectory(f.Paths.EventLiveDir(e.Id));
        File.WriteAllText(Path.Combine(f.Paths.EventLiveDir(e.Id), "index.m3u8"), "#EXTM3U");
        Directory.CreateDirectory(f.Paths.EventMasterDir(e.Id));
        File.WriteAllText(Path.Combine(f.Paths.EventMasterDir(e.Id), "master_1.mp4"), "x");
        await store.TouchViewerAsync(e.Id, "v1", "Ana", "hash", "Chrome");
        await store.AddMessageAsync(new ChatMessage { EventId = e.Id, AuthorName = "Ana", Text = "hi" });
        var retention = new RetentionService(f.Db, f.Paths, f.Time, NullLogger<RetentionService>.Instance);

        (await retention.RunAsync()).ReplaysExpired.Should().Be(0, "not expired yet");
        f.Time.Advance(TimeSpan.FromDays(8));
        var r = await retention.RunAsync();
        r.ReplaysExpired.Should().Be(1);
        Directory.Exists(f.Paths.EventLiveDir(e.Id)).Should().BeFalse("FR-REC-04");
        File.Exists(Path.Combine(f.Paths.EventMasterDir(e.Id), "master_1.mp4")).Should().BeTrue("the client's master is never auto-deleted");
        (await store.AllAsync(e.Id, true)).Should().BeEmpty("PRIV-03");
        (await store.GetViewerAsync(e.Id, "v1")).Should().BeNull();
        (await f.Events.GetAsync(e.Id))!.IsReplayAvailable(f.Time.GetUtcNow().UtcDateTime).Should().BeFalse();
        (await retention.RunAsync()).ReplaysExpired.Should().Be(0, "idempotent");
    }

    [Fact]
    public async Task Viewer_ip_hashes_cleared_after_30_days()
    {
        var f = await DataFixture.CreateAsync();
        var store = new EngagementStore(f.Db, f.Time);
        var e = await f.Events.CreateAsync(new LiveEvent { Title = "P", StartsAtUtc = DateTime.UtcNow, ReplayExpiry = ReplayExpiry.Never });
        await store.TouchViewerAsync(e.Id, "v1", "Ana", "hash", "Chrome");
        var retention = new RetentionService(f.Db, f.Paths, f.Time, NullLogger<RetentionService>.Instance);
        f.Time.Advance(TimeSpan.FromDays(31));
        (await retention.RunAsync()).ViewerIpsCleared.Should().Be(1, "PRIV-01");
        (await store.GetViewerAsync(e.Id, "v1"))!.IpHash.Should().BeNull();
    }

    [Fact]
    public async Task Backup_then_restore_on_next_start()
    {
        var f = await DataFixture.CreateAsync();
        var e = await f.Events.CreateAsync(new LiveEvent { Title = "Keep me", StartsAtUtc = DateTime.UtcNow });
        File.WriteAllText(f.Paths.SettingsFile, "{\"BusinessName\":\"Pure Heart Events\"}");
        Directory.CreateDirectory(f.Paths.EventAssetsDir(e.Id));
        File.WriteAllBytes(Path.Combine(f.Paths.EventAssetsDir(e.Id), "cover.jpg"), [1, 2, 3]);
        Directory.CreateDirectory(f.Paths.EventMasterDir(e.Id));
        File.WriteAllText(Path.Combine(f.Paths.EventMasterDir(e.Id), "master_1.mp4"), "video");
        var backup = new BackupService(f.Db, f.Paths, NullLogger<BackupService>.Instance);

        var zipPath = Path.Combine(Directory.CreateTempSubdirectory().FullName, "b.zip");
        await backup.CreateAsync(zipPath, includeRecordings: false, "0.5.0");
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            zip.Entries.Select(x => x.FullName).Should().Contain(["eventstudio-backup.json", "eventstudio.db", "settings.json", "secrets.bin",
                $"events/{e.Id:N}/assets/cover.jpg"]);
            zip.Entries.Should().NotContain(x => x.FullName.Contains("master"), "recordings only when asked");
        }

        // Change things after the backup, then restore.
        await f.Events.DeleteAsync(e.Id, deleteRecordings: false);
        await f.Events.CreateAsync(new LiveEvent { Title = "Made later", StartsAtUtc = DateTime.UtcNow });
        backup.StageRestore(zipPath).Version.Should().Be("0.5.0");
        BackupService.ApplyPendingRestore(f.Paths).Should().BeTrue();
        BackupService.ApplyPendingRestore(f.Paths).Should().BeFalse("applied once");

        var titles = (await f.Events.ListAsync()).Select(x => x.Title).ToList();
        titles.Should().Equal("Keep me");
        Directory.GetDirectories(f.Paths.DataRoot, "before-restore-*").Should().ContainSingle("the previous data is kept aside");
    }

    [Fact]
    public async Task Restore_rejects_foreign_or_malicious_zips()
    {
        var f = await DataFixture.CreateAsync();
        var backup = new BackupService(f.Db, f.Paths, NullLogger<BackupService>.Instance);
        var dir = Directory.CreateTempSubdirectory().FullName;

        var notOurs = Path.Combine(dir, "x.zip");
        using (var z = ZipFile.Open(notOurs, ZipArchiveMode.Create)) z.CreateEntry("hello.txt");
        FluentActions.Invoking(() => backup.StageRestore(notOurs)).Should().Throw<InvalidDataException>().WithMessage("*not an EventStudio backup*");

        var evil = Path.Combine(dir, "evil.zip");
        using (var z = ZipFile.Open(evil, ZipArchiveMode.Create))
        {
            using (var s = new StreamWriter(z.CreateEntry(BackupService.ManifestName).Open()))
                s.Write("{\"App\":\"EventStudio\",\"Version\":\"1\",\"CreatedUtc\":\"2026-01-01T00:00:00Z\",\"Machine\":\"x\",\"IncludesRecordings\":false}");
            z.CreateEntry("eventstudio.db");
            z.CreateEntry("../../outside.txt");
        }
        FluentActions.Invoking(() => backup.StageRestore(evil)).Should().Throw<InvalidDataException>().WithMessage("*invalid path*");
        await Task.CompletedTask;
    }
}
