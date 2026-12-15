using EventStudio.Core.Media;

namespace EventStudio.Core.Tests;

/// <summary>D-097: which lower copies guests get, and the master playlist that lists every quality.</summary>
public sealed class GuestRenditionsTests
{
    [Fact]
    public void Copies_are_the_smaller_presets_best_first()
    {
        GuestRenditions.Below(QualityPreset.Strong).Select(r => r.Name).Should().Equal("720p", "480p");
        GuestRenditions.Below(QualityPreset.Normal).Select(r => r.Name).Should().Equal("480p");
        GuestRenditions.Below(QualityPreset.Weak).Should().BeEmpty("nothing smaller to make");
        var r720 = GuestRenditions.Below(QualityPreset.Strong)[0];
        r720.Should().Be(new GuestRendition("720p", 1280, 720, 2500, 128));
        r720.PlaylistPath.Should().Be("720p/index.m3u8");
        r720.Bandwidth.Should().Be((2500 + 128) * 1100);
        GuestRenditions.AllNames.Should().Equal("480p", "720p", "1080p");
    }

    [Fact]
    public void Master_lists_every_quality_and_starts_players_on_720p()
    {
        var master = GuestRenditions.Master(QualityPresets.Strong, GuestRenditions.Below(QualityPreset.Strong), "index.m3u8", r => r.PlaylistPath);
        master.Should().StartWith("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-INDEPENDENT-SEGMENTS\n");
        master.Should().Contain("#EXT-X-STREAM-INF:BANDWIDTH=5126000,RESOLUTION=1920x1080\nindex.m3u8\n")
            .And.Contain("#EXT-X-STREAM-INF:BANDWIDTH=2890800,RESOLUTION=1280x720\n720p/index.m3u8\n")
            .And.Contain("#EXT-X-STREAM-INF:BANDWIDTH=1460800,RESOLUTION=854x480\n480p/index.m3u8\n");
        GuestRenditions.Uris(master).Should().Equal("720p/index.m3u8", "index.m3u8", "480p/index.m3u8");
    }

    [Fact]
    public void A_720p_phone_starts_on_its_own_picture()
    {
        var master = GuestRenditions.Master(QualityPresets.Normal, GuestRenditions.Below(QualityPreset.Normal), "a", _ => "b");
        GuestRenditions.Uris(master).Should().Equal("a", "b");
    }
}
