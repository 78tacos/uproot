using System.Collections.Concurrent;
using System.Diagnostics;
using Uproot.Core;
using Xunit;

namespace Uproot.Core.Tests;

/// <summary>
/// ProcessRunner synchronization: WaitForExitAsync must wait for both stdout and stderr EOF
/// callbacks before reading the StringBuilders, preventing truncated output and concurrent mutation.
/// </summary>
public sealed class ProcessRunnerTests
{
    private static (string FileName, string[] Args) ShellCommand(string unixCommand, string windowsCommand) =>
        OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/c", windowsCommand])
            : ("/bin/sh", ["-c", unixCommand]);

    [Fact]
    public async Task RunAsync_flushes_all_stdout_and_stderr_lines_before_returning()
    {
        const int lineCount = 400;
        var (fileName, args) = ShellCommand(
            unixCommand: $"i=1; while [ $i -le {lineCount} ]; do printf 'OUT-%04d\\n' $i; printf 'ERR-%04d\\n' $i >&2; i=$((i+1)); done",
            windowsCommand: $"for /L %i in (1,1,{lineCount}) do @(echo OUT-%i & echo ERR-%i 1>&2)");

        // Repeat multiple times to exercise the process-exit vs async-reader-flush race window.
        for (var iteration = 0; iteration < 15; iteration++)
        {
            var streamed = new ConcurrentQueue<string>();

            var result = await ProcessRunner.RunAsync(
                fileName,
                args,
                TimeSpan.FromSeconds(15),
                CancellationToken.None,
                line => streamed.Enqueue(line));

            Assert.True(result.Success);

            var outLines = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var errLines = result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal(lineCount, outLines.Length);
            Assert.Equal(lineCount, errLines.Length);
            Assert.Equal(lineCount, streamed.Count);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal("OUT-0001", outLines[0]);
                Assert.Equal($"OUT-{lineCount:D4}", outLines[^1]);
                Assert.Equal("ERR-0001", errLines[0]);
                Assert.Equal($"ERR-{lineCount:D4}", errLines[^1]);
            }
        }
    }

    [Fact]
    public async Task RunAsync_handles_empty_output_and_preserves_exit_code()
    {
        var (fileName, args) = ShellCommand("exit 7", "exit /b 7");

        var result = await ProcessRunner.RunAsync(fileName, args, TimeSpan.FromSeconds(10));

        Assert.Equal(7, result.ExitCode);
        Assert.False(result.Success);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Equal(string.Empty, result.StandardError);
    }

    [Fact]
    public async Task RunAsync_enforces_timeout_and_throws_TimeoutException()
    {
        var (fileName, args) = ShellCommand("sleep 30", "ping -n 31 127.0.0.1 >nul");

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            ProcessRunner.RunAsync(fileName, args, TimeSpan.FromMilliseconds(400)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt timeout, took {sw.Elapsed}.");
    }

    [Fact]
    public async Task RunAsync_propagates_caller_cancellation()
    {
        var (fileName, args) = ShellCommand("sleep 30", "ping -n 31 127.0.0.1 >nul");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessRunner.RunAsync(fileName, args, TimeSpan.FromMinutes(1), cts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected prompt cancellation, took {sw.Elapsed}.");
    }

    [Fact]
    public async Task RunAsync_preserves_output_and_exit_code_when_onOutputLine_throws()
    {
        var (fileName, args) = ShellCommand(
            "printf 'alpha\\nbeta\\ngamma\\n'",
            "echo alpha & echo beta & echo gamma");

        var result = await ProcessRunner.RunAsync(
            fileName,
            args,
            TimeSpan.FromSeconds(10),
            CancellationToken.None,
            _ => throw new InvalidOperationException("progress UI failed"));

        Assert.True(result.Success);
        var lines = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["alpha", "beta", "gamma"], lines);
    }
}
