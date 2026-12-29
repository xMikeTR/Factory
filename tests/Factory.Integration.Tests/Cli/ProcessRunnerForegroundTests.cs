using System.Diagnostics;
using Factory.Harness;
using Xunit;

namespace Factory.Integration.Tests.Cli;

public class ProcessRunnerForegroundTests
{
    private static Task<ProcessResult> RunAsync(string script, Action<string> onLine) =>
        ProcessRunner.RunAsync("bash", ["-c", script], Environment.CurrentDirectory, TimeSpan.FromSeconds(30), onLine: onLine, captureOutput: false);

    [Fact]
    public async Task An_unterminated_line_is_forwarded_in_bounded_pieces()
    {
        if (OperatingSystem.IsWindows()) return;
        var lines = new List<string>();

        var r = await RunAsync("head -c 40000 /dev/zero | tr '\\0' x", l => { lock (lines) lines.Add(l); });

        Assert.True(r.Succeeded);
        lock (lines)
        {
            Assert.True(lines.Count >= 4);
            Assert.All(lines, l => Assert.True(l.Length <= 8192));
            Assert.Equal(40000, lines.Sum(l => l.Length));
        }
    }

    [Fact]
    public async Task Final_output_is_delivered_before_the_run_returns()
    {
        if (OperatingSystem.IsWindows()) return;
        var lines = new List<string>();

        await RunAsync("echo out; echo err >&2; printf last", l => { lock (lines) lines.Add(l); });

        lock (lines) Assert.Equal(["err", "last", "out"], lines.Order().ToArray());
    }

    [Fact]
    public async Task A_pipe_held_open_by_a_grandchild_cannot_hang_shutdown()
    {
        if (OperatingSystem.IsWindows()) return;
        var lines = new List<string>();
        var sw = Stopwatch.StartNew();

        var r = await RunAsync("echo done; sleep 30 & exit 3", l => { lock (lines) lines.Add(l); });

        Assert.Equal(3, r.ExitCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
        lock (lines) Assert.Contains("done", lines);
    }
}
