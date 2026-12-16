using EventStudio.Core;
using EventStudio.Core.Media;

namespace EventStudio.Core.Tests;

/// <summary>D-110: the one shared-file reader and the one chunk-list parser used by the cloud mirror, the live session and the guest server.</summary>
public sealed class SharedFileAndPlaylistTests
{
    [Fact]
    public async Task A_file_being_read_can_still_be_replaced_and_a_missing_file_reads_as_null()
    {
        // D-069: Windows refuses FFmpeg's rename over a playlist someone holds open.
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "index.m3u8");
        File.WriteAllText(path, "old");
        File.WriteAllText(path + ".tmp", "new");
        (await SharedFile.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).Should().Be("old");
        File.Move(path + ".tmp", path, overwrite: true);
        SharedFile.ReadAllText(path).Should().Be("new");
        SharedFile.ReadAllBytes(Path.Combine(dir, "gone")).Should().BeNull();
        (await SharedFile.ReadAllTextAsync(Path.Combine(dir, "no", "dir"), TestContext.Current.CancellationToken)).Should().BeNull();
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task A_playlist_is_opened_once_per_change_for_all_readers()
    {
        // D-115: every open can make FFmpeg's rename fail, so the cloud upload and the guests share one read per change.
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "index.m3u8");
        File.WriteAllText(path, "seg_00001.ts\n");
        var first = PlaylistFile.Read(path);
        first.Should().Be("seg_00001.ts\n");
        (await PlaylistFile.ReadAsync(path, TestContext.Current.CancellationToken)).Should().BeSameAs(first, "unchanged: no new read");

        // Same size and time: not opened again (the content written behind its back isn't seen).
        var written = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "seg_00002.ts\n");
        File.SetLastWriteTimeUtc(path, written);
        PlaylistFile.Read(path).Should().BeSameAs(first);

        File.WriteAllText(path + ".tmp", "seg_00001.ts\nseg_00002.ts\n");
        File.Move(path + ".tmp", path, overwrite: true);
        PlaylistFile.Read(path).Should().Be("seg_00001.ts\nseg_00002.ts\n");
        PlaylistFile.Read(Path.Combine(dir, "gone.m3u8")).Should().BeNull();
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Chunks_are_listed_in_order_with_their_numbers_and_other_lines_are_ignored()
    {
        const string playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2.0,\nseg_00007.ts\r\n#EXTINF:2.0,\nseg_00008.ts\nother.ts\n../seg_00009.ts\n";
        LivePlaylist.Segments(playlist).Should().Equal(("seg_00007.ts", 7), ("seg_00008.ts", 8));
        LivePlaylist.NewestSegment(playlist).Should().Be(8);
        LivePlaylist.NewestSegment("#EXTM3U\n").Should().Be(-1);
        LivePlaylist.NewestSegment(null).Should().Be(-1);
    }
}
