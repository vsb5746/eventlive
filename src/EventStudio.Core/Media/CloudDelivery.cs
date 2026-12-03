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

/// <summary>Where guests' players should fetch an event's playlist from when it is not the PC (D-065).</summary>
public interface ICloudMedia
{
    /// <summary>Origin added to the guest page's CSP; null when cloud delivery is off.</summary>
    string? Origin { get; }

    /// <summary>The cloud playlist for this event, or null when guests should use the PC (off, not ready, or failing).</summary>
    string? PlaylistUrl(Guid eventId);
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

    /// <summary>The event ended: upload what is left, including the finished playlist.</summary>
    Task FinishAsync(Guid eventId);

    /// <summary>App closing while live: stop without finishing (the event resumes later).</summary>
    Task StopAsync();
}
