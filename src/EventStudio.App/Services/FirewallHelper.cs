using System.ComponentModel;
using System.Diagnostics;

namespace EventStudio.App.Services;

/// <summary>
/// FR-NET-02 for the portable build (the installer adds the same rule in M3): an inbound Windows Firewall rule for
/// EventStudio.exe on the guest ports. Adding it needs administrator rights, so Windows shows a UAC prompt.
/// </summary>
public static class FirewallHelper
{
    public const string RuleName = "EventStudio (guests)";
    /// <summary>D-050: the phone camera's WebRTC relay (MediaMTX) receives video on port 8189 UDP/TCP.</summary>
    public const string PhoneRuleName = "EventStudio (phone camera)";

    /// <summary>Both rules are present (the phone rule only matters when the relay is installed).</summary>
    public static bool RuleExists(bool withPhone = true) => Exists(RuleName) && (!withPhone || Exists(PhoneRuleName));

    private static bool Exists(string name)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{name}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
            })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return p.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Replaces the rules: <paramref name="tcpPorts"/> for EventStudio.exe, and (when given) everything for the phone
    /// relay — it only listens beyond this PC on its media port (D-050). One UAC prompt. False if the operator declined.
    /// </summary>
    public static bool AddRule(IEnumerable<int> tcpPorts, string exePath, string? relayExePath = null)
    {
        var ports = string.Join(",", tcpPorts.Distinct());
        var cmd = $"/c netsh advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1 & " +
                  $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={ports} " +
                  $"program=\"{exePath}\" profile=any";
        if (relayExePath is not null)
        {
            cmd += $" & netsh advfirewall firewall delete rule name=\"{PhoneRuleName}\" >nul 2>&1 & " +
                   $"netsh advfirewall firewall add rule name=\"{PhoneRuleName}\" dir=in action=allow program=\"{relayExePath}\" profile=any";
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", cmd)
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            })!;
            p.WaitForExit(30_000);
            return p.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // UAC declined
        }
    }
}
