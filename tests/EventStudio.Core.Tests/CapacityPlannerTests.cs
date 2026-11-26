using EventStudio.Core.Media;
using EventStudio.Core.Planning;

namespace EventStudio.Core.Tests;

public class CapacityPlannerTests
{
    // §9.4 capacity table.
    [Theory]
    [InlineData(QualityPreset.Weak, 20, 10)]
    [InlineData(QualityPreset.Weak, 50, 26)]
    [InlineData(QualityPreset.Weak, 100, 53)]
    [InlineData(QualityPreset.Normal, 20, 5)]
    [InlineData(QualityPreset.Normal, 50, 13)]
    [InlineData(QualityPreset.Normal, 100, 27)]
    [InlineData(QualityPreset.Strong, 20, 3)]
    [InlineData(QualityPreset.Strong, 50, 7)]
    [InlineData(QualityPreset.Strong, 100, 15)]
    public void Viewer_cap_matches_design_table(QualityPreset preset, double uploadMbps, int expected) =>
        CapacityPlanner.MaxViewers(uploadMbps, QualityPresets.Get(preset)).Should().Be(expected);

    [Fact]
    public void Zero_upload_means_zero_viewers() =>
        CapacityPlanner.MaxViewers(0, QualityPresets.Normal).Should().Be(0);

    [Fact]
    public void Disk_estimate_matches_FR_REC_06_example()
    {
        // (2.6 + 8.2 Mbps) × 3 h ≈ 14.6 GB
        var bytes = CapacityPlanner.EstimateDiskBytes(QualityPresets.Normal, 8000, 192, TimeSpan.FromHours(3));
        (bytes / 1e9).Should().BeApproximately(14.6, 0.3);
    }

    [Fact]
    public void Preflight_requires_one_and_a_half_times_the_estimate()
    {
        CapacityPlanner.HasEnoughDisk(150, 100).Should().BeTrue();
        CapacityPlanner.HasEnoughDisk(149, 100).Should().BeFalse();
    }
}
