using EventStudio.Core.Media;
using EventStudio.Core.Settings;

namespace EventStudio.Core.Tests;

public class SettingsStoreTests
{
    [Fact]
    public void Round_trips_and_survives_corrupt_file()
    {
        var dir = Directory.CreateTempSubdirectory("es-settings").FullName;
        var store = new SettingsStore(Path.Combine(dir, "settings.json"));

        store.Load().Fps.Should().Be(25, "FR-SRC-03 default");

        store.Save(new AppSettings { LastVideoDevice = "USB Video", Preset = QualityPreset.Strong, Fps = 30 });
        var loaded = store.Load();
        loaded.LastVideoDevice.Should().Be("USB Video");
        loaded.Preset.Should().Be(QualityPreset.Strong);
        loaded.Fps.Should().Be(30);

        File.WriteAllText(store.Path, "{ not json");
        store.Load().Fps.Should().Be(25);
        File.Exists(store.Path + ".bad").Should().BeTrue();
    }
}
