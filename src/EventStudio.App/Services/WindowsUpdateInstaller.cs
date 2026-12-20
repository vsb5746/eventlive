using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using EventStudio.Network.Updates;
using Microsoft.Extensions.Logging;

namespace EventStudio.App.Services;

/// <summary>
/// D-139: hands the checked installer to the update task the setup registered (<c>\EventStudio\Update</c>, runs as
/// SYSTEM, so no administrator prompt), starts the relauncher in this user's session, and closes EventStudio.
/// </summary>
public sealed class WindowsUpdateInstaller(ILogger<WindowsUpdateInstaller> log) : IUpdateInstaller
{
    public const string TaskName = @"\EventStudio\Update";

    private readonly Lazy<string?> _thumbprint = new(ReadThumbprint);
    private (bool Known, string? Why) _why;

    public string? SignerThumbprint => _thumbprint.Value;

    /// <summary>Checked once (the setup registers the task; it doesn't change while EventStudio runs).</summary>
    public string? WhyUnavailable
    {
        get
        {
            if (!_why.Known) _why = (true, FindWhyUnavailable());
            return _why.Why;
        }
    }

    private static string? ReadThumbprint()
    {
        try
        {
            // Only reads who signed it; the update task checks the installer's signature properly (Get-AuthenticodeSignature).
#pragma warning disable SYSLIB0057 // no replacement for reading a signed file's certificate in .NET
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(Environment.ProcessPath!));
#pragma warning restore SYSLIB0057
            return cert.Thumbprint;
        }
        catch (CryptographicException) { return null; } // not signed (a developer build)
    }

    private string? FindWhyUnavailable()
    {
        if (!OperatingSystem.IsWindows()) return "Updates install by themselves only on Windows.";
        if (SignerThumbprint is null) return "This copy of EventStudio isn't signed, so it can't update itself. Install new versions by hand.";
        if (!File.Exists(Script("relaunch.ps1")))
            return "This copy of EventStudio has no update scripts. Install the latest version by hand once.";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", ["/Query", "/TN", TaskName])
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            if (p.ExitCode == 0) return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.LogWarning("Update task check failed: {Error}", ex.Message);
        }
        return "Automatic updates need EventStudio installed for all users (as administrator). Install the latest version by hand once.";
    }

    private static string Script(string name) => Path.Combine(AppContext.BaseDirectory, "update", name);

    public async Task<string?> StartAsync(UpdateRequest request, CancellationToken ct)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EventStudio", "update");
        try
        {
            // First the relauncher (this user): it waits for the task's result.json and opens EventStudio again.
            Process.Start(new ProcessStartInfo("powershell.exe",
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", Script("relaunch.ps1"),
                 "-Exe", Environment.ProcessPath!, "-ResultFile", Path.Combine(dir, AppUpdater.ResultFile)])
            { CreateNoWindow = true, UseShellExecute = false });

            using var task = Process.Start(new ProcessStartInfo("schtasks.exe", ["/Run", "/TN", TaskName])
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            var error = await task.StandardError.ReadToEndAsync(ct);
            await task.WaitForExitAsync(ct);
            if (task.ExitCode != 0)
            {
                log.LogWarning("Update task did not start ({Code}): {Error}", task.ExitCode, error.Trim());
                return "Windows did not start the update task. Install the update by hand.";
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log.LogWarning("Update task did not start: {Error}", ex.Message);
            return "Windows did not start the update task: " + ex.Message;
        }

        // The task waits for EventStudio to close. A moment first, so the control page gets its answer.
        _ = Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ContinueWith(_ =>
            Application.Current?.Dispatcher.InvokeAsync(() => Application.Current.Shutdown()), TaskScheduler.Default);
        return null;
    }
}
