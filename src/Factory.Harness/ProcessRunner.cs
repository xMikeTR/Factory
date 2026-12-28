using System.Diagnostics;
using System.Text;

namespace Factory.Harness;

public sealed record ProcessResult(int ExitCode, string Output, TimeSpan Duration, bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;

    /// Last `max` characters: enough for a failing assertion, small enough for a prompt or ledger row.
    public string Tail(int max = 4000) => Output.Length <= max ? Output : "…" + Output[^max..];
}

/// Runs shell commands (verify blocks, tests, git, gh). One place for timeouts and process-tree kill.
public static class ProcessRunner
{
    /// Shell used for verify and test commands. On Windows dev machines point this at Git Bash.
    public static string Shell { get; set; } = Environment.GetEnvironmentVariable("FACTORY_SHELL") ?? "bash";

    public static Task<ProcessResult> ShellAsync(
        string command, string workDir, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default, bool inheritEnvironment = true) =>
        RunAsync(Shell, ["-c", command], workDir, timeout, env, ct, inheritEnvironment);

    public static async Task<ProcessResult> RunAsync(
        string file, IEnumerable<string> args, string workDir, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default, bool inheritEnvironment = true,
        Action<string>? onLine = null, bool captureOutput = true)
    {
        var (startFile, startArgs) = ExecutableLookup.ForProcess(file, args);
        var psi = new ProcessStartInfo(startFile)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in startArgs) psi.ArgumentList.Add(a);
        if (!inheritEnvironment) psi.Environment.Clear();
        if (env is not null)
            foreach (var (k, v) in env) psi.Environment[k] = v;

        var output = new StringBuilder();
        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = !captureOutput };
        // A foreground app can leave inherited pipes open after it exits. Follow the process lifetime even in that case.
        var foregroundExit = captureOutput ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (foregroundExit is not null) proc.Exited += (_, _) => foregroundExit.TrySetResult();
        void ReadLine(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data is not { } line) return;
            if (captureOutput) { lock (output) output.AppendLine(line); }
            onLine?.Invoke(line);
        }
        proc.OutputDataReceived += ReadLine;
        proc.ErrorDataReceived += ReadLine;
        ct.ThrowIfCancellationRequested();
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            if (foregroundExit is null) await proc.WaitForExitAsync(timeoutCts.Token);
            else await foregroundExit.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (foregroundExit is null) await proc.WaitForExitAsync(CancellationToken.None);
            else await foregroundExit.Task;
            if (!timedOut) throw;
        }

        string text;
        lock (output) text = output.ToString();
        return new ProcessResult(timedOut ? 124 : proc.ExitCode, text, sw.Elapsed, timedOut);
    }
}
