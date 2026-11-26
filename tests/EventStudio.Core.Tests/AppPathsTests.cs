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

    [Fact]
    public void Default_data_root_is_ProgramData_when_writable() =>
        AppPaths.ResolveDefaultDataRoot(_ => true).Should().Be(AppPaths.DefaultDataRoot);

    [Fact]
    public void Default_data_root_falls_back_to_the_user_folder_when_ProgramData_is_locked() =>
        AppPaths.ResolveDefaultDataRoot(_ => false).Should().Be(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EventStudio"));
}
