using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Factory.Harness;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

/// The built `factory-s2 run` as a real child process, to prove what in-process tests cannot: that a separate `factory-s2 stop`, SIGTERM, SIGHUP on a
/// closed terminal and a kill -9 each leave the run's end recorded. The model is a local stub that accepts a request and never answers; the child's
/// environment is built from nothing (no provider, no key from this machine). Skipped where there is no such signal (Windows).
public class RunProcessTests
{
    private const string RunId = "proc-1";

    /// Accepts connections on localhost and reads the request, but never writes a byte back: a model that is thinking forever.
    private sealed class StubModel : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _clients = [];
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public StubModel()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var client = await _listener.AcceptTcpClientAsync();
                        lock (_clients) _clients.Add(client);
                        _ = Task.Run(async () =>
                        {
                            var buffer = new byte[8192];
                            try
                            {
                                var text = new StringBuilder();
                                while (!text.ToString().Contains("\r\n\r\n")) { var n = await client.GetStream().ReadAsync(buffer); if (n == 0) return; text.Append(Encoding.ASCII.GetString(buffer, 0, n)); }
                                Interlocked.Increment(ref _requests);
                                while (await client.GetStream().ReadAsync(buffer) > 0) { }   // read on, answer nothing
                            }
                            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { }
                        });
                    }
                }
                catch (Exception e) when (e is ObjectDisposedException or SocketException or InvalidOperationException) { }
            });
        }

        public void Dispose()
        {
            _listener.Stop();
            lock (_clients) foreach (var c in _clients) c.Dispose();
        }
    }

    private sealed class Sandbox : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("proc-").FullName;
        public string Repo => Path.Combine(Root, "repo");
        public string Home => Path.Combine(Root, "home");
        public string StateDir => Path.Combine(Repo, ".factory");
        public string RunDir => Path.Combine(StateDir, "runs", RunId);
        public StubModel Model { get; } = new();
        private readonly List<int> _started = [];

        public Sandbox()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Repo);
            File.WriteAllText(Path.Combine(Repo, "README.md"), "base\n");
            File.WriteAllText(Path.Combine(Repo, ".gitignore"), ".factory/\n");
            Git("init", "-q", "-b", "main");
            Git("config", "user.name", "factory-test");
            Git("config", "user.email", "factory-test@localhost");
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");
        }

        private void Git(params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = Repo, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        /// A scrubbed environment: only what the programs need to start, a throwaway HOME, and a model that is the local stub with a dummy key.
        public void Scrub(ProcessStartInfo psi)
        {
            psi.Environment.Clear();
            psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
            psi.Environment["HOME"] = Home;
            psi.Environment["DOTNET_CLI_HOME"] = Home;
            psi.Environment["DOTNET_NOLOGO"] = "1";
            psi.Environment["FACTORY_PROVIDER"] = "openai";
            psi.Environment["FACTORY_GATEWAY_URL"] = $"http://127.0.0.1:{Model.Port}/v1";
            psi.Environment["FACTORY_GATEWAY_KEY"] = "dummy-key-for-a-local-stub";
            psi.Environment["FACTORY_GATEWAY_TIMEOUT_SEC"] = "600";
            psi.Environment["FACTORY_TOOL_POLICY"] = "allowlist";
            psi.Environment["FACTORY_SANDBOX"] = "local";
            psi.Environment["FACTORY_REVIEWER_SAME_FAMILY"] = "allow";
        }

        public static string Cli => Path.Combine(AppContext.BaseDirectory, "factory-s2.dll");
        public static string Dotnet => Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet" ? p : "dotnet";
        public static string Handover => Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover");

        public string[] RunArgs => [Cli, "run", "--repo", Repo, "--handover", Handover, "--run-id", RunId];

        public ChildProcess Start(params string[] args)
        {
            var psi = new ProcessStartInfo(Dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Repo };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Scrub(psi);
            var child = new ChildProcess(Process.Start(psi)!);
            _started.Add(child.Pid);
            return child;
        }

        /// Waits until the run is really waiting on the model: the stub got a request and the run holds its lock.
        public async Task WaitUntilWaitingOnModelAsync(Func<bool> exited)
        {
            var w = Stopwatch.StartNew();
            while (w.Elapsed < TimeSpan.FromSeconds(120))
            {
                if (Model.Requests > 0 && Factory.S2.Git.RunLiveness.IsAlive(RunDir) && File.Exists(Path.Combine(RunDir, "process.json"))) return;
                Assert.False(exited(), "the run exited before it reached the model");
                await Task.Delay(100);
            }
            Assert.Fail("the run never reached the model");
        }

        public async Task<(int Code, string Out, string Err)> RunToEndAsync(params string[] args)
        {
            var c = Start(args);
            Assert.True(await c.WaitAsync(TimeSpan.FromSeconds(120)), "the command did not finish");
            return (c.ExitCode, c.Out, c.Err);
        }

        public List<LedgerEvent> Ledger()
        {
            var rows = new List<LedgerEvent>();
            var file = Path.Combine(StateDir, "ledger.jsonl");
            new JsonlLedger(file).ReadAsync(RunId).ToBlockingEnumerable().ToList().ForEach(rows.Add);
            return rows;
        }

        public string ResultStatus() => JsonDocument.Parse(File.ReadAllText(Path.Combine(RunDir, "result.json"))).RootElement.GetProperty("status").GetString()!;

        public void Dispose()
        {
            foreach (var pid in _started) { try { var p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(true); } catch (Exception e) when (e is ArgumentException or InvalidOperationException) { } }
            Model.Dispose();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private sealed class ChildProcess
    {
        private readonly Process _p;
        private readonly StringBuilder _out = new(), _err = new();
        private readonly Task _drain;
        public int Pid => _p.Id;
        public ChildProcess(Process p)
        {
            _p = p;
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_out) _out.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_err) _err.AppendLine(e.Data); };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            _drain = Task.CompletedTask;
        }
        public bool HasExited => _p.HasExited;
        public int ExitCode => _p.ExitCode;
        public string Out { get { lock (_out) return _out.ToString(); } }
        public string Err { get { lock (_err) return _err.ToString(); } }
        public async Task<bool> WaitAsync(TimeSpan t)
        {
            using var cts = new CancellationTokenSource(t);
            try { await _p.WaitForExitAsync(cts.Token); _p.WaitForExit(); return true; } catch (OperationCanceledException) { return false; }
        }
    }

    private static void Signal(int pid, string signal)
    {
        using var p = Process.Start(new ProcessStartInfo("kill", ["-s", signal, pid.ToString()]) { UseShellExecute = false })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private static void AssertRecordedCancelled(Sandbox s, string reasonContains)
    {
        var rows = s.Ledger().Where(r => r.RunId == RunId).ToList();
        var ends = rows.Where(RunExplainer.IsEnd).ToList();
        Assert.NotEmpty(ends);
        Assert.Equal("cancelled", ends[^1].Outcome);
        Assert.DoesNotContain(ends, e => e.Outcome is "failed" or "error" or "no_result");
        Assert.Equal("cancelled", s.ResultStatus());
        var reason = JsonDocument.Parse(File.ReadAllText(Path.Combine(s.RunDir, "result.json"))).RootElement.GetProperty("reason").GetString();
        Assert.Contains(reasonContains, reason);
    }

    // ---- a) a separate `factory-s2 stop`

    [Fact]
    public async Task A_separate_stop_process_cancels_the_running_run_which_exits_and_records_cancelled()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = new Sandbox();
        var run = s.Start(s.RunArgs);
        await s.WaitUntilWaitingOnModelAsync(() => run.HasExited);

        var stop = await s.RunToEndAsync(Sandbox.Cli, "stop", RunId, "--repo", s.Repo);

        Assert.Equal(0, stop.Code);
        Assert.StartsWith("Asked run proc-1 to cancel", stop.Out.Trim());
        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(60)), "the run did not exit after the stop\n" + run.Out + run.Err);
        Assert.Equal(1, run.ExitCode);
        AssertRecordedCancelled(s, "factory-s2 stop");
    }

    // ---- b) SIGTERM

    [Fact]
    public async Task Sigterm_ends_the_running_run_cancelled()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = new Sandbox();
        var run = s.Start(s.RunArgs);
        await s.WaitUntilWaitingOnModelAsync(() => run.HasExited);

        Signal(run.Pid, "TERM");

        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(60)), "the run did not exit after SIGTERM\n" + run.Out + run.Err);
        Assert.Equal(1, run.ExitCode);
        AssertRecordedCancelled(s, "SIGTERM");
    }

    // ---- c) SIGHUP with the terminal really gone

    /// Runs the command under a pseudo-terminal and closes the terminal's master side on request: the kernel then hangs up the run (SIGHUP) and every
    /// write to the terminal fails. The helper prints `CHILD_PID n` first and `CHILD_EXIT n` last.
    private const string PtyHelper = """
        import os, pty, select, sys, threading, time
        pid, fd = pty.fork()
        if pid == 0:
            os.execvp(sys.argv[1], sys.argv[1:])
        print("CHILD_PID", pid, flush=True)
        closed = threading.Event()
        def drain():
            while not closed.is_set():
                try:
                    if select.select([fd], [], [], 0.1)[0] and not os.read(fd, 4096): return
                except OSError: return
        reader = threading.Thread(target=drain, daemon=True)
        reader.start()
        sys.stdin.readline()
        closed.set()
        reader.join()          # a read still blocked on the master would keep the terminal open
        os.close(fd)
        deadline = time.time() + 60
        while time.time() < deadline:
            done, status = os.waitpid(pid, os.WNOHANG)
            if done:
                print("CHILD_EXIT", os.waitstatus_to_exitcode(status), flush=True)
                sys.exit(0)
            time.sleep(0.1)
        print("CHILD_EXIT timeout", flush=True)
        """;

    [Fact]
    public async Task Sighup_from_a_closed_terminal_ends_the_running_run_cancelled_even_though_the_terminal_cannot_be_written_to()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = new Sandbox();
        var psi = new ProcessStartInfo("python3") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = s.Repo };
        foreach (var a in (string[])["-I", "-c", PtyHelper, Sandbox.Dotnet, .. s.RunArgs]) psi.ArgumentList.Add(a);
        s.Scrub(psi);
        using var helper = Process.Start(psi)!;
        var lines = new List<string>();
        helper.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (lines) lines.Add(e.Data); };
        helper.BeginOutputReadLine();
        var errors = new StringBuilder();
        helper.ErrorDataReceived += (_, e) => { if (e.Data is not null) errors.AppendLine(e.Data); };
        helper.BeginErrorReadLine();
        try
        {
            await s.WaitUntilWaitingOnModelAsync(() => helper.HasExited);
            await helper.StandardInput.WriteLineAsync("close");                       // the terminal goes away
            await helper.StandardInput.FlushAsync();
            Assert.True(await Task.Run(() => helper.WaitForExit(TimeSpan.FromSeconds(90))), "the helper never finished\n" + errors);
        }
        finally { if (!helper.HasExited) helper.Kill(true); }

        string[] seen; lock (lines) seen = [.. lines];
        Assert.Contains(seen, l => l.StartsWith("CHILD_EXIT"));
        Assert.Equal("CHILD_EXIT 1", seen.First(l => l.StartsWith("CHILD_EXIT")));                // a clean cancelled exit, not a crash (a crash is a negative code)
        AssertRecordedCancelled(s, "terminal was closed");
    }

    // ---- d) kill -9, then stop

    [Fact]
    public async Task After_a_kill_9_stop_says_the_run_is_not_running_any_more_records_it_cancelled_and_explain_no_longer_says_in_progress()
    {
        if (OperatingSystem.IsWindows()) return;
        using var s = new Sandbox();
        var run = s.Start(s.RunArgs);
        await s.WaitUntilWaitingOnModelAsync(() => run.HasExited);
        var before = await s.RunToEndAsync(Sandbox.Cli, "explain", RunId, "--repo", s.Repo);

        Signal(run.Pid, "KILL");
        Assert.True(await run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.DoesNotContain(s.Ledger(), r => r.RunId == RunId && RunExplainer.IsEnd(r));          // nothing was recorded: it died

        var stop = await s.RunToEndAsync(Sandbox.Cli, "stop", RunId, "--repo", s.Repo);
        var after = await s.RunToEndAsync(Sandbox.Cli, "explain", RunId, "--repo", s.Repo);

        Assert.Equal(0, stop.Code);
        Assert.Equal("Run proc-1 is not running any more. Recorded it as cancelled.", stop.Out.Trim());
        Assert.Equal("cancelled", s.ResultStatus());
        Assert.Equal("cancelled", s.Ledger().Where(r => r.RunId == RunId && RunExplainer.IsEnd(r)).Last().Outcome);
        Assert.Contains("not ended yet", before.Out, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not ended yet", after.Out, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cancelled", after.Out, StringComparison.OrdinalIgnoreCase);
    }
}
