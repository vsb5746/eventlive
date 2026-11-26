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

    public static bool RuleExists()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{RuleName}\"")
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

    /// <summary>Replaces the rule with one allowing <paramref name="tcpPorts"/>. Returns false if the operator declined UAC.</summary>
    public static bool AddRule(IEnumerable<int> tcpPorts, string exePath)
    {
        var ports = string.Join(",", tcpPorts.Distinct());
        var cmd = $"/c netsh advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1 & " +
                  $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={ports} " +
                  $"program=\"{exePath}\" profile=any";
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
