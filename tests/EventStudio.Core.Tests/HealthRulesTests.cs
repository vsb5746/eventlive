using EventStudio.Core.Health;
using EventStudio.Core.Media;

namespace EventStudio.Core.Tests;

public class HealthRulesTests
{
    private static readonly SystemSnapshot Good = new(200_000_000_000, false, false, true, 30);

    private static PreflightInput Input(SystemSnapshot? s = null, bool device = true, bool web = true, double upload = 50, int viewers = 10,
        SourceKind source = SourceKind.DirectShow) =>
        new(source, device, true, true, web, true, QualityPresets.Normal, 8000, 192, TimeSpan.FromHours(3), upload, viewers, s ?? Good);

    [Fact]
    public void All_good_means_go()
    {
        var items = HealthRules.Preflight(Input());
        items.Should().OnlyContain(i => i.Status == CheckStatus.Ok);
        HealthRules.CanStart(items).Should().BeTrue();
        HealthRules.NeedsOverride(items).Should().BeFalse();
    }

    [Fact]
    public void Missing_camera_or_website_blocks()
    {
        HealthRules.CanStart(HealthRules.Preflight(Input(device: false))).Should().BeFalse();
        HealthRules.CanStart(HealthRules.Preflight(Input(web: false))).Should().BeFalse();
    }

    [Fact]
    public void Low_disk_needs_override_but_can_start()
    {
        // 3 h Normal + master ≈ 14.6 GB; ×1.5 ≈ 22 GB needed (FR-LIVE-01, FR-REC-06).
        var items = HealthRules.Preflight(Input(Good with { FreeBytes = 15_000_000_000 }));
        items.Single(i => i.Name == "Disk space").Status.Should().Be(CheckStatus.Fail);
        HealthRules.CanStart(items).Should().BeTrue();
        HealthRules.NeedsOverride(items).Should().BeTrue("\"Go live anyway\"");
    }

    [Fact]
    public void Warnings_for_capacity_battery_update_and_test_pattern()
    {
        var items = HealthRules.Preflight(Input(Good with { OnBattery = true, UpdateRestartPending = true }, upload: 20, viewers: 30, source: SourceKind.TestPattern));
        items.Single(i => i.Name == "Upload speed").Status.Should().Be(CheckStatus.Warning);
        items.Single(i => i.Name == "Power").Status.Should().Be(CheckStatus.Warning);
        items.Single(i => i.Name == "Windows Update").Message.Should().Contain("Pause");
        items.Single(i => i.Name == "Camera").Message.Should().Contain("Test pattern");
        HealthRules.NeedsOverride(items).Should().BeFalse("warnings don't need an override");
    }

    [Theory]
    [InlineData(50_000_000_000, null)]
    [InlineData(8_000_000_000, CheckStatus.Warning)]   // NFR-05: < 10 GB warn
    [InlineData(1_500_000_000, CheckStatus.Fail)]      // NFR-05: < 2 GB stop master
    public void Disk_thresholds(long free, CheckStatus? expected)
    {
        var w = HealthRules.Live(Good with { FreeBytes = free }, isLive: true, liveBytesPerHour: 4_900_000_000).SingleOrDefault(x => x.Key == "disk");
        (w?.Level).Should().Be(expected);
    }

    [Fact]
    public void Live_warnings_for_battery_update_cpu()
    {
        var w = HealthRules.Live(Good with { OnBattery = true, UpdateRestartPending = true, CpuPercent = 97 }, true, 0);
        w.Select(x => x.Key).Should().BeEquivalentTo(["battery", "update", "cpu"]);
        HealthRules.Live(Good with { OnBattery = true }, isLive: false, 0).Should().BeEmpty("battery only matters while live");
    }

    [Fact]
    public void Phone_source_needs_a_phone_that_is_sending()
    {
        var off = HealthRules.Preflight(Input(source: SourceKind.Phone, device: false));
        HealthRules.CanStart(off).Should().BeFalse();
        off.Should().Contain(x => x.Name == "Camera" && x.Message.Contains("phone"));
        HealthRules.CanStart(HealthRules.Preflight(Input(source: SourceKind.Phone))).Should().BeTrue();
    }
}
