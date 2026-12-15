using EventStudio.Core.Media;
using EventStudio.Media.Cloud;

namespace EventStudio.Media;

/// <summary>D-086: the live stream as the phone's health light sees it — video into FFmpeg, restarts, cloud uploads.</summary>
public sealed class LiveStreamHealth(LiveSessionService live, CloudMirror? cloud) : IStreamHealthSource
{
    public PcStreamHealth? Read(Guid eventId)
    {
        if (live.LiveEventId != eventId) return null;
        // Not judged until the first chunks are in the cloud (guests use the PC until then anyway).
        bool? uploading = cloud is not null && cloud.IsActive(eventId) && cloud.IsReady(eventId) ? cloud.PlaylistUrl(eventId) is not null : null;
        return new PcStreamHealth(live.VideoFlowing, live.IsHealing && !live.VideoFlowing, uploading, live.VideoStarting,
            uploading is null ? null : cloud!.Status.CopiesBehind);
    }
}
