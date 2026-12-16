namespace EventStudio.Core.Media;

/// <summary>
/// D-065 cloud delivery: where the PC uploads the live HLS files (an upload Worker in front of an R2 bucket) and the
/// public address guests' players read them from.
/// </summary>
public sealed record CloudDeliveryConfig(Uri UploadUrl, Uri MediaUrl, string UploadKey)
{
    /// <summary>Settings → a config, or null when cloud delivery is off or incomplete.</summary>
    public static CloudDeliveryConfig? From(bool enabled, string? uploadUrl, string? mediaUrl, string? key)
    {
        if (!enabled || string.IsNullOrWhiteSpace(key)) return null;
        if (!TryHttps(uploadUrl, out var up) || !TryHttps(mediaUrl, out var media)) return null;
        return new CloudDeliveryConfig(up, media, key.Trim());
    }

    /// <summary>
    /// Why <see cref="From"/> gives no config, in words for the operator; null when it would give one. Problem = the
    /// operator turned cloud delivery on but it can't work (worth a warning); otherwise it is simply not turned on.
    /// </summary>
    public static CloudOffReason? WhyOff(bool enabled, string? uploadUrl, string? mediaUrl, string? key)
    {
        if (!enabled)
        {
            var setUp = !string.IsNullOrWhiteSpace(uploadUrl) || !string.IsNullOrWhiteSpace(mediaUrl) || !string.IsNullOrWhiteSpace(key);
            return new CloudOffReason(setUp
                ? "cloud delivery is set up but not turned on (Settings → Cloud delivery: tick \"Guests download the video from the cloud\", then Save)"
                : "cloud delivery is not set up (Settings → Cloud delivery)", false);
        }
        if (!TryHttps(uploadUrl, out _))
            return new("cloud delivery is on but the upload address is missing or not https:// (Settings → Cloud delivery)", true);
        if (!TryHttps(mediaUrl, out _))
            return new("cloud delivery is on but the media address is missing or not https:// (Settings → Cloud delivery)", true);
        if (string.IsNullOrWhiteSpace(key))
            return new("cloud delivery is on but no upload key is saved (Settings → Cloud delivery)", true);
        return null;
    }

    /// <summary>Only https:// addresses without a query (guests' browsers refuse http media on an https page).</summary>
    public static bool TryHttps(string? text, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment) || !string.IsNullOrEmpty(u.UserInfo)) return false;
        uri = u;
        return true;
    }

    /// <summary>scheme://host[:port] guests' players fetch from — added to the guest page's CSP.</summary>
    public string MediaOrigin => MediaUrl.GetLeftPart(UriPartial.Authority);
}

/// <summary>Why guests watch from the PC instead of the cloud (shown in the Studio and the log at Go Live).</summary>
public sealed record CloudOffReason(string Text, bool Problem);

/// <summary>Where guests' players should fetch an event's playlist from when it is not the PC (D-065).</summary>
public interface ICloudMedia
{
    /// <summary>Origin added to the guest page's CSP; null when cloud delivery is off.</summary>
    string? Origin { get; }

    /// <summary>The cloud playlist for this event, or null when guests should use the PC (off, not ready, or failing).</summary>
    string? PlaylistUrl(Guid eventId);

    /// <summary>D-117: until when a finished event's cloud copy may be used (it is deleted after that); null: unknown.</summary>
    DateTime? CopyUntil(Guid eventId) => null;
}

/// <summary>Cloud delivery is off.</summary>
public sealed class NoCloudMedia : ICloudMedia
{
    public static readonly NoCloudMedia Instance = new();
    public string? Origin => null;
    public string? PlaylistUrl(Guid eventId) => null;
}

/// <summary>Copies an event's live HLS output somewhere else while it is live (D-065). Driven by the live session.</summary>
public interface ILiveMirror
{
    /// <summary>Going live (or resuming) with this event.</summary>
    void Start(Guid eventId);

    /// <summary>This event is being uploaded (cloud delivery is on and set up).</summary>
    bool IsActive(Guid eventId);

    /// <summary>The event's playlist is in the cloud, so guests can be pointed there.</summary>
    bool IsReady(Guid eventId);

    /// <summary>Number of the newest chunk of this event that is in the cloud (-1: none yet).</summary>
    int LastUploadedSegment(Guid eventId);

    /// <summary>The event ended: upload what is left, including the finished playlist.</summary>
    Task FinishAsync(Guid eventId);

    /// <summary>App closing while live: stop without finishing (the event resumes later).</summary>
    Task StopAsync();
}
