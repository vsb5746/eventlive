using System.IO;
using System.Runtime.InteropServices;
using EventStudio.Core.Health;
using Microsoft.Win32;

namespace EventStudio.App.Services;

/// <summary>Windows readings for pre-flight and live health (FR-LIVE-05/09/10, NFR-05).</summary>
public static partial class SystemStatus
{
    private static (ulong Idle, ulong Total)? _lastCpu;

    public static SystemSnapshot Read(string dataRoot) => new(
        FreeBytes(dataRoot),
        PowerManagement.IsOnBattery(),
        UpdateRestartPending(),
        ActiveHoursSet(),
        CpuPercent());

    public static long FreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return long.MaxValue; }
    }

    /// <summary>FR-LIVE-10: Windows has installed updates and wants to restart.</summary>
    public static bool UpdateRestartPending()
    {
        try
        {
            using var wu = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            using var cbs = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            return wu is not null || cbs is not null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>FR-LIVE-10: active hours configured (manual or automatic "smart" active hours).</summary>
    public static bool ActiveHoursSet()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings");
            if (k is null) return false;
            if (k.GetValue("SmartActiveHoursState") is int smart && smart == 1) return true;
            return k.GetValue("ActiveHoursStart") is not null && k.GetValue("ActiveHoursEnd") is not null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; public readonly ulong Value => ((ulong)High << 32) | Low; }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    /// <summary>Whole-PC CPU use since the previous call (FR-LIVE-05).</summary>
    public static double CpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var total = kernel.Value + user.Value; // kernel time includes idle
        var prev = _lastCpu;
        _lastCpu = (idle.Value, total);
        if (prev is not { } p || total <= p.Total) return 0;
        var busy = (total - p.Total) - (idle.Value - p.Idle);
        return Math.Clamp(100.0 * busy / (total - p.Total), 0, 100);
    }
}
