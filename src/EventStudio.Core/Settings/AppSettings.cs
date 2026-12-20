using System.Text.Json;
using System.Text.Json.Serialization;
using EventStudio.Core.Media;

namespace EventStudio.Core.Settings;

/// <summary>Non-secret per-machine settings stored in <c>settings.json</c> (§10.4, FR-SRC-10).</summary>
public sealed class AppSettings
{
    /// <summary>D7: business name supplied by the owner (26 Nov 2026).</summary>
    public const string DefaultBusinessName = "Pure Heart Events";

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

    /// <summary>"Streamed by …" footer and invite signature (FR-WEB-11, D7 — supplied by the owner).</summary>
    public string? BusinessName { get; set; } = DefaultBusinessName;

    /// <summary>Owner's domain, e.g. events.example.com.au (FR-NET-08). Null = LAN-only links.</summary>
    public string? Domain { get; set; }

    /// <summary>Let's Encrypt contact for expiry notices (optional).</summary>
    public string? AcmeEmail { get; set; }

    /// <summary>Use Let's Encrypt's staging service (test certificates, browsers warn) while setting up.</summary>
    public bool AcmeStaging { get; set; }

    /// <summary>Public ports (FR-NET-01): 80 for HTTP→HTTPS + ACME, 443 for HTTPS.</summary>
    public int PublicHttpPort { get; set; } = 80;
    public int PublicHttpsPort { get; set; } = 443;

    /// <summary>
    /// D-060: phone video may fall back to the HTTPS port when a network blocks the media port (8189). Only with a
    /// domain set up (443 in use). Turn off here if it ever causes trouble.
    /// </summary>
    public bool PhoneVideoOverHttpsPort { get; set; } = true;

    /// <summary>D-061: send the phone's own video to guests (no re-encode on the PC). On by default.</summary>
    public bool PhonePassThrough { get; set; } = true;

    /// <summary>D-097: with pass-through, also make lower qualities for guests with slow internet. On by default.</summary>
    public bool GuestRenditions { get; set; } = true;

    /// <summary>
    /// D-065: guests download the video from cloud storage (Cloudflare R2) instead of from this PC, so the upload speed
    /// no longer limits the number of guests. The upload key is a secret (secrets.bin), not stored here.
    /// </summary>
    public bool CloudDelivery { get; set; }

    /// <summary>D-065: the upload Worker, e.g. https://eventstudio-upload.example.workers.dev.</summary>
    public string? CloudUploadUrl { get; set; }

    /// <summary>D-065: the bucket's public address guests read from, e.g. https://live-media.example.com.</summary>
    public string? CloudMediaUrl { get; set; }

    /// <summary>
    /// D-079: the logs Worker (e.g. https://eventstudio-logs.example.workers.dev). When set, a copy of the log files goes
    /// to a private R2 bucket every minute, sent with the cloud upload key. Empty: no log copies.
    /// </summary>
    public string? CloudLogsUrl { get; set; }

    /// <summary>
    /// D-090: the control page (e.g. https://control.mayilabel.com) that turns the PC on and off from a phone. When set,
    /// its Worker may ask this PC for its status and a host page sign-in link with the control key. Empty: off.
    /// </summary>
    public string? ControlPageUrl { get; set; }

    /// <summary>
    /// D-117: the guest site on Cloudflare (e.g. https://watch.example.com): guest pages, links, PINs, chat and viewers
    /// run there, so guests can open their link while this PC is off; only the video comes from here (or the cloud).
    /// Uses the cloud upload key. Empty: guests use this PC, as before.
    /// </summary>
    public string? GuestSiteUrl { get; set; }

    /// <summary>Upload speed from the ISP plan or a speed test, in Mbps (FR-NET-07 Mode A). 0 = unknown.</summary>
    public double UploadMbps { get; set; }

    /// <summary>FR-MOD-03: words masked in guest chat (one per entry).</summary>
    public List<string> ChatWordFilter { get; set; } = [];

    /// <summary>FR-WEB-11: business logo file name inside the data folder's <c>assets</c> (null = none).</summary>
    public string? LogoFile { get; set; }

    /// <summary>
    /// D-139: install new versions by themselves, in the first 15 minutes after EventStudio starts, when nothing is live
    /// and no event starts within 2 hours. Off: only Update now (Settings or the control page) installs them.
    /// </summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>The setup wizard has been completed (or skipped) once (FR-SETUP).</summary>
    public bool SetupCompleted { get; set; }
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
