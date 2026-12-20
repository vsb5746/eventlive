namespace EventStudio.Core.Updates;

/// <summary>D-139: where the self-update stands, for the Studio's Settings and the control page.</summary>
public enum UpdateState
{
    /// <summary>This copy can't update itself (not signed, installed for one user only, not Windows, turned off).</summary>
    Unavailable,
    /// <summary>Not checked yet.</summary>
    Idle,
    Checking,
    UpToDate,
    /// <summary>A newer release exists; it installs when allowed (on start) or with Update now.</summary>
    Available,
    Downloading,
    /// <summary>Handed to the update task: EventStudio closes, installs and opens again.</summary>
    Installing,
    /// <summary>The last check or update did not work; <see cref="UpdateStatus.Message"/> says why.</summary>
    Failed,
}

/// <summary>D-139: the self-update's state. Versions as "0.23.0".</summary>
public sealed record UpdateStatus(UpdateState State, string Current, string? Latest, string Message, DateTimeOffset? CheckedAt)
{
    public static UpdateStatus Initial(string current) => new(UpdateState.Idle, current, null, "", null);
}

/// <summary>What is going on now, for <see cref="UpdateRules.Blocker"/>.</summary>
public sealed record UpdateContext(bool OnAir, bool CameraConnected, DateTime? NextStartsAtUtc);

/// <summary>D-139: EventStudio updating itself from its GitHub releases. Implemented in EventStudio.Network.</summary>
public interface IAppUpdater
{
    UpdateStatus Status { get; }

    /// <summary>Asks GitHub for the latest release (no download).</summary>
    Task<UpdateStatus> CheckAsync(CancellationToken ct = default);

    /// <summary>
    /// Downloads, checks and hands the newest release to the update task, then EventStudio closes and opens again
    /// updated (about a minute). Refused while an event is live or a phone camera is connected.
    /// </summary>
    Task<UpdateStartResult> UpdateNowAsync(CancellationToken ct = default);
}

public sealed record UpdateStartResult(bool Started, string Message);

/// <summary>D-139: the self-update's decisions, without network or Windows (unit-tested).</summary>
public static class UpdateRules
{
    /// <summary>On its own, an update installs only this long after EventStudio starts (the PC was just turned on).</summary>
    public static readonly TimeSpan AutoWindow = TimeSpan.FromMinutes(15);

    /// <summary>An event starting within this time blocks the automatic update (as for auto-off, D-103).</summary>
    public static readonly TimeSpan EventSoon = TimeSpan.FromHours(2);

    /// <summary>"v0.23.0", "0.23.0", "0.23.0+abc", "0.23.0.1" → the version; anything else → null.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) s = s[..cut];
        if (s.Count(c => c == '.') is < 2 or > 3) return null;
        return Version.TryParse(s, out var v) && v.Major >= 0 ? v : null;
    }

    /// <summary>Text for a version: three parts, a fourth only when it isn't 0.</summary>
    public static string Text(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    /// <summary>True when <paramref name="latest"/> is a newer version than <paramref name="current"/>.</summary>
    public static bool IsNewer(string? latest, string? current) =>
        ParseVersion(latest) is { } l && ParseVersion(current) is { } c && Norm(l) > Norm(c);

    private static Version Norm(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    /// <summary>The release's installer file name (release.yml): EventStudio-Setup-0.23.0.exe.</summary>
    public static string InstallerName(string version) => $"EventStudio-Setup-{version}.exe";

    /// <summary>
    /// Why an update can't start now (null = it can). Never while live or with a phone camera connected: EventStudio
    /// closes for about a minute. The automatic one also waits while an event starts within 2 hours (someone may be
    /// setting up); Update now, pressed by a person, doesn't.
    /// </summary>
    public static string? Blocker(UpdateContext c, DateTime nowUtc, bool automatic)
    {
        if (c.OnAir) return "An event is live. Update after it ends.";
        if (c.CameraConnected) return "A phone camera is connected. Stop the camera first, then update.";
        if (automatic && c.NextStartsAtUtc is { } at && at - nowUtc < EventSoon)
            return "An event starts within 2 hours, so it won't update by itself now. Press Update now to update anyway.";
        return null;
    }

    /// <summary>The automatic update installs only in the first minutes after EventStudio started.</summary>
    public static bool InAutoWindow(DateTimeOffset startedAt, DateTimeOffset now) => now - startedAt <= AutoWindow;
}
