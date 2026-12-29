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

    /// Only "the shell is not there" earns the Git Bash hint; a bad working directory or access denied keeps its own error.
    /// On Unix a missing working directory is also ENOENT (2), so a directory that is not there rules the hint out.
    public static bool IsShellNotFound(System.ComponentModel.Win32Exception e, string shell, string? workDir = null) =>
        e.NativeErrorCode is 2 or 3 && (string.IsNullOrEmpty(workDir) || Directory.Exists(workDir))
        && (!shell.Contains('/') && !shell.Contains('\\') || !File.Exists(shell));

    /// What the person sees when the shell itself cannot be started (on Windows: Git Bash is not installed or not on the PATH).
    public static string ShellMissingMessage(string shell) =>
        $"the shell '{shell}' could not be started. Factory runs commands through `{shell} -c`. On Windows install Git for Windows (it provides Git Bash) and put its bin folder on the PATH, or set FACTORY_SHELL to the full path of bash.exe";

    public static Task<ProcessResult> ShellAsync(
        string command, string workDir, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default, bool inheritEnvironment = true) =>
        RunAsync(Shell, ["-c", command], workDir, timeout, env, ct, inheritEnvironment);

    public static async Task<ProcessResult> RunAsync(
        string file, IEnumerable<string> args, string workDir, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default, bool inheritEnvironment = true,
        Action<string>? onLine = null, bool captureOutput = true, Action? onExited = null, Action<int>? onStarted = null)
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
        // onExited fires at real process exit, before the bounded output drain: the returned task stays incomplete for up to DrainTimeout longer.
        if (foregroundExit is not null) proc.Exited += (_, _) => { foregroundExit.TrySetResult(); onExited?.Invoke(); };
        void ReadLine(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data is not { } line) return;
            if (captureOutput) { lock (output) output.AppendLine(line); }
            onLine?.Invoke(line);
        }
        if (captureOutput)
        {
            proc.OutputDataReceived += ReadLine;
            proc.ErrorDataReceived += ReadLine;
        }
        ct.ThrowIfCancellationRequested();
        try { proc.Start(); }
        catch (System.ComponentModel.Win32Exception e) when (file == Shell && IsShellNotFound(e, file, workDir))
        {
            throw new InvalidOperationException(ShellMissingMessage(file), e);
        }
        onStarted?.Invoke(proc.Id);
        Task[] pumps = [];
        if (captureOutput)
        {
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        else
        {
            // Bounded chunks: a line with no terminator is flushed at MaxForwardedLine instead of buffering without limit.
            pumps = [PumpAsync(proc.StandardOutput, onLine), PumpAsync(proc.StandardError, onLine)];
        }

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
            // VSTHRD003 is about a JoinableTaskFactory (UI thread) deadlock, and a console process has none; the task is this method's own TaskCompletionSource.
#pragma warning disable VSTHRD003
            else await foregroundExit.Task;
#pragma warning restore VSTHRD003
            if (foregroundExit is not null) await DrainAsync(pumps);
            if (!timedOut) throw;
        }
        if (foregroundExit is not null) await DrainAsync(pumps);

        string text;
        lock (output) text = output.ToString();
        return new ProcessResult(timedOut ? 124 : proc.ExitCode, text, sw.Elapsed, timedOut);
    }

    /// Longest piece forwarded as one line when the child writes no newline.
    internal const int MaxForwardedLine = 8192;

    /// How long the final output may take to drain after the child exits; an inherited pipe held open must not hang shutdown.
    internal static TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(3);

    private static async Task DrainAsync(Task[] pumps)
    {
        try { await Task.WhenAll(pumps).WaitAsync(DrainTimeout); }
        catch { /* timed out, or the pipe broke: what arrived is what is kept */ }
    }

    private static async Task PumpAsync(StreamReader reader, Action<string>? onLine)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        bool pendingCr = false;
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = buffer[i];
                    if (pendingCr) { pendingCr = false; if (c == '\n') continue; }
                    if (c == '\n' || c == '\r')
                    {
                        pendingCr = c == '\r';
                        onLine?.Invoke(line.ToString());
                        line.Clear();
                        continue;
                    }
                    line.Append(c);
                    if (line.Length >= MaxForwardedLine) { onLine?.Invoke(line.ToString()); line.Clear(); }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* closed under us */ }
        if (line.Length > 0) onLine?.Invoke(line.ToString());
    }
}
