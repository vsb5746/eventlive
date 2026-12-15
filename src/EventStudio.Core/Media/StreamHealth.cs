using EventStudio.Core.Events;

namespace EventStudio.Core.Media;

/// <summary>What the PC knows about the live stream for the phone's health light (D-086).</summary>
/// <param name="VideoArriving">FFmpeg is running and new video frames arrived in the last few seconds.</param>
/// <param name="Restarting">Self-healing is restarting the stream.</param>
/// <param name="CloudUploading">Cloud delivery: chunks are uploading and guests use the cloud; false: guests were moved to
/// the PC because uploads fail or lag; null: cloud delivery is off.</param>
/// <param name="Starting">FFmpeg has just started and is waiting for its first frame (after Go Live or a restart).</param>
/// <param name="CloudCopiesBehind">D-102: lower copies whose cloud upload fell behind ("720p"); guests get the others.</param>
public sealed record PcStreamHealth(bool VideoArriving, bool Restarting, bool? CloudUploading, bool Starting = false, string? CloudCopiesBehind = null);

/// <summary>Guests' players (D-085 state machine): how many have the page in front of them, and how many of those are
/// buffering or recovering right now.</summary>
public sealed record GuestPlayback(int Watching, int Buffering)
{
    public static readonly GuestPlayback None = new(0, 0);
}

/// <summary>The phone's light: "green", "amber" or "red", and one short line saying why.</summary>
public sealed record HealthLight(string Level, string Text);

/// <summary>The desktop app's view of the live stream (implemented over the live session and the cloud mirror).</summary>
public interface IStreamHealthSource
{
    /// <summary>Null when this event isn't the one live on this PC.</summary>
    PcStreamHealth? Read(Guid eventId);
}

/// <summary>
/// D-086: one light on the phone camera page so the person filming can tell whether guests are seeing video. Red: guests
/// get no new video (nothing reaches the PC, or nearly every guest is stuck). Amber: video flows but something needs an
/// eye (restarting, cloud upload failing, a third of guests buffering, paused). Green: guests are watching.
/// </summary>
public static class StreamHealth
{
    public const string Green = "green", Amber = "amber", Red = "red";

    /// <param name="state">The event's state: live or paused count as on air; anything else is not live yet / ended.</param>
    /// <param name="phoneSending">The phone's video reaches the PC (connected, video track, data in the last seconds).</param>
    /// <param name="pc">The live stream on the PC; null when this event isn't live on it.</param>
    public static HealthLight Compute(EventState state, bool phoneSending, PcStreamHealth? pc, GuestPlayback guests)
    {
        var live = EventStateMachine.IsOnAir(state);
        if (!live || pc is null)
            return phoneSending
                ? new(Green, "Video reaches the PC — ready to go live")
                : new(Red, "No video reaching the PC yet");

        if (pc.Starting && phoneSending) return new(Amber, "Starting the stream…");
        if (!pc.VideoArriving || !phoneSending)
            return new(Red, pc.Restarting ? "No video — the stream is restarting" : "Guests get no new video");
        if (guests.Watching >= 2 && guests.Buffering == guests.Watching)
            return new(Red, $"All {guests.Watching} guests are stuck buffering");
        if (state == EventState.Paused) return new(Amber, "Paused — guests see “We'll be right back”");
        if (pc.Restarting) return new(Amber, "The stream is restarting");
        if (pc.CloudUploading == false) return new(Amber, "Cloud upload behind — guests watch from the PC");
        if (pc.CloudCopiesBehind is { } copies) return new(Amber, $"Cloud upload of {copies} behind — guests get the other qualities");
        if (guests.Buffering > 0 && guests.Buffering * 3 >= guests.Watching)
            return new(Amber, guests.Watching == 1 ? "The only guest watching is buffering" : $"{guests.Buffering} of {guests.Watching} guests buffering");
        return new(Green, guests.Watching switch
        {
            0 => "Live — video is flowing",
            1 => "Live — 1 guest watching smoothly",
            var n => $"Live — {n} guests watching smoothly",
        });
    }
}
