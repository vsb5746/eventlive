using System.Text.Json;
using System.Text.Json.Serialization;
using EventStudio.Core.Media;

namespace EventStudio.Core.Settings;

/// <summary>Non-secret per-machine settings stored in <c>settings.json</c> (§10.4, FR-SRC-10).</summary>
public sealed class AppSettings
{
    public string? LastVideoDevice { get; set; }
    public string? LastAudioDevice { get; set; }
    public SourceKind LastSourceKind { get; set; } = SourceKind.DirectShow;
    public string? LastNetworkUrl { get; set; }
    public int CaptureWidth { get; set; } = 1920;
    public int CaptureHeight { get; set; } = 1080;
    public int Fps { get; set; } = 25;
    public QualityPreset Preset { get; set; } = QualityPreset.Normal;
    public int AudioDelayMs { get; set; }
    public DeinterlaceMode Deinterlace { get; set; } = DeinterlaceMode.Auto;
    public int RotationDegrees { get; set; }
    public bool Mirror { get; set; }
    public EncoderKind? DetectedEncoder { get; set; }
    public int HttpPort { get; set; } = 8080;

    /// <summary>Base of guest links, e.g. https://events.example.com (M1b). Null = this PC's LAN address.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>"Streamed by …" footer and invite signature (FR-WEB-11, D7).</summary>
    public string? BusinessName { get; set; }
    public string? FfmpegPath { get; set; }
}

/// <summary>Loads/saves <see cref="AppSettings"/>. Corrupt files fall back to defaults (and are kept as .bad).</summary>
public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Path { get; } = path;

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(Path)) return new AppSettings();
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path), Json) ?? new AppSettings();
        }
        catch (JsonException)
        {
            File.Copy(Path, Path + ".bad", overwrite: true);
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, Path, overwrite: true); // atomic replace: no half-written settings after a crash
    }
}
