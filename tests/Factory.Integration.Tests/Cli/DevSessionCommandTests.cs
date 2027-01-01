using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2.Git;
using Xunit;

namespace Factory.Integration.Tests.Cli;

public sealed class DevSessionCommandTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    private static readonly string FactoryDll = Path.Combine(AppContext.BaseDirectory, "factory-s2.dll");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"factory-dev-test-{Guid.NewGuid():N}");
    private string Repo => Path.Combine(_root, "repo");

    public async Task InitializeAsync()
    {
        await GitWorkspace.EnsureRepoAsync(Repo, "main", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(Repo, "server.cjs"), """
            const http = require("node:http");
            http.createServer((req, res) => {
              if (req.url === "/health") {
                res.end("ready");
              } else {
                res.writeHead(302, { location: "/health" }).end();
              }
            }).listen(Number(process.env.PORT), process.env.HOST);
            """);
        await GitAsync("add", "server.cjs");
        await GitAsync("-c", "user.name=Factory Tests", "-c", "user.email=tests@localhost.invalid", "commit", "-m", "Development test app");
    }

    [Fact]
    public async Task Local_cli_reaches_ready_reports_state_stops_and_keeps_edits()
    {
        if (ExecutableLookup.FindOnProcessPath("node") is null || ExecutableLookup.FindOnProcessPath("bash") is null) return;
        var port = TestPorts.Next();
        await ExerciseAsync("local", port, async snapshot =>
        {
            var url = Assert.IsType<string>(snapshot.GetProperty("url").GetString());
            Assert.Equal($"http://127.0.0.1:{port}/", url);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            Assert.Equal("ready", await http.GetStringAsync(new Uri(new Uri(url), "health")));
        });

        using var socket = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<SocketException>(() => socket.ConnectAsync(IPAddress.Loopback, port, timeout.Token).AsTask());
    }

    [Fact]
    public async Task Local_live_check_tracks_edits_and_missing_inputs_in_an_isolated_snapshot()
    {
        if (ExecutableLookup.FindOnProcessPath("node") is null || ExecutableLookup.FindOnProcessPath("bash") is null) return;
        var profile = Path.Combine(_root, "check.json");
        var profileBytes = System.Text.Encoding.UTF8.GetBytes("""
            {"name":"Server syntax","command":"touch check-marker && node --check server.cjs",
             "inputs":["server.cjs"],"timeoutSeconds":5,
             "modelRevision":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}
            """);
        await File.WriteAllBytesAsync(profile, profileBytes);

        await ExerciseAsync("local", TestPorts.Next(), async ready =>
        {
            var id = ready.GetProperty("sessionId").GetString()!;
            var worktree = ready.GetProperty("worktree").GetString()!;
            var server = Path.Combine(worktree, "server.cjs");
            var source = await File.ReadAllTextAsync(server);
            var first = await WaitForValidationAsync(id, "passed");
            Assert.False(first.TryGetProperty("modelInput", out _));
            Assert.Equal(new string('a', 64), first.GetProperty("modelRevision").GetString());
            Assert.Equal(JsonValueKind.Null, first.GetProperty("message").ValueKind);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(profileBytes)).ToLowerInvariant(),
                first.GetProperty("harnessHash").GetString());
            Assert.False(File.Exists(Path.Combine(worktree, "check-marker")));

            await File.WriteAllTextAsync(profile, "editing the frozen profile has no effect");
            await File.WriteAllTextAsync(server, "const = ;");
            var failed = await WaitForValidationAsync(id, "failed");
            Assert.NotEqual(first.GetProperty("inputHash").GetString(), failed.GetProperty("inputHash").GetString());
            Assert.Equal("The check exited with a nonzero code.", failed.GetProperty("message").GetString());

            File.Delete(server);
            var missing = await WaitForValidationAsync(id, "could_not_run");
            Assert.Equal(JsonValueKind.Null, missing.GetProperty("inputHash").ValueKind);
            Assert.Equal(new string('a', 64), missing.GetProperty("modelRevision").GetString());
            Assert.True(missing.GetProperty("revision").GetInt64() > failed.GetProperty("revision").GetInt64());

            await File.WriteAllTextAsync(server, source);
            var recovered = await WaitForValidationAsync(id, "passed");
            Assert.Equal(first.GetProperty("inputHash").GetString(), recovered.GetProperty("inputHash").GetString());
            Assert.True(recovered.GetProperty("revision").GetInt64() > missing.GetProperty("revision").GetInt64());
            Assert.False(File.Exists(Path.Combine(worktree, "check-marker")));
        }, profile);
    }

    [Fact]
    public void A_monitor_that_was_cancelled_or_ended_while_the_session_runs_is_a_failure()
    {
        using var session = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        other.Cancel();
        Assert.NotNull(Factory.S2.DevSessionCommand.MonitorFailure(Task.FromCanceled(other.Token), session.Token));
        Assert.NotNull(Factory.S2.DevSessionCommand.MonitorFailure(Task.FromException(new IOException("x")), session.Token));
        Assert.NotNull(Factory.S2.DevSessionCommand.MonitorFailure(Task.CompletedTask, session.Token));
        Assert.Null(Factory.S2.DevSessionCommand.MonitorFailure(new TaskCompletionSource().Task, session.Token));
        session.Cancel();
        Assert.Null(Factory.S2.DevSessionCommand.MonitorFailure(Task.FromCanceled(session.Token), session.Token));
    }

    [Fact]
    public async Task Settling_a_cancelled_monitor_does_not_throw()
    {
        using var other = new CancellationTokenSource();
        await other.CancelAsync();
        await Factory.S2.DevSessionCommand.SettleMonitorAsync(Task.FromCanceled(other.Token));
        await Factory.S2.DevSessionCommand.SettleMonitorAsync(Task.FromException(new IOException("x")));
        await Factory.S2.DevSessionCommand.SettleMonitorAsync(null);
    }

    [Fact]
    public async Task A_monitor_failure_never_leaves_an_old_pass_looking_current()
    {
        if (ExecutableLookup.FindOnProcessPath("node") is null || ExecutableLookup.FindOnProcessPath("bash") is null) return;
        var profile = Path.Combine(_root, "check.json");
        await File.WriteAllTextAsync(profile, """{"name":"Server syntax","command":"node --check server.cjs","inputs":["server.cjs"]}""");

        await ExerciseAsync("local", TestPorts.Next(), async ready =>
        {
            var id = ready.GetProperty("sessionId").GetString()!;
            var server = Path.Combine(ready.GetProperty("worktree").GetString()!, "server.cjs");
            var passed = await WaitForValidationAsync(id, "passed");
            // A directory where the snapshot's temporary file goes makes the monitor's next publish fault.
            var blocker = Path.Combine(_root, "state", "development", "sessions", id, "status.json.tmp");
            Directory.CreateDirectory(blocker);
            await File.AppendAllTextAsync(server, "\n// edited\n");
            await Task.Delay(1500);
            Directory.Delete(blocker);

            var stopped = await WaitForValidationAsync(id, "could_not_run");
            Assert.True(stopped.GetProperty("revision").GetInt64() > passed.GetProperty("revision").GetInt64());
            Assert.Contains("stopped unexpectedly", stopped.GetProperty("message").GetString());
        }, profile);
    }

    [Fact]
    public async Task Local_live_check_reports_the_sampled_model_digest_and_configured_exit_messages()
    {
        if (ExecutableLookup.FindOnProcessPath("node") is null || ExecutableLookup.FindOnProcessPath("bash") is null) return;
        const string modelName = "workspace.dsl";
        byte[] firstModel = [0xef, 0xbb, 0xbf, .. "workspace {}\r\n"u8];
        await File.WriteAllBytesAsync(Path.Combine(Repo, modelName), firstModel);
        await GitAsync("add", modelName);
        await GitAsync("-c", "user.name=Factory Tests", "-c", "user.email=tests@localhost.invalid", "commit", "-m", "Development test model");
        var profile = Path.Combine(_root, "check.json");
        await File.WriteAllTextAsync(profile, """
            {"name":"Booking design","command":"echo child-output; grep -q rejected workspace.dsl && exit 7; node --check server.cjs",
             "inputs":["server.cjs","workspace.dsl"],"modelInput":"workspace.dsl",
             "exitMessages":{"0":"Booking design matches","7":"Booking design differs"}}
            """);

        await ExerciseAsync("local", TestPorts.Next(), async ready =>
        {
            var id = ready.GetProperty("sessionId").GetString()!;
            var worktree = ready.GetProperty("worktree").GetString()!;
            var model = Path.Combine(worktree, modelName);
            var server = Path.Combine(worktree, "server.cjs");
            var source = await File.ReadAllTextAsync(server);
            var first = await WaitForValidationAsync(id, "passed");
            Assert.Equal(modelName, first.GetProperty("modelInput").GetString());
            Assert.Equal(ModelHash(firstModel), first.GetProperty("modelRevision").GetString());
            Assert.Equal("Booking design matches", first.GetProperty("message").GetString());

            await File.WriteAllTextAsync(profile, "{}");
            await File.WriteAllTextAsync(server, "const = ;");
            var badSource = await WaitForValidationAsync(id, "failed");
            Assert.Equal(1, badSource.GetProperty("exitCode").GetInt32());
            Assert.Equal("The check exited with a nonzero code.", badSource.GetProperty("message").GetString());
            Assert.Equal(ModelHash(firstModel), badSource.GetProperty("modelRevision").GetString());

            File.Delete(model);
            var missing = await WaitForValidationAsync(id, "could_not_run");
            Assert.Equal(modelName, missing.GetProperty("modelInput").GetString());
            Assert.Equal(JsonValueKind.Null, missing.GetProperty("modelRevision").ValueKind);

            byte[] rejectedModel = "workspace rejected {}\n"u8.ToArray();
            await File.WriteAllTextAsync(server, source);
            await File.WriteAllBytesAsync(model, rejectedModel);
            var rejected = await WaitForValidationAsync(id, "failed");
            Assert.Equal(7, rejected.GetProperty("exitCode").GetInt32());
            Assert.Equal(ModelHash(rejectedModel), rejected.GetProperty("modelRevision").GetString());
            Assert.Equal("Booking design differs", rejected.GetProperty("message").GetString());

            await File.WriteAllBytesAsync(model, firstModel);
            var recovered = await WaitForValidationAsync(id, "passed");
            Assert.Equal(ModelHash(firstModel), recovered.GetProperty("modelRevision").GetString());
            Assert.Equal(first.GetProperty("inputHash").GetString(), recovered.GetProperty("inputHash").GetString());
            Assert.True(recovered.GetProperty("revision").GetInt64() > rejected.GetProperty("revision").GetInt64());
        }, profile);

        static string ModelHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    [Theory]
    [InlineData(""" "modelInput":"other.dsl" """)]
    [InlineData(""" "modelInput":"Server.cjs" """)]
    [InlineData(""" "modelInput":" server.cjs" """)]
    [InlineData(""" "modelInput":null """)]
    [InlineData(""" "modelInput":"server.cjs","modelRevision":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" """)]
    [InlineData(""" "exitMessages":["message"] """)]
    [InlineData(""" "exitMessages":{"01":"message"} """)]
    [InlineData(""" "exitMessages":{"256":"message"} """)]
    [InlineData(""" "exitMessages":{"1":"uses\nnewline"} """)]
    [InlineData(""" "exitMessages":{"1":"   "} """)]
    [InlineData(""" "exitMessages":{"1":123} """)]
    [InlineData(""" "exitMessages":{"1":"one","1":"two"} """)]
    public async Task Check_profile_rejects_invalid_model_input_and_exit_messages(string setting)
    {
        var profile = Path.Combine(_root, "check.json");
        await File.WriteAllTextAsync(profile, $$"""
            {"name":"Check","command":"exit 0","inputs":["server.cjs"],{{setting}}}
            """);
        var result = await FactoryAsync("local", "dev-session", "--command", "echo APP_STARTED",
            "--port", $"{TestPorts.Next()}", "--check-profile", profile);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("local", "../server.cjs")]
    [InlineData("local", ".git/config")]
    [InlineData("docker", "server.cjs")]
    public async Task Check_profile_rejects_unsafe_paths_and_docker(string mode, string input)
    {
        var profile = Path.Combine(_root, "check.json");
        await File.WriteAllTextAsync(profile, JsonSerializer.Serialize(new { name = "Check", command = "exit 0", inputs = new[] { input } }));
        var result = await FactoryAsync(mode, "dev-session", "--command", "echo APP_STARTED",
            "--port", $"{TestPorts.Next()}", "--check-profile", profile);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
    }

    private async Task<JsonElement> WaitForValidationAsync(string id, string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var result = await FactoryAsync("local", "dev-session-status", "--session", id, "--json");
            Assert.True(result.ExitCode == 0, result.Error);
            var status = Parse(result.Output);
            Assert.Equal("ready", status.GetProperty("status").GetString());
            var validation = status.GetProperty("validation");
            if (validation.GetProperty("status").GetString() == expected) return validation;
            await Task.Delay(150, deadline.Token);
        }
    }

    [Fact]
    public async Task DockerSandbox_dev_session_checks_readiness_offline_and_removes_container()
    {
        if (Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") != "1") return;
        string? container = null;
        await ExerciseAsync("docker", TestPorts.Next(), async snapshot =>
        {
            Assert.Equal(JsonValueKind.Null, snapshot.GetProperty("url").ValueKind);
            var id = snapshot.GetProperty("sessionId").GetString()!;
            var list = await EngineAsync("ps", "--filter", $"name=s2-dev-{id[..20]}-", "--format", "{{.Names}}");
            container = Assert.Single(list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var network = await EngineAsync("inspect", "--format", "{{.HostConfig.NetworkMode}}", container);
            Assert.Equal("none", network.Output.Trim());
        });

        var containers = await EngineAsync("ps", "-a", "--filter", $"name={container}", "--format", "{{.Names}}");
        Assert.DoesNotContain(container!, containers.Output);
    }

    [Fact]
    public async Task Local_preflight_rejects_an_occupied_port_without_launching_an_app()
    {
        var port = TestPorts.Next();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            var result = await FactoryAsync("local", "dev-session", "--command", "echo APP_STARTED", "--port", $"{port}");
            Assert.Equal(1, result.ExitCode);
            Assert.DoesNotContain("APP_STARTED", result.Error);
            Assert.Contains("already in use or unavailable", result.Error);
            var state = Parse(result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
            Assert.Equal("failed", state.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, state.GetProperty("worktree").ValueKind);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Status_refuses_a_path_in_place_of_a_session_id()
    {
        var result = await FactoryAsync("local", "dev-session-status", "--session", "../elsewhere", "--json");
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("32-character ID", result.Error);
    }

    [Fact]
    public async Task Early_exit_is_reported_as_failed_without_publishing_a_url()
    {
        if (ExecutableLookup.FindOnProcessPath("bash") is null) return;
        var result = await FactoryAsync("local", "dev-session", "--command", "exit 7", "--port", $"{TestPorts.Next()}");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("exited before readiness (exit 7)", result.Error);
        var states = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToArray();
        Assert.DoesNotContain(states, state => state.GetProperty("status").GetString() == "ready");
        Assert.Equal("failed", states[^1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_background_server_left_by_an_exited_command_never_reaches_ready_and_is_gone_after_the_session()
    {
        if (ExecutableLookup.FindOnProcessPath("node") is null || ExecutableLookup.FindOnProcessPath("bash") is null ||
            ExecutableLookup.FindOnProcessPath("setsid") is null) return;
        var port = TestPorts.Next();
        // The background app answers /health, keeps the output pipes open and never exits by itself; the launched command is gone.
        const string app = "node -e 'require(\"./server.cjs\")' & exit 0";
        var result = await FactoryAsync("local", "dev-session", "--command", app, "--port", $"{port}", "--ready-path", "/health");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("exited before readiness", result.Error);
        Assert.DoesNotContain(result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Parse),
            state => state.GetProperty("status").GetString() == "ready");
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var socket = new TcpClient();
            try { await socket.ConnectAsync(IPAddress.Loopback, port); }
            catch (SocketException) { return; }
            await Task.Delay(250);
        }
        Assert.Fail("The background server was still serving after the session ended.");
    }

    [Fact]
    public async Task A_launch_failure_is_reported_at_once_not_after_the_readiness_timeout()
    {
        _env["FACTORY_SHELL"] = Path.Combine(_root, "no-such-shell");
        var sw = Stopwatch.StartNew();
        var result = await FactoryAsync("local", "dev-session", "--command", "echo hi", "--port", $"{TestPorts.Next()}", "--ready-timeout", "60");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(40), $"took {sw.Elapsed}");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("no-such-shell", result.Error);
        Assert.DoesNotContain("did not succeed within", result.Error);
    }

    [Fact]
    public void A_port_taken_before_launch_fails_with_a_clear_message()
    {
        var port = TestPorts.Next();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            var e = Assert.Throws<InvalidOperationException>(() => Factory.S2.DevSessionCommand.EnsurePortFree(port));
            Assert.Contains($"port {port} is in use by another process", e.Message);
        }
        finally { listener.Stop(); }
        // A free port passes. A fresh one, not the port just released: on a busy machine another process can take that one first.
        Factory.S2.DevSessionCommand.EnsurePortFree(TestPorts.Next());
    }

    [Fact]
    public async Task Redirects_do_not_make_a_local_app_ready()
    {
        if (ExecutableLookup.FindOnProcessPath("node") is null || ExecutableLookup.FindOnProcessPath("bash") is null) return;
        const string app = "exec node -e 'setTimeout(() => process.exit(0), 2000); require(\"./server.cjs\")'";
        var result = await FactoryAsync("local", "dev-session", "--command", app, "--port", $"{TestPorts.Next()}");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("exited before readiness (exit 0)", result.Error);
        Assert.DoesNotContain(result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Parse),
            state => state.GetProperty("status").GetString() == "ready");
    }

    private async Task ExerciseAsync(string mode, int port, Func<JsonElement, Task> checkReady, string? profile = null)
    {
        string[] profileArgs = profile is null ? [] : ["--check-profile", profile];
        using var factory = StartFactory(mode, "dev-session", ["--command", "exec node server.cjs",
            "--port", $"{port}", "--ready-path", "/health", "--base", "main", .. profileArgs]);
        var errors = factory.StandardError.ReadToEndAsync();
        string? id = null;
        try
        {
            JsonElement ready = default;
            using var deadline = new CancellationTokenSource(Limit);
            while (await factory.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                var state = Parse(line);
                id = state.GetProperty("sessionId").GetString();
                if (state.GetProperty("status").GetString() != "ready") continue;
                ready = state;
                break;
            }

            Assert.True(ready.ValueKind != JsonValueKind.Undefined, factory.HasExited ? await errors : "No ready event.");
            var status = await FactoryAsync(mode, "dev-session-status", "--session", id!, "--json");
            Assert.True(status.ExitCode == 0, status.Error);
            Assert.Equal("ready", Parse(status.Output).GetProperty("status").GetString());
            Assert.Equal(1, ready.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(mode, ready.GetProperty("sandbox").GetString());
            Assert.Equal((await GitAsync("rev-parse", "HEAD")).Trim(), ready.GetProperty("commit").GetString());
            var worktree = ready.GetProperty("worktree").GetString()!;
            Assert.NotEqual(Repo, worktree);
            var edited = Path.Combine(worktree, "session-edit.txt");
            await File.WriteAllTextAsync(edited, "an edit to keep");
            await checkReady(ready);

            var stop = await FactoryAsync(mode, "dev-session-stop", "--session", id!);
            Assert.True(stop.ExitCode == 0, stop.Error);
            await factory.WaitForExitAsync(deadline.Token);
            Assert.True(factory.ExitCode == 0, await errors);
            Assert.Equal("an edit to keep", await File.ReadAllTextAsync(edited));
            Assert.False(File.Exists(Path.Combine(Repo, "session-edit.txt")));

            var stopped = await FactoryAsync(mode, "dev-session-status", "--session", id!, "--json");
            var terminal = Parse(stopped.Output);
            Assert.Equal("stopped", terminal.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, terminal.GetProperty("url").ValueKind);
            if (profile is not null) Assert.Equal("stale", terminal.GetProperty("validation").GetProperty("status").GetString());
        }
        finally
        {
            if (!factory.HasExited && id is not null)
                await FactoryAsync(mode, "dev-session-stop", "--session", id);
            if (!factory.HasExited)
            {
                try { await factory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException) { factory.Kill(entireProcessTree: true); }
            }
        }
    }

    private readonly Dictionary<string, string> _env = [];

    private Process StartFactory(string mode, string command, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet", [FactoryDll, command, "--repo", Repo, .. args])
        {
            WorkingDirectory = _root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["FACTORY_SANDBOX"] = mode;
        foreach (var (k, v) in _env) start.Environment[k] = v;
        start.Environment["FACTORY_CONFIG"] = Path.Combine(_root, "missing-config.json");
        start.Environment["FACTORY_STATE_DIR"] = Path.Combine(_root, "state");
        start.Environment.Remove("FACTORY_NPMRC");
        if (Environment.GetEnvironmentVariable("FACTORY_TEST_RUNNER_IMAGE") is { Length: > 0 } testImage)
            start.Environment["FACTORY_RUNNER_IMAGE"] = testImage;
        return Process.Start(start)!;
    }

    private async Task<(int ExitCode, string Output, string Error)> FactoryAsync(string mode, string command, params string[] args)
    {
        using var process = StartFactory(mode, command, args);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(Limit); }
        catch (TimeoutException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output, await error);
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, Repo, Limit);
        Assert.True(result.Succeeded, result.Output);
        return result.Output;
    }

    private async Task<ProcessResult> EngineAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync(ContainerEngine.Name, args, _root, Limit);
        Assert.True(result.Succeeded, result.Output);
        return result;
    }

    private static JsonElement Parse(string json)
    {
        using var parsed = JsonDocument.Parse(json);
        return parsed.RootElement.Clone();
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }
}
