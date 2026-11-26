namespace EventStudio.Core.Tests;

public class AppPathsTests
{
    [Fact]
    public void Event_folders_follow_the_documented_layout()
    {
        var root = Path.Combine(Path.GetTempPath(), "es-paths");
        var p = new AppPaths(root);
        p.EventLiveDir("abc-123").Should().Be(Path.Combine(root, "events", "abc-123", "live"));
        p.EventMasterDir("abc-123").Should().Be(Path.Combine(root, "events", "abc-123", "master"));
        p.SettingsFile.Should().Be(Path.Combine(root, "settings.json"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    [InlineData("C:")]
    public void Unsafe_event_ids_are_rejected(string id) =>
        FluentActions.Invoking(() => AppPaths.SafeId(id)).Should().Throw<ArgumentException>();
}
