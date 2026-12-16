using System.Diagnostics;

namespace EventStudio.Web.Tests;

/// <summary>
/// D-116: the guest player's and the camera page's decisions (web/assets/*-logic.js) have fast unit tests in Node
/// (tests/web/*.test.mjs). Run here so `dotnet test` and CI include them; skipped where Node isn't installed.
/// </summary>
public class WebScriptTests
{
    [Fact]
    public async Task Guest_and_camera_page_decisions_pass_their_unit_tests()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "EventStudio.sln"))) root = root.Parent!;
        // D-125: the Cloudflare control page's tests too (tools/cloudflare), so CI runs them.
        var tests = Directory.GetFiles(Path.Combine(root.FullName, "tests", "web"), "*.test.mjs")
            .Concat(Directory.GetFiles(Path.Combine(root.FullName, "tools", "cloudflare"), "*.test.mjs")).ToArray();
        tests.Should().HaveCountGreaterThanOrEqualTo(3);

        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root.FullName };
        start.ArgumentList.Add("--test");
        start.ArgumentList.Add("--test-reporter=tap"); // the same output on every Node version
        foreach (var t in tests) start.ArgumentList.Add(t);
        Process? node;
        try { node = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception) { node = null; }
        Assert.SkipWhen(node is null, "Node.js not installed");

        using (node)
        {
            var output = node!.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var errors = node.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await node.WaitForExitAsync(TestContext.Current.CancellationToken);
            node.ExitCode.Should().Be(0, await output + await errors);
            (await output).Should().Contain("# fail 0");
        }
    }
}
