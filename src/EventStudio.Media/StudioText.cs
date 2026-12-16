using EventStudio.Core.Phone;
using EventStudio.Media.Cloud;
using EventStudio.Media.Process;

namespace EventStudio.Media;

/// <summary>
/// D-111 (review items 11, 13): the Studio screen's status lines, kept out of the WPF code so they have tests. The
/// screen only shows them.
/// </summary>
public static class StudioText
{
    public const string NoPhone = "No phone connected. Press \"Pair phone\" and scan the QR code with the phone.";

    /// <summary>The cloud line (D-065), and whether it's a problem (shown in amber).</summary>
    public static (string? Text, bool Problem) Cloud(CloudMirrorStatus s, DateTimeOffset now)
    {
        if (!s.Active) return (s.OffReason is { } off ? $"🖥️ Guests watch from this PC — {off.Text}." : null, s.OffReason?.Problem == true);
        if (!s.Healthy)
            return ($"⚠️ Cloud uploads are failing — new guests watch from this PC (limited by your upload). {s.LastError}", true);
        if (s.LastUploadAt is not { } last) return ("☁️ Cloud delivery: starting the first upload…", false);
        var ago = Math.Max(0, (now - last).TotalSeconds);
        var behind = s.CopiesBehind is { } c ? $"   ·   ⚠️ {c} upload behind — guests get the other qualities" : "";
        if (s.LowerQualitiesMissing) behind += "   ·   ⚠️ Lower qualities not available yet — guests get the phone's quality"; // D-109
        return ($"☁️ Guests watch from the cloud   ·   last upload {ago:0}s ago   ·   {s.SegmentsUploaded} chunks, {s.BytesUploaded / 1e6:0} MB uploaded{behind}", false);
    }

    /// <summary>The phone camera line (FR-PHONE-05).</summary>
    public static string Phone(PhoneFeedStatus s, string? unavailable, bool live) =>
        unavailable is { } why ? "⚠ " + why
        : !s.Connected ? NoPhone
        : s.LastDataAt is null ? "📱 Phone connected — waiting for video…"
        : $"📱 Phone sending video{(s.MimeType is null ? "" : $" ({s.MimeType})")}, {s.BytesReceived / 1_000_000.0:0} MB received" +
          (s.FeedingPipeline && live ? " — on air" : "");

    /// <summary>
    /// D-121: the phone line with a backup phone: which phone is on air, and how the other one is doing.
    /// </summary>
    public static string Phones(PhoneFeeds f, string? unavailable, bool live)
    {
        var line = Phone(f.Of(f.Active), unavailable, live);
        if (unavailable is not null) return line;
        if (f.Active == CameraRole.Backup && f.Backup.Connected)
            return line.Replace("📱 Phone", "📱 Backup phone", StringComparison.Ordinal) +
                   (f.Main.Connected ? " · main phone back, returns when it has sent steadily" : " · main phone not connected");
        return f.Backup.Connected ? line + " · backup phone ready" : line;
    }

    /// <summary>The encoder line while live; the outgoing rate is measured from the chunks written (D-011).</summary>
    public static string Stats(FfmpegProgress? p, string? rate) => p is null
        ? "Starting…"
        : $"Encoder FPS {p.Fps:0.#}   ·   Outgoing {rate ?? "…"}   ·   Dropped {p.DropFrames}   ·   Duplicated {p.DupFrames}   ·   Speed {p.Speed:0.00}×";

    /// <summary>FR-LIVE-07/FR-SRC-09: shown while the stream restarts itself (the operator needn't act).</summary>
    public static string Healing(int attempt, TimeSpan delay) => attempt <= 1
        ? $"The stream stopped and is restarting by itself (in {delay.TotalSeconds:0} s). Guests keep their page."
        : $"Still reconnecting (attempt {attempt}). If the camera or capture dongle was unplugged, plug it back in — " +
          "guests see \"We'll be right back\" until it works again.";
}
