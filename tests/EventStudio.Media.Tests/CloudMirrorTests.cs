using System.Net;
using System.Text;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Core.Security;
using EventStudio.Media.Cloud;
using EventStudio.Media.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;

namespace EventStudio.Media.Tests;

/// <summary>D-065 cloud delivery: what is uploaded, in which order, and when guests are sent to the cloud.</summary>
public sealed class CloudMirrorTests : IDisposable
{
    private static readonly CloudDeliveryConfig Config = new(new Uri("https://up.example.test"), new Uri("https://media.example.test/"), "k3y");
    private readonly AppPaths _paths = new(Directory.CreateTempSubdirectory("es-cloud").FullName);
    private readonly Guid _event = Guid.NewGuid();
    private readonly FakeUploads _uploads = new();
    private CloudDeliveryConfig? _config = Config;

    private string Dir => _paths.EventLiveDir(_event);

    private CloudMirror NewMirror() => new(new HttpClient(_uploads), _paths, new MemorySecrets(), () => _config, TimeProvider.System,
        NullLogger<CloudMirror>.Instance)
    {
        PollInterval = TimeSpan.FromMilliseconds(20),
        RetryDelays = [TimeSpan.FromMilliseconds(10)],
    };

    private void WriteSegments(params int[] numbers)
    {
        Directory.CreateDirectory(Dir);
        var pl = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n");
        foreach (var n in numbers)
        {
            var name = $"seg_{n:00000}.ts";
            if (!File.Exists(Path.Combine(Dir, name))) File.WriteAllBytes(Path.Combine(Dir, name), new byte[100 + n]);
            pl.Append("#EXTINF:2.000000,\n").Append(name).Append('\n');
        }
        // Atomic replace like FFmpeg's: the mirror must never see a half-written playlist (CI caught that race).
        var tmp = Path.Combine(Dir, PipelineBuilder.PlaylistName + ".tmp");
        File.WriteAllText(tmp, pl.ToString());
        Replace(tmp, Path.Combine(Dir, PipelineBuilder.PlaylistName));
    }

    /// <summary>
    /// Windows refuses to replace a file while the mirror has it open for its (short) read: try again, as the next
    /// playlist FFmpeg writes would.
    /// </summary>
    private static void Replace(string tmp, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tmp, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && attempt < 50)
            {
                Thread.Sleep(10);
            }
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        // Up to 10 s: CI runners can be slow.
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        condition().Should().BeTrue();
    }

    [Fact]
    public async Task Uploads_new_chunks_before_the_playlist_and_only_once()
    {
        using var mirror = NewMirror();
        WriteSegments(0, 1);
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));

        _uploads.Paths.Should().HaveCount(3);
        // D-130: chunks go up together (either may finish first), the playlist after both.
        _uploads.Paths.Take(2).Select(p => p.Split('/')[^1]).Should().BeEquivalentTo("seg_00000.ts", "seg_00001.ts");
        _uploads.Paths[2].Should().EndWith("/index.m3u8");
        _uploads.Auth.Should().AllBe("Bearer k3y");
        _uploads.Types.Should().Equal("video/mp2t", "video/mp2t", "application/vnd.apple.mpegurl");
        var folder = _uploads.Paths[0].Split('/')[1];
        folder.Should().MatchRegex("^[0-9a-f]{32}$");
        mirror.PlaylistUrl(_event).Should().Be($"https://media.example.test/{folder}/index.m3u8");
        mirror.Origin.Should().Be("https://media.example.test");

        WriteSegments(0, 1, 2);
        await Until(() => _uploads.Paths.Count >= 5);
        _uploads.Paths.Should().HaveCount(5);
        _uploads.Paths[3].Should().EndWith("/seg_00002.ts");
        _uploads.Paths[4].Should().EndWith("/index.m3u8");
        await Task.Delay(150, TestContext.Current.CancellationToken);
        _uploads.Paths.Should().HaveCount(5, "an unchanged playlist is not uploaded again");
        await mirror.StopAsync();
    }

    [Fact]
    public async Task D130_waiting_chunks_catch_up_three_at_a_time_and_the_playlist_goes_last()
    {
        using var mirror = NewMirror();
        var gate = new TaskCompletionSource();
        _uploads.Hold = p => p.EndsWith(".ts", StringComparison.Ordinal);
        _uploads.Gate = gate.Task;
        WriteSegments(0, 1, 2, 3, 4, 5, 6, 7, 8); // as after a break in the connection
        mirror.Start(_event);
        await Until(() => _uploads.MaxChunksInFlight == 3);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        _uploads.MaxChunksInFlight.Should().Be(3, "no more than three at once");
        gate.SetResult();
        await Until(() => mirror.IsReady(_event));

        var names = _uploads.Snapshot().Paths.Select(p => p.Split('/')[^1]).ToList();
        names.Should().HaveCount(10);
        names[^1].Should().Be("index.m3u8", "the playlist only once every chunk it lists is up");
        names.Take(9).Should().BeEquivalentTo(Enumerable.Range(0, 9).Select(n => $"seg_{n:00000}.ts"));
        File.ReadAllText(Path.Combine(Dir, CloudMirror.MarkerFile)).Should().Be("8");
        await mirror.StopAsync();
    }

    [Fact]
    public async Task D130_a_chunk_failing_in_a_group_keeps_the_marker_before_it_and_is_sent_again()
    {
        using var mirror = NewMirror();
        var failing = true;
        _uploads.FailWhen = p => failing && p.EndsWith("/seg_00004.ts", StringComparison.Ordinal);
        WriteSegments(0, 1, 2, 3, 4, 5);
        mirror.Start(_event);
        await Until(() => mirror.Status.LastError is not null);
        File.ReadAllText(Path.Combine(Dir, CloudMirror.MarkerFile)).Should().Be("3", "3 is the last of an unbroken run that is up");
        mirror.IsReady(_event).Should().BeFalse("no playlist lists a chunk that isn't there");

        failing = false;
        await Until(() => mirror.IsReady(_event));
        File.ReadAllText(Path.Combine(Dir, CloudMirror.MarkerFile)).Should().Be("5");
        var names = _uploads.Snapshot().Paths.Select(p => p.Split('/')[^1]).ToList();
        names.Should().Contain("seg_00004.ts").And.Contain("seg_00005.ts");
        names[^1].Should().Be("index.m3u8");
        names.Take(names.Count - 1).Should().NotContain("index.m3u8");
        await mirror.StopAsync();
    }

    [Fact]
    public async Task A_resumed_event_does_not_upload_old_chunks_again()
    {
        WriteSegments(0, 1);
        using (var first = NewMirror())
        {
            first.Start(_event);
            await Until(() => first.IsReady(_event));
            await first.StopAsync();
        }
        _uploads.Paths.Clear();

        WriteSegments(0, 1, 2);
        using var second = NewMirror();
        second.Start(_event);
        await Until(() => second.IsReady(_event));
        _uploads.Paths.Select(p => p.Split('/')[^1]).Should().Equal("seg_00002.ts", "index.m3u8");
        await second.StopAsync();
    }

    [Fact]
    public async Task Guests_are_sent_to_the_PC_while_uploads_fail()
    {
        using var mirror = NewMirror();
        mirror.UnhealthyAfter = TimeSpan.FromMilliseconds(300);
        mirror.RecoverAfter = TimeSpan.Zero; // the wait before moving back is tested below
        WriteSegments(0);
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));
        mirror.PlaylistUrl(_event).Should().NotBeNull();

        _uploads.Fail = HttpStatusCode.ServiceUnavailable;
        WriteSegments(0, 1);
        await Until(() => mirror.Status.LastError is not null);
        mirror.PlaylistUrl(_event).Should().NotBeNull("a short hiccup is covered by the guests' buffer");
        await Until(() => !mirror.Status.Healthy);
        mirror.PlaylistUrl(_event).Should().BeNull("new guests watch from the PC");

        _uploads.Fail = null;
        await Until(() => mirror.Status.Healthy && mirror.Status.LastError is null);
        mirror.PlaylistUrl(_event).Should().NotBeNull();
        await mirror.StopAsync();
    }

    [Fact]
    public async Task A_refused_key_is_reported_and_never_marks_the_event_ready()
    {
        _uploads.Fail = HttpStatusCode.Unauthorized;
        using var mirror = NewMirror();
        WriteSegments(0);
        mirror.Start(_event);
        await Until(() => mirror.Status.LastError is not null);
        mirror.Status.LastError.Should().Contain("upload key");
        mirror.IsReady(_event).Should().BeFalse();
        mirror.PlaylistUrl(_event).Should().BeNull();
        await mirror.StopAsync();
    }

    [Fact]
    public async Task Finish_uploads_the_ended_playlist_and_keeps_the_replay_in_the_cloud()
    {
        using var mirror = NewMirror();
        WriteSegments(0);
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));

        WriteSegments(0, 1);
        await HlsPlaylist.EnsureEndedAsync(Path.Combine(Dir, PipelineBuilder.PlaylistName), TestContext.Current.CancellationToken);
        await mirror.FinishAsync(_event);

        _uploads.Bodies[^1].Should().Contain(HlsPlaylist.EndTag);
        _uploads.Paths.Count(p => p.EndsWith("seg_00001.ts", StringComparison.Ordinal)).Should().Be(1);
        mirror.IsActive(_event).Should().BeFalse();
        mirror.PlaylistUrl(_event).Should().NotBeNull("the finished event is complete in the cloud");
        mirror.Status.Should().Be(CloudMirrorStatus.Off);
    }

    [Fact]
    public async Task While_live_only_the_newest_chunks_are_listed_and_the_end_lists_all()
    {
        using var mirror = NewMirror();
        mirror.LiveWindowSegments = 2;
        WriteSegments(0, 1, 2, 3);
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));
        _uploads.Paths.Count(p => p.EndsWith(".ts", StringComparison.Ordinal)).Should().Be(4, "every chunk is uploaded");
        var live = _uploads.Bodies[^1];
        EventStudio.Core.Media.LivePlaylist.Segments(live).Select(x => x.Number).Should().Equal(2, 3);
        live.Should().Contain("#EXT-X-MEDIA-SEQUENCE:2");

        await HlsPlaylist.EnsureEndedAsync(Path.Combine(Dir, PipelineBuilder.PlaylistName), TestContext.Current.CancellationToken);
        await mirror.FinishAsync(_event);
        EventStudio.Core.Media.LivePlaylist.Segments(_uploads.Bodies[^1]).Select(x => x.Number).Should().Equal(0, 1, 2, 3);
        _uploads.Bodies[^1].Should().Contain(HlsPlaylist.EndTag);
    }

    [Fact]
    public void Live_window_keeps_sequence_numbers_of_the_full_playlist()
    {
        const string full = "#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:EVENT\n" +
                            "#EXT-X-INDEPENDENT-SEGMENTS\n" +
                            "#EXTINF:2.0,\n#EXT-X-PROGRAM-DATE-TIME:2026-12-03T10:00:00.000+0000\nseg_00000.ts\n" +
                            "#EXT-X-DISCONTINUITY\n#EXTINF:2.0,\nseg_00001.ts\n" +
                            "#EXTINF:2.0,\nseg_00002.ts\n" +
                            "#EXT-X-DISCONTINUITY\n#EXTINF:2.0,\nseg_00003.ts\n";
        var w = EventStudio.Core.Media.LivePlaylist.LiveWindow(full, 2);
        w.Should().StartWith("#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:2\n#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-MEDIA-SEQUENCE:2\n#EXT-X-DISCONTINUITY-SEQUENCE:1\n");
        w.Should().NotContain("PLAYLIST-TYPE").And.NotContain("seg_00001.ts");
        w.Should().EndWith("#EXTINF:2.0,\nseg_00002.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:2.0,\nseg_00003.ts\n");

        var all = EventStudio.Core.Media.LivePlaylist.LiveWindow(full, 300);
        all.Should().Contain("#EXT-X-MEDIA-SEQUENCE:0").And.Contain("seg_00000.ts").And.Contain("PROGRAM-DATE-TIME").And.NotContain("DISCONTINUITY-SEQUENCE");
    }

    [Fact]
    public void Live_window_target_duration_is_that_of_its_own_chunks()
    {
        // D-080 (review 0.13.0 item 4): one 3.6-s chunk after a reconnect made FFmpeg's whole playlist say 4.
        const string full = "#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n" +
                            "#EXTINF:2.0,\nseg_00000.ts\n#EXTINF:3.6,\nseg_00001.ts\n" +
                            "#EXTINF:2.0,\nseg_00002.ts\n#EXTINF:2.5,\nseg_00003.ts\n#EXTINF:1.96,\nseg_00004.ts\n";
        var lp = (string w) => w.Split('\n').Single(l => l.StartsWith("#EXT-X-TARGETDURATION:"));
        lp(EventStudio.Core.Media.LivePlaylist.LiveWindow(full, 3)).Should().Be("#EXT-X-TARGETDURATION:3", "2.5 rounds up to 3");
        lp(EventStudio.Core.Media.LivePlaylist.LiveWindow(full, 1)).Should().Be("#EXT-X-TARGETDURATION:2", "the long chunks have left the window");
        lp(EventStudio.Core.Media.LivePlaylist.LiveWindow(full, 10)).Should().Be("#EXT-X-TARGETDURATION:4");
        lp(EventStudio.Core.Media.LivePlaylist.ForGuests(full + "#EXT-X-ENDLIST\n")).Should().Be("#EXT-X-TARGETDURATION:4", "the replay is FFmpeg's own");
    }

    [Fact]
    public async Task Guests_are_told_when_the_cloud_becomes_usable_or_not()
    {
        using var mirror = NewMirror();
        mirror.UnhealthyAfter = TimeSpan.FromMilliseconds(300);
        mirror.RecoverAfter = TimeSpan.FromSeconds(1);
        var changes = 0;
        mirror.UsableChanged += id => { id.Should().Be(_event); Interlocked.Increment(ref changes); };
        WriteSegments(0);
        mirror.Start(_event);
        await Until(() => Volatile.Read(ref changes) == 1); // first upload: guests move to the cloud

        _uploads.Fail = HttpStatusCode.ServiceUnavailable;
        WriteSegments(0, 1);
        await Until(() => Volatile.Read(ref changes) == 2); // failing: guests move to the PC
        mirror.PlaylistUrl(_event).Should().BeNull();

        _uploads.Fail = null;
        var recovered = System.Diagnostics.Stopwatch.StartNew();
        await Until(() => mirror.Status.Healthy);
        mirror.PlaylistUrl(_event).Should().BeNull("D-074: uploads must work for RecoverAfter before guests move back");
        await Until(() => Volatile.Read(ref changes) == 3); // recovered: back to the cloud
        recovered.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900));
        mirror.PlaylistUrl(_event).Should().NotBeNull();
        await mirror.StopAsync();
    }

    [Fact]
    public async Task Replays_stop_pointing_at_the_cloud_before_the_bucket_deletes_them()
    {
        using var mirror = NewMirror();
        mirror.ReplayLifetime = TimeSpan.FromMilliseconds(300);
        WriteSegments(0);
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));
        await HlsPlaylist.EnsureEndedAsync(Path.Combine(Dir, PipelineBuilder.PlaylistName), TestContext.Current.CancellationToken);
        await mirror.FinishAsync(_event);
        mirror.PlaylistUrl(_event).Should().NotBeNull();
        await Until(() => mirror.PlaylistUrl(_event) is null);
    }

    private void WriteCopy(string name, params int[] numbers)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Dir, name)).FullName;
        var pl = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n");
        foreach (var n in numbers)
        {
            var seg = $"seg_{n:00000}.ts";
            if (!File.Exists(Path.Combine(dir, seg))) File.WriteAllBytes(Path.Combine(dir, seg), new byte[50 + n]);
            pl.Append("#EXTINF:2.000000,\n").Append(seg).Append('\n');
        }
        File.WriteAllText(Path.Combine(dir, PipelineBuilder.PlaylistName + ".tmp"), pl.ToString());
        Replace(Path.Combine(dir, PipelineBuilder.PlaylistName + ".tmp"), Path.Combine(dir, PipelineBuilder.PlaylistName));
    }

    private void WriteMaster() => File.WriteAllText(Path.Combine(Dir, GuestRenditions.MasterName),
        GuestRenditions.Master(QualityPresets.Strong, GuestRenditions.Below(QualityPreset.Strong), PipelineBuilder.PlaylistName, r => r.PlaylistPath));

    [Fact]
    public async Task Lower_copies_get_their_own_folders_and_guests_the_master_once_every_quality_is_there()
    {
        // D-097: each quality in its own unguessable folder (the Worker accepts only "<32 hex>/index.m3u8|seg_N.ts"); the
        // master playlist goes up only after every quality it lists, and only then are guests given it.
        using var mirror = NewMirror();
        var usable = 0;
        mirror.UsableChanged += _ => Interlocked.Increment(ref usable);
        WriteSegments(0);
        WriteMaster();
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));
        var top = _uploads.Paths[0].Split('/')[1];
        mirror.PlaylistUrl(_event).Should().Be($"https://media.example.test/{top}/index.m3u8", "the copies aren't there yet");

        WriteCopy("720p", 0);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        mirror.PlaylistUrl(_event).Should().EndWith($"/{top}/index.m3u8", "480p is still missing");
        WriteCopy("480p", 0);
        await Until(() => mirror.PlaylistUrl(_event)?.Contains(top, StringComparison.Ordinal) == false);

        var (paths, bodies) = _uploads.Snapshot();
        var folders = paths.Select(p => p.Split('/')[1]).Distinct().ToList();
        folders.Should().HaveCount(4, "the phone's own, 720p, 480p and the master");
        var masterFolder = mirror.PlaylistUrl(_event)!.Split('/')[3];
        var masterAt = Array.FindIndex(paths, p => p == $"/{masterFolder}/index.m3u8");
        masterAt.Should().Be(paths.Length - 1, "uploaded last");
        var master = bodies[masterAt];
        GuestRenditions.Uris(master).Should().HaveCount(3).And.AllSatisfy(u => u.Should().MatchRegex("^\\.\\./[0-9a-f]{32}/index\\.m3u8$"))
            .And.Contain($"../{top}/index.m3u8");
        master.Should().Contain("RESOLUTION=1280x720").And.Contain("RESOLUTION=854x480");
        Volatile.Read(ref usable).Should().BeGreaterThanOrEqualTo(2, "watching guests are told to re-check once the master is there");

        // A new chunk of a copy goes to that copy's folder, then its playlist; the master isn't uploaded again.
        var count = paths.Length;
        WriteCopy("480p", 0, 1);
        await Until(() => _uploads.Paths.Count >= count + 2);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        paths = [.. _uploads.Snapshot().Paths.Skip(count)];
        paths.Should().HaveCount(2);
        paths[0].Should().EndWith("/seg_00001.ts");
        paths[1].Split('/')[1].Should().Be(paths[0].Split('/')[1]).And.NotBe(top).And.NotBe(masterFolder);
        File.ReadAllText(Path.Combine(Dir, "480p", ".cloud-uploaded")).Should().Be("1", "each copy remembers its own progress");

        // Copies turned off (no master on the PC): new guests get the phone's own playlist again.
        File.Delete(Path.Combine(Dir, GuestRenditions.MasterName));
        WriteSegments(0, 1);
        await Until(() => mirror.PlaylistUrl(_event)?.Contains(top, StringComparison.Ordinal) == true);
        await mirror.StopAsync();
    }

    [Fact]
    public async Task One_slow_quality_does_not_hold_back_the_others()
    {
        // D-101: the qualities upload at the same time. While the phone's own chunk hangs, the copies' new chunks and
        // playlists still reach the cloud; the hung one follows when it gets through.
        using var mirror = NewMirror();
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);
        await Until(() => mirror.PlaylistUrl(_event) is { } url && url.Contains("/index.m3u8", StringComparison.Ordinal) && _uploads.Snapshot().Paths.Length >= 7);
        // The qualities upload side by side, so the phone's own folder is the one with its 100-byte first chunk.
        var (all, bodies) = _uploads.Snapshot();
        var top = all.Where((p, k) => p.EndsWith("/seg_00000.ts", StringComparison.Ordinal) && bodies[k].Length == 100).Single().Split('/')[1];
        mirror.PlaylistUrl(_event).Should().NotContain(top, "guests have the master");
        var before = all.Length;

        var gate = new TaskCompletionSource();
        _uploads.Hold = path => path.StartsWith($"/{top}/seg_", StringComparison.Ordinal);
        _uploads.Gate = gate.Task;
        WriteSegments(0, 1);
        WriteCopy("720p", 0, 1);
        WriteCopy("480p", 0, 1);
        bool CopiesDone(string[] p) => p.Skip(before).Count(x => !x.Contains(top, StringComparison.Ordinal) && x.EndsWith("/index.m3u8", StringComparison.Ordinal)) == 2;
        await Until(() => CopiesDone(_uploads.Snapshot().Paths));
        _uploads.Snapshot().Paths.Skip(before).Should().NotContain(x => x.Contains(top, StringComparison.Ordinal), "the phone's own chunk is still on its way");

        gate.SetResult();
        await Until(() => _uploads.Snapshot().Paths.Skip(before).Count(x => x.Contains(top, StringComparison.Ordinal)) == 2);
        var mine = _uploads.Snapshot().Paths.Skip(before).Where(x => x.Contains(top, StringComparison.Ordinal)).ToList();
        mine[0].Should().EndWith("/seg_00001.ts");
        mine[1].Should().EndWith("/index.m3u8", "each quality still lists a chunk only after uploading it");
        await mirror.StopAsync();
    }

    [Fact]
    public async Task A_copy_that_falls_behind_leaves_the_cloud_master_and_comes_back_once_it_keeps_up()
    {
        // D-102 (review): each quality has its own health. Failing 720p uploads used to go unnoticed (only the phone's own
        // quality was watched, and its successes reset the shared failure count); guests on 720p stalled.
        using var mirror = NewMirror();
        mirror.CopyBehindAfter = TimeSpan.FromMilliseconds(300);
        mirror.RecoverAfter = TimeSpan.FromMilliseconds(500);
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);
        var masterFolder = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "master");
        var copy720 = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "720p");
        string[] Masters() { var (p, b) = _uploads.Snapshot(); return [.. b.Where((_, k) => p[k] == $"/{masterFolder}/index.m3u8")]; }
        await Until(() => Masters().Length == 1);
        Masters()[0].Should().Contain(copy720);

        _uploads.FailWhen = path => path.StartsWith($"/{copy720}/", StringComparison.Ordinal);
        WriteCopy("720p", 0, 1);
        WriteSegments(0, 1);
        await Until(() => mirror.Status.CopiesBehind == "720p");
        await Until(() => Masters().Length == 2);
        GuestRenditions.Uris(Masters()[1]).Should().HaveCount(2).And.NotContain(u => u.Contains(copy720, StringComparison.Ordinal));
        Masters()[1].Should().NotContain("RESOLUTION=1280x720", "its #EXT-X-STREAM-INF line goes too");
        mirror.Status.Healthy.Should().BeTrue("the phone's own quality is fine: guests stay on the cloud");
        mirror.PlaylistUrl(_event).Should().Contain(masterFolder);

        _uploads.FailWhen = null;
        await Until(() => Masters().Length == 3);
        Masters()[2].Should().Contain(copy720).And.Contain("RESOLUTION=1280x720");
        mirror.Status.CopiesBehind.Should().BeNull();
        await mirror.StopAsync();
    }

    [Fact]
    public async Task A_failing_master_playlist_is_shown_in_the_studio_while_guests_keep_the_phones_quality()
    {
        // D-109: the master playlist has its own health; while it can't go up the Studio says the lower qualities are
        // not available yet, and guests stay on the phone's own quality in the cloud.
        using var mirror = NewMirror();
        mirror.CopyBehindAfter = TimeSpan.FromMilliseconds(300);
        var masterFolder = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "master");
        _uploads.FailWhen = path => path.StartsWith($"/{masterFolder}/", StringComparison.Ordinal);
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);

        await Until(() => mirror.Status.LowerQualitiesMissing);
        mirror.Status.Healthy.Should().BeTrue("the phone's own quality uploads fine");
        mirror.Status.LastError.Should().NotBeNull();
        mirror.PlaylistUrl(_event).Should().NotBeNull().And.NotContain(masterFolder);

        _uploads.FailWhen = null;
        WriteSegments(0, 1);
        await Until(() => !mirror.Status.LowerQualitiesMissing && mirror.Status.LastError is null);
        mirror.PlaylistUrl(_event).Should().Contain(masterFolder);
        await mirror.StopAsync();
    }

    [Fact]
    public async Task A_copy_failing_on_its_own_keeps_its_own_failure_streak()
    {
        // D-102: the phone's own quality uploading fine no longer resets the copy's count, so the log shows the streak.
        var log = new ListLogger();
        using var mirror = new CloudMirror(new HttpClient(_uploads), _paths, new MemorySecrets(), () => _config, TimeProvider.System, log)
        {
            PollInterval = TimeSpan.FromMilliseconds(20),
            RetryDelays = [],
        };
        var copy480 = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "480p");
        _uploads.FailWhen = path => path.StartsWith($"/{copy480}/", StringComparison.Ordinal);
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);
        for (var n = 1; n <= 25; n++) WriteSegments([.. Enumerable.Range(0, n + 1)]);
        await Until(() => log.Lines.Any(l => l.Contains("upload of the 480p copy failed (20 in a row)", StringComparison.Ordinal)));
        log.Lines.Should().NotContain(l => l.Contains("the phone's own quality failed", StringComparison.Ordinal));
        await mirror.StopAsync();
    }

    [Fact]
    public async Task A_failing_master_playlist_is_reported_as_such_and_not_against_the_phones_quality()
    {
        // Review of 0.18.4: the master playlist and the end of the event used to count against the phone's own quality.
        var log = new ListLogger();
        using var mirror = new CloudMirror(new HttpClient(_uploads), _paths, new MemorySecrets(), () => _config, TimeProvider.System, log)
        {
            PollInterval = TimeSpan.FromMilliseconds(20),
            RetryDelays = [],
        };
        var masterFolder = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "master");
        _uploads.FailWhen = path => path.StartsWith($"/{masterFolder}/", StringComparison.Ordinal);
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);
        await Until(() => log.Lines.Any(l => l.Contains("upload of the master playlist failed (1 in a row)", StringComparison.Ordinal)));
        mirror.Status.Healthy.Should().BeTrue("the phone's own quality uploads fine");
        mirror.PlaylistUrl(_event).Should().NotContain(masterFolder, "guests keep the phone's own playlist until the master is up");

        _uploads.FailWhen = null;
        await Until(() => mirror.PlaylistUrl(_event)?.Contains(masterFolder, StringComparison.Ordinal) == true);
        log.Lines.Should().Contain(l => l.Contains("uploads of the master playlist work again", StringComparison.Ordinal))
            .And.NotContain(l => l.Contains("the phone's own quality failed", StringComparison.Ordinal));
        await mirror.StopAsync();
    }

    [Fact]
    public async Task At_the_end_a_failing_copy_is_named_not_the_phones_quality()
    {
        var log = new ListLogger();
        using var mirror = new CloudMirror(new HttpClient(_uploads), _paths, new MemorySecrets(), () => _config, TimeProvider.System, log)
        {
            PollInterval = TimeSpan.FromMilliseconds(20),
            RetryDelays = [],
            FinishTimeout = TimeSpan.FromMilliseconds(300),
        };
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);
        var masterFolder = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "master");
        await Until(() => mirror.PlaylistUrl(_event)?.Contains(masterFolder, StringComparison.Ordinal) == true);

        var copy480 = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "480p");
        _uploads.FailWhen = path => path.StartsWith($"/{copy480}/", StringComparison.Ordinal);
        foreach (var pl in new[] { "", "720p", "480p" })
            File.AppendAllText(Path.Combine(Dir, pl, PipelineBuilder.PlaylistName), HlsPlaylist.EndTag + "\n");
        await mirror.FinishAsync(_event);
        log.Lines.Should().Contain(l => l.Contains("upload of the 480p copy failed", StringComparison.Ordinal))
            .And.NotContain(l => l.Contains("the phone's own quality failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Uploads_give_up_on_a_hung_chunk_within_seconds()
    {
        // D-102 (review): 3 × the 2 s chunk length per attempt, the first retry at once — ~12.5 s for all three attempts
        // instead of ~46 s, inside the 12 s + buffer guests can wait.
        using var mirror = new CloudMirror(new HttpClient(_uploads), _paths, new MemorySecrets(), () => _config, TimeProvider.System,
            NullLogger<CloudMirror>.Instance);
        mirror.ChunkTimeout.Should().Be(TimeSpan.FromSeconds(6));
        mirror.RetryDelays.Should().Equal(TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task The_replay_with_copies_is_finished_only_when_every_quality_has_ended()
    {
        using var mirror = NewMirror();
        mirror.FinishTimeout = TimeSpan.FromSeconds(10);
        WriteSegments(0);
        WriteMaster();
        WriteCopy("720p", 0);
        WriteCopy("480p", 0);
        mirror.Start(_event);
        // The qualities upload side by side (D-101), so the first upload isn't always the phone's own: wait for the
        // master playlist's own folder.
        var masterFolder = CloudMirror.PartKey(MemorySecrets.PathKey, _event, "master");
        await Until(() => mirror.PlaylistUrl(_event)?.Contains(masterFolder, StringComparison.Ordinal) == true);
        var masterUrl = mirror.PlaylistUrl(_event);

        foreach (var pl in new[] { "", "720p", "480p" })
            File.AppendAllText(Path.Combine(Dir, pl, PipelineBuilder.PlaylistName), HlsPlaylist.EndTag + "\n");
        await mirror.FinishAsync(_event);
        var bodies = _uploads.Snapshot().Bodies.Where(b => b.Contains(HlsPlaylist.EndTag, StringComparison.Ordinal)).ToList();
        bodies.Should().HaveCount(3, "every quality's finished playlist");
        mirror.PlaylistUrl(_event).Should().Be(masterUrl, "the replay keeps every quality");
    }

    [Fact]
    public async Task Deleting_an_event_deletes_its_cloud_folder()
    {
        using var mirror = NewMirror();
        WriteSegments(0);
        mirror.Start(_event);
        await Until(() => mirror.IsReady(_event));
        var folder = _uploads.Paths[0].Split('/')[1];
        await mirror.StopAsync();

        (await mirror.DeleteEventAsync(_event, TestContext.Current.CancellationToken)).Should().BeTrue();
        _uploads.Deletes.Should().HaveCount(1 + GuestRenditions.AllNames.Count + 1, "the lower copies and the master playlist too (D-097)");
        _uploads.Deletes[0].Should().Be("/" + folder);
        _uploads.Deletes.Should().OnlyHaveUniqueItems().And.AllSatisfy(d => d.Should().MatchRegex("^/[0-9a-f]{32}$"));

        _uploads.Fail = HttpStatusCode.ServiceUnavailable;
        (await mirror.DeleteEventAsync(_event, TestContext.Current.CancellationToken)).Should().BeFalse();
        _config = null;
        (await mirror.DeleteEventAsync(_event, TestContext.Current.CancellationToken)).Should().BeFalse("cloud delivery isn't set up");
    }

    [Fact]
    public void Off_when_not_configured()
    {
        _config = null;
        using var mirror = NewMirror();
        WriteSegments(0);
        mirror.Start(_event);
        mirror.IsActive(_event).Should().BeFalse();
        mirror.PlaylistUrl(_event).Should().BeNull();
        mirror.Origin.Should().BeNull();
        mirror.Status.OffReason.Should().NotBeNull("the Studio and the log say why guests watch from the PC");
    }

    [Fact]
    public void Off_status_carries_the_reason_from_settings()
    {
        _config = null;
        using var mirror = NewMirror();
        var reason = new CloudOffReason("no key", true);
        mirror.OffReason = () => reason;
        mirror.Start(_event);
        mirror.Status.Active.Should().BeFalse();
        mirror.Status.OffReason.Should().Be(reason);
    }

    [Theory]
    [InlineData(false, "", "", "", false, "not set up")]
    [InlineData(false, "https://up.example", "https://media.example", "k", false, "not turned on")]
    [InlineData(true, "http://up.example", "https://media.example", "k", true, "upload address")]
    [InlineData(true, "https://up.example", "", "k", true, "media address")]
    [InlineData(true, "https://up.example", "https://media.example", " ", true, "no upload key")]
    public void Says_why_cloud_delivery_is_off(bool enabled, string up, string media, string key, bool problem, string words)
    {
        var why = CloudDeliveryConfig.WhyOff(enabled, up, media, key);
        why.Should().NotBeNull();
        why!.Problem.Should().Be(problem);
        why.Text.Should().Contain(words);
        CloudDeliveryConfig.From(enabled, up, media, key).Should().BeNull();
    }

    [Fact]
    public void No_reason_when_cloud_delivery_works() =>
        CloudDeliveryConfig.WhyOff(true, "https://up.example", "https://media.example", "k").Should().BeNull();

    [Fact]
    public void Event_folder_is_stable_per_key_and_unguessable_without_it()
    {
        var id = Guid.NewGuid();
        var a = CloudMirror.EventKey(new byte[32], id);
        a.Should().MatchRegex("^[0-9a-f]{32}$").And.Be(CloudMirror.EventKey(new byte[32], id));
        CloudMirror.EventKey(Enumerable.Repeat((byte)1, 32).ToArray(), id).Should().NotBe(a);
        a.Should().NotContain(id.ToString("N"));
    }

    [Fact]
    public void Reads_chunk_names_from_the_playlist()
    {
        const string pl = "#EXTM3U\n#EXT-X-DISCONTINUITY\n#EXTINF:2,\nseg_00007.ts\r\n#EXTINF:2,\nseg_000010.ts\nother.ts\n#EXT-X-ENDLIST\n";
        EventStudio.Core.Media.LivePlaylist.Segments(pl).Should().Equal(("seg_00007.ts", 7), ("seg_000010.ts", 10));
    }

    [Fact]
    public void Upload_stats_say_how_far_behind_the_cloud_is_and_start_over()
    {
        var stats = new UploadStats();
        stats.Take(TimeSpan.FromMinutes(1)).Should().BeNull("nothing was uploaded");
        stats.Upload(1_000_000, 0.5);
        stats.Upload(2_750_000, 3.5);
        stats.Upload(1_000, 0.1);
        stats.Behind(0.8);
        stats.Behind(4.2);
        stats.Behind(1.1);
        stats.Behind(-1); // clocks a hair apart: never "before" the PC made it

        stats.Take(TimeSpan.FromSeconds(30)).Should().Be(
            "4 new chunks were in the cloud 1.1 s after the PC made them (worst 4.2 s); 3 uploads, slowest 3.5 s; " +
            "sent 1.0 Mbps, upload time 4 s");
        stats.Take(TimeSpan.FromSeconds(30)).Should().BeNull("it starts over");
    }

    [Fact]
    public async Task Logs_how_far_behind_the_cloud_is()
    {
        var log = new ListLogger();
        using var mirror = new CloudMirror(new HttpClient(_uploads), _paths, new MemorySecrets(), () => _config, TimeProvider.System, log)
        {
            PollInterval = TimeSpan.FromMilliseconds(20),
            StatsEvery = TimeSpan.Zero,
        };
        WriteSegments(0, 1);
        mirror.Start(_event);
        await Until(() => log.Lines.Any(l => l.StartsWith("Cloud upload last minute: 2 new chunks", StringComparison.Ordinal)));
        log.Lines.Should().Contain(l => l.Contains("3 uploads", StringComparison.Ordinal), "2 chunks and the playlist");
        await mirror.StopAsync();
    }

    [Theory]
    [InlineData(true, "https://up.example", "https://media.example", "k", true)]
    [InlineData(false, "https://up.example", "https://media.example", "k", false)]
    [InlineData(true, "http://up.example", "https://media.example", "k", false)]
    [InlineData(true, "https://up.example", "https://media.example/?x=1", "k", false)]
    [InlineData(true, "https://up.example", "https://media.example", " ", false)]
    [InlineData(true, "", "https://media.example", "k", false)]
    public void Config_needs_everything_over_https(bool enabled, string up, string media, string key, bool ok) =>
        (CloudDeliveryConfig.From(enabled, up, media, key) is not null).Should().Be(ok);

    public void Dispose()
    {
        try { Directory.Delete(_paths.DataRoot, recursive: true); }
        catch (IOException) { }
    }

    private sealed class FakeUploads : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        public List<string> Paths { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<string> Deletes { get; } = [];
        public List<string?> Auth { get; } = [];
        public List<string?> Types { get; } = [];
        public HttpStatusCode? Fail { get; set; }
        /// <summary>Uploads to paths this matches fail (503): one quality's uploads failing on their own.</summary>
        public Func<string, bool>? FailWhen { get; set; }
        /// <summary>Uploads to paths this matches wait for <see cref="Gate"/> (a slow connection for one quality).</summary>
        public Func<string, bool>? Hold { get; set; }
        public Task Gate { get; set; } = Task.CompletedTask;
        /// <summary>D-130: most chunk uploads in flight at once.</summary>
        public int MaxChunksInFlight { get; private set; }
        private int _chunksInFlight;

        public (string[] Paths, string[] Bodies) Snapshot()
        {
            lock (_lock) return ([.. Paths], [.. Bodies]);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.Host.Should().Be("up.example.test");
            if (Fail is { } f) return new HttpResponseMessage(f);
            if (FailWhen?.Invoke(request.RequestUri.AbsolutePath) == true) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (request.Method == HttpMethod.Delete)
            {
                lock (_lock) Deletes.Add(request.RequestUri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            request.Method.Should().Be(HttpMethod.Put);
            var chunk = request.RequestUri.AbsolutePath.EndsWith(".ts", StringComparison.Ordinal);
            if (chunk) lock (_lock) MaxChunksInFlight = Math.Max(MaxChunksInFlight, ++_chunksInFlight);
            try
            {
                if (Hold?.Invoke(request.RequestUri.AbsolutePath) == true) await Gate.WaitAsync(ct);
            }
            finally
            {
                if (chunk) lock (_lock) _chunksInFlight--;
            }
            var body = await request.Content!.ReadAsStringAsync(ct);
            lock (_lock)
            {
                Paths.Add(request.RequestUri.AbsolutePath);
                Bodies.Add(body);
                Auth.Add(request.Headers.Authorization?.ToString());
                Types.Add(request.Content.Headers.ContentType?.MediaType);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<CloudMirror>
    {
        private readonly Lock _lock = new();
        private readonly List<string> _lines = [];
        public string[] Lines { get { lock (_lock) return [.. _lines]; } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lock) _lines.Add(formatter(state, exception));
        }
    }

    private sealed class MemorySecrets : ISecretStore
    {
        public static readonly byte[] PathKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        public byte[] GetOrCreate(string name, Func<byte[]> create) => PathKey; // same key across "restarts" in a test
        public void Set(string name, byte[] value) { }
    }
}
