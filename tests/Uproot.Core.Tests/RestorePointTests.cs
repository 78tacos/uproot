using System.Diagnostics;
using System.Text;
using Uproot.Core;
using Xunit;

namespace Uproot.Core.Tests;

/// <summary>
/// RestorePoint process handling: concurrent stdout/stderr draining prevents pipe-buffer deadlocks,
/// and the timeout token bounds both stream reads and process exit while killing hung processes.
/// </summary>
public sealed class RestorePointTests
{
    private static ProcessStartInfo ShellStartInfo(string unixCommand, string windowsCommand)
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe")
            : new ProcessStartInfo("/bin/sh");

        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        if (OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(windowsCommand);
        }
        else
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(unixCommand);
        }

        return startInfo;
    }

    [Fact]
    public async Task RunAsync_drains_large_stderr_without_deadlocking_and_parses_CREATED()
    {
        // Write >256 KB to stderr (far exceeding Linux 64 KB / Windows 4 KB pipe buffers) before
        // writing CREATED to stdout. Previously, unread redirected stderr deadlocked indefinitely.
        var startInfo = ShellStartInfo(
            unixCommand: "i=0; line='0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'; while [ $i -lt 4200 ]; do printf '%s\\n' \"$line\" >&2; i=$((i+1)); done; printf 'CREATED\\n'",
            windowsCommand: "for /L %i in (1,1,4200) do @echo 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef 1>&2 & echo CREATED");

        var outcome = await RestorePoint.RunAsync(startInfo, TimeSpan.FromSeconds(15), CancellationToken.None);

        Assert.True(outcome.Created);
        Assert.Equal("Created a restore point.", outcome.Message);
    }

    [Fact]
    public async Task RunAsync_enforces_timeout_when_process_hangs_without_closing_stdout()
    {
        var startInfo = ShellStartInfo(
            unixCommand: "sleep 30",
            windowsCommand: "ping -n 31 127.0.0.1 >nul");

        var sw = Stopwatch.StartNew();
        var outcome = await RestorePoint.RunAsync(startInfo, TimeSpan.FromMilliseconds(400), CancellationToken.None);
        sw.Stop();

        Assert.False(outcome.Created);
        Assert.Contains("timed out", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt timeout, took {sw.Elapsed}.");
    }

    [Fact]
    public async Task RunAsync_propagates_caller_cancellation_promptly()
    {
        var startInfo = ShellStartInfo(
            unixCommand: "sleep 30",
            windowsCommand: "ping -n 31 127.0.0.1 >nul");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var sw = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RestorePoint.RunAsync(startInfo, TimeSpan.FromMinutes(5), cts.Token));

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt cancellation, took {sw.Elapsed}.");
    }

    [Fact]
    public async Task RunAsync_parses_SKIPPED_FAILED_and_stderr_fallback_messages()
    {
        var skipped = await RestorePoint.RunAsync(
            ShellStartInfo("printf 'SKIPPED System Restore is disabled\\n'", "echo SKIPPED System Restore is disabled"),
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.False(skipped.Created);
        Assert.Equal("No restore point: System Restore is disabled", skipped.Message);

        var failed = await RestorePoint.RunAsync(
            ShellStartInfo("printf 'FAILED Access denied\\n'", "echo FAILED Access denied"),
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.False(failed.Created);
        Assert.Equal("Could not create a restore point: Access denied", failed.Message);

        var stderrOnly = await RestorePoint.RunAsync(
            ShellStartInfo("printf 'fatal powershell startup error\\n' >&2", "echo fatal powershell startup error 1>&2"),
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.False(stderrOnly.Created);
        Assert.Contains("fatal powershell startup error", stderrOnly.Message);
    }
}
