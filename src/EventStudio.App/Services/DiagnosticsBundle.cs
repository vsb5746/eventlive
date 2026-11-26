using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EventStudio.Core;
using EventStudio.Core.Media;
using EventStudio.Data;
using EventStudio.Media.Process;
using EventStudio.Network;

namespace EventStudio.App.Services;

/// <summary>
/// FR-OPS-02 "Create diagnostics bundle": logs, settings (personal/secret fields removed), device list, encoder test,
/// system info. Never includes secrets.bin, certificates, the database, recordings or guest data.
/// </summary>
public sealed class DiagnosticsBundle(AppPaths paths, FfmpegLocator locator, IDeviceService devices, IEncoderProbe encoders, EventService events)
{
    private static readonly string[] RedactedSettings = ["AcmeEmail", "LastNetworkUrl"];

    public async Task<string> CreateAsync(string zipPath, CancellationToken ct = default)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        if (Directory.Exists(paths.LogsDir))
        {
            foreach (var f in Directory.EnumerateFiles(paths.LogsDir).Where(f => File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddDays(-7)))
            {
                // Logs are open for writing (shared); copy via a shared read.
                await using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                await using var dst = zip.CreateEntry("logs/" + Path.GetFileName(f)).Open();
                await src.CopyToAsync(dst, ct);
            }
        }

        if (File.Exists(paths.SettingsFile))
        {
            var node = JsonNode.Parse(await File.ReadAllTextAsync(paths.SettingsFile, ct))?.AsObject();
            if (node is not null)
            {
                foreach (var k in RedactedSettings) if (node.ContainsKey(k)) node[k] = "(removed)";
                await Write(zip, "settings-redacted.json", node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        await Write(zip, "system.txt", await SystemInfoAsync(ct));
        return zipPath;
    }

    private async Task<string> SystemInfoAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"EventStudio {typeof(DiagnosticsBundle).Assembly.GetName().Version}  ({DateTime.Now:O})");
        sb.AppendLine($"OS: {Environment.OSVersion}  64-bit: {Environment.Is64BitOperatingSystem}  .NET {Environment.Version}");
        sb.AppendLine($"CPU cores: {Environment.ProcessorCount}  Machine: (removed)");
        sb.AppendLine($"Data folder: {paths.DataRoot}");
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            sb.AppendLine($"Drive {d.Name}: {d.AvailableFreeSpace / 1e9:0.0} GB free of {d.TotalSize / 1e9:0} GB");
        var snap = SystemStatus.Read(paths.DataRoot);
        sb.AppendLine($"On battery: {snap.OnBattery}  Update restart pending: {snap.UpdateRestartPending}  Active hours set: {snap.ActiveHoursSet}");
        sb.AppendLine($"LAN addresses: {string.Join(", ", LocalNetwork.GetLanAddresses())}");
        sb.AppendLine($"Firewall rule present: {FirewallHelper.RuleExists()}");

        var ff = locator.FindFfmpeg();
        sb.AppendLine().AppendLine($"FFmpeg: {ff ?? "NOT FOUND"}  integrity: {FfmpegIntegrity.Verify(ff)}");
        if (ff is not null)
        {
            var v = await FfmpegRunner.RunAsync(ff, ["-hide_banner", "-version"], TimeSpan.FromSeconds(10), ct);
            sb.AppendLine(v.Stdout.Split('\n').FirstOrDefault()?.Trim());
            try
            {
                sb.AppendLine().AppendLine("Encoders:");
                foreach (var r in await encoders.ProbeAsync(ct)) sb.AppendLine($"  {r.Encoder}: {(r.Available ? "available" : "unavailable — " + r.Error)}");
                sb.AppendLine().AppendLine("Capture devices:");
                foreach (var d in await devices.ListDevicesAsync(ct)) sb.AppendLine($"  {d.Name} ({d.Kind})");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                sb.AppendLine("  probe failed: " + ex.Message);
            }
        }

        // Event counts only — no titles or client details.
        var all = await events.ListAsync(EventFilter.All, null, ct);
        sb.AppendLine().AppendLine("Events by state: " + string.Join(", ", all.GroupBy(e => e.State).Select(g => $"{g.Key}={g.Count()}")));
        return sb.ToString();
    }

    private static async Task Write(ZipArchive zip, string name, string text)
    {
        await using var s = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        await s.WriteAsync(text);
    }
}
