using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// `run` through the command table in process, one test per step that can end the attempt. No model is reachable (a gateway on a
/// closed port), so a run that got past every gate fails at its first model call; nothing here is paid.
[Collection(ProcessEnvCollection.Name)] // the tests set and clear process environment variables
public sealed class RunCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("factory-run-cmd-").FullName;
    private readonly Dictionary<string, string?> _savedEnv;

    private static readonly string[] OtherEnv = ["ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN", "OTEL_EXPORTER_OTLP_ENDPOINT",
        "LANGFUSE_HOST", "LANGFUSE_PUBLIC_KEY", "LANGFUSE_SECRET_KEY", // FactoryTelemetry derives an OTLP endpoint from these
        "FACTORY_STATE_DIR", "FACTORY_SANDBOX", "FACTORY_GATEWAY_KEY", "FACTORY_GATEWAY_URL", "FACTORY_REVIEWER_SAME_FAMILY",
        "FACTORY_MAX_PLANNER_ATTEMPTS", "FACTORY_MAX_FIX_ROUNDS"];
    private static readonly string[] NoFlags = [];

    public RunCommandTests()
    {
        // Hermetic: none of the caller's FACTORY_* settings, never the caller's state folder, no model key, the local sandbox.
        _savedEnv = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("FACTORY_", StringComparison.OrdinalIgnoreCase)).Concat(OtherEnv).Distinct()
            .ToDictionary(k => k, Environment.GetEnvironmentVariable);
        foreach (var k in _savedEnv.Keys) Environment.SetEnvironmentVariable(k, null);
        Environment.SetEnvironmentVariable("FACTORY_STATE_DIR", State);
        Environment.SetEnvironmentVariable("FACTORY_SANDBOX", "local");
        Environment.SetEnvironmentVariable("FACTORY_GATEWAY_KEY", "unused"); // the services need a key to build
        Environment.SetEnvironmentVariable("FACTORY_GATEWAY_URL", "http://127.0.0.1:9/v1"); // closed: a model call fails to connect
        Environment.SetEnvironmentVariable("FACTORY_REVIEWER_SAME_FAMILY", "allow");
        Environment.SetEnvironmentVariable("FACTORY_MAX_PLANNER_ATTEMPTS", "1");
    }

    public void Dispose()
    {
        foreach (var (k, v) in _savedEnv) Environment.SetEnvironmentVariable(k, v);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string State => Path.Combine(_dir, "state");
    private string Repo => Path.Combine(_dir, "repo");
    private string Registry => Path.Combine(_dir, "registry");

    private Task<(int Exit, string Out, string Error)> RunAsync(params string[] args) => RunAsync(null, args);

    private async Task<(int Exit, string Out, string Error)> RunAsync(SandboxProblem? staleImage, params string[] args)
    {
        string[] all = ["--repo", Repo, "--registry", Registry, .. args];
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliHelp.Find("run")!.Run!(new CommandInput("run", all, CliOptions.ParseOptions(all), RepoMap.FromArgs(all),
            new StringReader(""), output, error, CancellationToken.None, staleImage));
        return (exit, output.ToString(), error.ToString());
    }

    /// The fares-v3 example handover, changed by `edit`, written as a handover JSON file.
    private string Handover(Action<JsonObject>? edit = null)
    {
        var root = Dir(new DirectoryInfo(AppContext.BaseDirectory));
        var h = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "examples", "fares-v3", "handover.json")))!.AsObject();
        edit?.Invoke(h);
        var path = Path.Combine(_dir, $"handover-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, h.ToJsonString());
        return path;

        static string Dir(DirectoryInfo? d) =>
            d is null ? throw new InvalidOperationException("examples/ not found above the test output")
            : Directory.Exists(Path.Combine(d.FullName, "examples", "fares-v3")) ? d.FullName : Dir(d.Parent);
    }

    private static JsonObject Result(string runDir) => JsonNode.Parse(File.ReadAllText(Path.Combine(runDir, "result.json")))!.AsObject();

    private string RunDir(string runId) => Path.Combine(State, "runs", runId);

    // ---- handover gate

    [Fact]
    public async Task A_criterion_with_a_case_that_has_no_check_is_refused_with_exit_4_and_recorded()
    {
        var handover = Handover(h => h["acceptanceChecks"] = JsonNode.Parse(
            """[{"criterion":"AC-1","spec":"tests/acceptance/x/AC-1.spec.ts","cases":[{"index":0,"state":"loading","test":"loading","assertions":0}]}]"""));

        var (exit, output, error) = await RunAsync("--handover", handover, "--run-id", "unproven");

        Assert.Equal(4, exit);
        Assert.Contains("refused: AC-1: 'loading' has no check of its own", error);
        Assert.StartsWith("created " + Repo, output); // a new project's repo was created first
        Assert.Equal("refused", Result(RunDir("unproven"))["status"]!.GetValue<string>());
        Assert.DoesNotContain("to resume", output);
    }

    [Fact]
    public async Task A_stale_runner_image_refuses_a_handover_that_binds_ui_pages_with_exit_2()
    {
        var ui = UiHandoverDir.Create();
        var stale = new SandboxProblem("the runner image declares no browser", ["rebuild it"]);

        var (exit, output, error) = await RunAsync(stale, "--handover", ui.Dir, "--run-id", "stale-ui");

        Assert.True(exit == 2, $"exit {exit}: {error}");
        Assert.Contains(stale.ToString(), error);
        Assert.DoesNotContain("warning: " + stale, error);
        Assert.DoesNotContain("to resume", output);
    }

    // ---- budget gate (and a stale image that only warns)

    [Fact]
    public async Task An_item_over_its_token_budget_is_refused_with_exit_4_and_a_stale_image_only_warns_without_ui_pages()
    {
        Git(_dir, "init", "-q", "-b", "main", Repo);
        Directory.CreateDirectory(Path.Combine(Repo, ".factory"));
        await File.WriteAllTextAsync(Path.Combine(Repo, ".factory", "policy.yaml"), "budget:\n  itemTokens: 100\n");
        Git(Repo, "-c", "user.email=t@t", "-c", "user.name=t", "add", "-A");
        Git(Repo, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-qm", "policy");
        var earlier = Directory.CreateDirectory(RunDir("r0")).FullName;
        await File.WriteAllTextAsync(Path.Combine(earlier, "handover.json"), JsonSerializer.Serialize(new { workItem = "W-1" }));
        using (var ledger = new JsonlLedger(Path.Combine(State, "ledger.jsonl")))
            await ledger.AppendAsync(new LedgerEvent("r0", "S2", "act", LedgerKinds.Turn, TokensIn: 100, TokensOut: 50));
        var stale = new SandboxProblem("the runner image declares no browser", ["rebuild it"]);

        var (exit, output, error) = await RunAsync(stale, "--handover", Handover(h => h["workItem"] = "W-1"), "--run-id", "over");

        Assert.True(exit == 4, $"exit {exit}: {error}");
        Assert.Contains("warning: " + stale + " (this handover binds no UI pages, so the run goes on)", error);
        Assert.Contains("refused: W-1 has spent 150 of 100 tokens", error);
        Assert.DoesNotContain("to resume", output);
    }

    // ---- repair setup

    [Fact]
    public async Task A_repair_past_its_rounds_is_refused_with_exit_1()
    {
        Directory.CreateDirectory(Repo);
        Environment.SetEnvironmentVariable("FACTORY_MAX_FIX_ROUNDS", "1");
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(RunDir("r0")).FullName, "repair.json"), "not json"); // r0 is itself a repair

        var (exit, _, error) = await RunAsync("--handover", Handover(), "--repair", "r0");

        Assert.True(exit == 1, $"exit {exit}: {error}");
        Assert.Contains("refused: run r0 is already repair round 1 (limit 1, FACTORY_MAX_FIX_ROUNDS)", error);
        Assert.Equal("refused", Result(RunDir("r0-r1"))["status"]!.GetValue<string>()); // the repair's run id is the failed run's with -r1
    }

    [Fact]
    public async Task A_repair_of_a_run_whose_failures_name_no_task_has_nothing_to_repair()
    {
        Directory.CreateDirectory(Repo);

        var (exit, output, error) = await RunAsync("--handover", Handover(), "--repair", "r0", "--run-id", "fix");

        Assert.True(exit == 1, $"exit {exit}: {error}");
        Assert.Contains("run r0 recorded no acceptance, token-lint or CI failure that names a task: nothing to repair", error);
        Assert.DoesNotContain("created ", output); // a repair never creates the repo
        Assert.False(File.Exists(Path.Combine(RunDir("fix"), "repair.json")));
    }

    [Fact]
    public async Task A_repair_names_the_tasks_it_re_runs_and_writes_the_repair_then_reaches_the_workflow()
    {
        Directory.CreateDirectory(Repo);
        using (var ledger = new JsonlLedger(Path.Combine(State, "ledger.jsonl")))
            await ledger.AppendAsync(new LedgerEvent("r0", "S2", "ci", LedgerKinds.CiFailed, TaskId: "T-001", Outcome: "failed",
                Payload: JsonSerializer.Serialize(new { check = "unit tests", commit = "abc1234", log = "expected 2, got 3" })));

        var (_, output, error) = await RunAsync("--handover", Handover(), "--repair", "r0", "--run-id", "fix");

        Assert.True(output.Contains("repairing r0: re-running T-001"), output + error);
        Assert.True(File.Exists(Path.Combine(RunDir("fix"), "repair.json")));
        Assert.Contains("run fix: re-run with --run-id fix to resume", output);
    }

    // ---- registry start

    [Fact]
    public async Task A_change_handover_with_no_registry_pr_is_refused_with_exit_4()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "handovers", "20261220-aaaa")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "handover.yaml"), "id: 20261220-aaaa\nchange: c1\n");
        Directory.CreateDirectory(Registry);

        var (exit, _, error) = await RunAsync("--handover", dir, "--run-id", "change");

        Assert.True(exit == 4, $"exit {exit}: {error}");
        Assert.Contains("refused: ", error);
        Assert.Contains("change c1 has no registry PR", error);
    }

    [Fact]
    public async Task A_change_approved_at_a_commit_that_lacks_its_handover_is_refused_as_missing()
    {
        // A registry whose approved commit holds one handover; the handover given is another.
        Git(_dir, "init", "-q", "-b", "main", Registry);
        Git(Registry, "config", "user.email", "t@t"); Git(Registry, "config", "user.name", "t");
        Directory.CreateDirectory(Path.Combine(Registry, "handovers", "20261220-aaaa"));
        await File.WriteAllTextAsync(Path.Combine(Registry, "handovers", "20261220-aaaa", "handover.yaml"), "id: 20261220-aaaa\nchange: c1\n");
        Git(Registry, "add", "-A"); Git(Registry, "commit", "-qm", "freeze");
        var sha = Git(Registry, "rev-parse", "HEAD");
        var other = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere", "20261221-bbbb")).FullName;
        await File.WriteAllTextAsync(Path.Combine(other, "handover.yaml"), "id: 20261221-bbbb\nchange: c1\n");
        var settings = FactorySettings.FromEnvironment(Repo, Registry, null);
        var opts = new Dictionary<string, string> { ["handover"] = other, ["registry-pr"] = "https://host/pr/7", ["registry-commit"] = sha };
        var output = new StringWriter();
        var error = new StringWriter();

        var start = await RunCommand.StartFromRegistryAsync(settings with { Merge = settings.Merge with { MergePolicy = null } }, opts, "change", () => new ApprovingHost(sha), output, error, CancellationToken.None);

        Assert.Equal(("refused", 4), (start.Refusal!.Status, start.Refusal.ExitCode));
        Assert.Equal($"refused: registry_handover_missing: 20261221-bbbb is not in the registry at {sha}; freeze and send the change again" + Environment.NewLine, error.ToString());
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task A_handover_file_skips_the_registry_start()
    {
        var file = Handover();
        var settings = FactorySettings.FromEnvironment(Repo, Registry, null);

        var start = await RunCommand.StartFromRegistryAsync(settings, new() { ["handover"] = file }, "r", () => throw new InvalidOperationException("no host is asked for a file"),
            TextWriter.Null, TextWriter.Null, CancellationToken.None);

        Assert.Equal((file, null, null), (start.HandoverArg, start.Approved, start.Refusal));
    }

    /// A PR host that shows `head` as the PR head, approved there by its branch policies.
    private sealed class ApprovingHost(string head) : IApprovalComments, IPolicyApprovals
    {
        public Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrComment>>([]);
        public Task<string> HeadAsync(string url, CancellationToken ct) => Task.FromResult(head);
        public Task MergeAsync(string url, string headSha, CancellationToken ct) => Task.CompletedTask;
        public Task<PolicyApproval> ApprovedPerPolicyAsync(string url, CancellationToken ct) => Task.FromResult(new PolicyApproval(true, false, ""));
    }

    // ---- the workflow

    [Fact]
    public async Task A_run_past_every_gate_says_how_to_resume_then_reaches_the_workflow()
    {
        var (exit, output, error) = await RunAsync("--handover", Handover(), "--run-id", "first");

        Assert.True(output.Contains("run first: re-run with --run-id first to resume"), output + error);
        Assert.Equal(1, exit);
        Assert.Contains("Planner failed: SocketException", output); // the workflow ran and stopped at its first model call
        Assert.Equal("error", Result(RunDir("first"))["status"]!.GetValue<string>());
        Assert.True(output.IndexOf("to resume", StringComparison.Ordinal) < output.IndexOf("Planner failed", StringComparison.Ordinal));
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return o.Trim();
    }
}
