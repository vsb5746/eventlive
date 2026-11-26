using System.Runtime.InteropServices;

namespace EventStudio.App.Services;

/// <summary>FR-LIVE-09: keep the PC and screen awake while live.</summary>
internal static partial class PowerManagement
{
    [Flags]
    private enum ExecutionState : uint
    {
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002,
        Continuous = 0x80000000,
    }

    [LibraryImport("kernel32.dll")]
    private static partial ExecutionState SetThreadExecutionState(ExecutionState flags);

    /// <summary>Must be called from a long-lived thread (the UI thread).</summary>
    public static void PreventSleep(bool prevent) =>
        SetThreadExecutionState(prevent
            ? ExecutionState.Continuous | ExecutionState.SystemRequired | ExecutionState.DisplayRequired
            : ExecutionState.Continuous);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus; // 0 = offline (battery), 1 = online, 255 = unknown
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>True when running on battery (warning in FR-LIVE-09).</summary>
    public static bool IsOnBattery() => GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;
}
