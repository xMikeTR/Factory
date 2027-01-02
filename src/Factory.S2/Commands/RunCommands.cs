using Factory.Core;
using Factory.Harness;
using Factory.Harness.Governance;
using Factory.Harness.Telemetry;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Factory.S2.Verify;
using static Factory.S2.CliOptions;
using static Factory.S2.ServiceWiring;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// repro, rerun, qa, verify, ci-report and mutation-full: commands that act on one run's folder or repo. Only `run`
/// still runs from the switch in Program.cs.
public static class RunCommands
{
    internal static Dictionary<string, string> ProcessEnvironment() =>
        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");

    /// Ctrl+C cancels the token the command works under, for as long as the command runs: disposing unhooks the handler,
    /// so a later Ctrl+C in the same process never reaches a disposed source.
    internal static CtrlCScope CancelOnCtrlC() => new();

    internal sealed class CtrlCScope : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly ConsoleCancelEventHandler _handler;
        public CtrlCScope()
        {
            _handler = (_, e) => { e.Cancel = true; _cts.Cancel(); };
            Console.CancelKeyPress += _handler;
        }
        public CancellationToken Token => _cts.Token;
        public void Dispose()
        {
            Console.CancelKeyPress -= _handler;
            _cts.Dispose();
        }
    }

    /// A split run's repos were saved by `run`: a later command works on those.
    internal static FactorySettings WithSavedRepos(FactorySettings settings, string runId) =>
        File.Exists(settings.Workspace.ReposPath(runId))
            ? settings with { Workspace = settings.Workspace with { Repos = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(settings.Workspace.ReposPath(runId))) } }
            : settings;

    /// factory-s2 repro: a read-only agent reproduces a reported escape and the steps are ledgered (`reproduction`). Intake still needs the failing spec. A paid call.
    public static async Task<int> ReproAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        var runId = i.Opts.GetValueOrDefault("run-id") ?? $"repro-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        Directory.CreateDirectory(settings.Workspace.StateDir);
        using var cts = CancelOnCtrlC();
        var env = ProcessEnvironment();
        using var tracing = FactoryTelemetry.CreateTracerProvider(env);
        using var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", runId)));
        await using var checkout = await services.Git.BaselineCheckoutAsync(runId, cts.Token, i.Opts.GetValueOrDefault("branch") ?? settings.Workspace.BaseBranch);
        var steps = await InvestigationRunner.ReproduceAsync(services, runId, Required(i.Opts, "summary"), checkout.Path, cts.Token);
        await i.Out.WriteLineAsync(steps ?? "not reproduced: the agent recorded no steps");
        return steps is null ? 1 : 0;
    }

    /// factory-s2 rerun: one task k times, fresh each time. No merge.
    public static async Task<int> RerunAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        Directory.CreateDirectory(settings.Workspace.StateDir);
        using var cts = CancelOnCtrlC();

        var handover = Core.ParseHandover(await File.ReadAllTextAsync(
            await HandoverInput.ResolveAsync(Required(i.Opts, "handover"), settings.Workspace.StateDir, cts.Token), cts.Token));
        settings = settings with
        {
            Workspace = settings.Workspace with
            {
                References = RequireReferences(handover, i.Args, settings.Workspace.RepoPath, settings.Workspace.RegistryPath, i.Error),
                Repos = i.Repos.Named.ToDictionary(r => r.Key, r => Path.GetFullPath(r.Value)),
            },
        };
        var validation = Core.ValidatePlan(handover, await File.ReadAllTextAsync(Required(i.Opts, "plan"), cts.Token));
        if (!validation.IsValid) throw new FactoryRejectedException("plan rejected", validation.Errors);
        var taskId = Required(i.Opts, "task");
        var task = validation.Plan.Plan.Tasks.FirstOrDefault(t => t.Id.Value == taskId)
            ?? throw new ArgumentException($"--task {taskId} is not in the plan");
        var k = int.Parse(i.Opts.GetValueOrDefault("k") ?? "3", System.Globalization.CultureInfo.InvariantCulture);
        var prefix = $"rerun-{taskId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        var env = ProcessEnvironment();
        using var tracing = FactoryTelemetry.CreateTracerProvider(env);
        using var services = Services(settings, prefix, env, new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", prefix)));

        var report = await TaskRerun.RunAsync(services, handover, task, k, prefix, cts.Token);
        foreach (var a in report.Attempts)
            await i.Out.WriteLineAsync($"  {a.RunId}: {a.Outcome}, {a.Turns} turns, tokens {a.TokensIn}/{a.TokensOut}{(a.Failure is null ? "" : $" — {a.Failure}")}");
        await i.Out.WriteLineAsync(report.Line());
        return 0;
    }

    /// factory-s2 qa: follow-up QA, measures the run's protected tests again with no author. 0 clean, 1 findings or no tests, 3 timed out.
    public static async Task<int> QaAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        var runId = Required(i.Opts, "run-id");
        Directory.CreateDirectory(settings.Workspace.StateDir);
        using var services = Services(settings, runId, ProcessEnvironment(), new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", runId)));
        if (services.Qa is not AgentQaRunner qa) throw new FactoryRejectedException("no QA environment: the repo has no .factory/qa-env.yaml", []);
        using var cts = CancelOnCtrlC();

        var run = await qa.RerunAsync(runId, services.Git.IntegrationPath(runId), cts.Token);
        if (run.TimedOut) { await i.Out.WriteLineAsync("QA timed out: not evidence either way"); return 3; }
        if (run.Tests.Count == 0) { await i.Out.WriteLineAsync("no QA tests recorded for this run"); return 1; }
        var findings = Qa.judge(Core.ToList(run.Requirements), Core.ToList(run.Tests));
        await i.Out.WriteLineAsync(findings.IsEmpty ? $"QA clean: {run.Tests.Count} tests" : QaGate.Brief(findings));
        return findings.IsEmpty ? 0 : 1;
    }

    /// factory-s2 verify: a manual check a person did (or deferred) for a parked run; the next attempt of the same run id reads it at the merge.
    public static async Task<int> VerifyAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), null, i.Opts.GetValueOrDefault("base"));
        var runId = Required(i.Opts, "run-id");
        if (!File.Exists(settings.Workspace.PlanPath(runId))) { await i.Error.WriteLineAsync($"no run {runId} with a plan in {settings.Workspace.StateDir}"); return 1; }
        var plan = Core.ValidatePlan(Core.ParseHandover(await File.ReadAllTextAsync(settings.Workspace.HandoverCopyPath(runId), i.Ct)), await File.ReadAllTextAsync(settings.Workspace.PlanPath(runId), i.Ct));
        if (!plan.IsValid) { await i.Error.WriteLineAsync($"run {runId}: its stored plan no longer validates"); return 1; }
        using var manualLedger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        var why = await ManualChecks.RecordAsync(manualLedger, runId, Core.Dispatch(plan.Plan),
            (settings.Merge.MergePolicy ?? Core.DefaultMergePolicy).Enforcement, Required(i.Opts, "check"), Required(i.Opts, "by"),
            i.Opts.GetValueOrDefault("outcome") ?? "done", i.Opts.GetValueOrDefault("note"), i.Ct);
        await i.Out.WriteLineAsync(why is null ? $"recorded; run again with --run-id {runId} to reach the merge" : $"not recorded: {why}");
        return why is null ? 0 : 1;
    }

    /// factory-s2 ci-report: CI failed after the run ended; blame the tasks that own the failing files. `run --repair <run-id>` then re-runs only those.
    public static async Task<int> CiReportAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), null, i.Opts.GetValueOrDefault("base"));
        var runId = Required(i.Opts, "run-id");
        if (!File.Exists(settings.Workspace.PlanPath(runId))) { await i.Error.WriteLineAsync($"no run {runId} with a plan in {settings.Workspace.StateDir}"); return 1; }
        var logPath = Required(i.Opts, "log");
        var log = logPath == "-" ? await i.In.ReadToEndAsync(i.Ct) : await File.ReadAllTextAsync(logPath, i.Ct);
        using var services = Services(settings, runId, new Dictionary<string, string>(), new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", runId)));
        var why = await CiReport.RecordAsync(services, runId, Required(i.Opts, "check"), log,
            (i.Opts.GetValueOrDefault("file") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            i.Opts.GetValueOrDefault("task"), i.Opts.GetValueOrDefault("commit"), i.Ct);
        await i.Out.WriteLineAsync(why is null ? $"recorded; repair with: factory-s2 run --handover <handover> --repo . --repair {runId}" : $"not recorded: {why}");
        return why is null ? 0 : 1;
    }

    /// factory-s2 mutation-full: report only. After `close`, mutate the whole solution on the merged commit and log the score. Never changes the close.
    public static async Task<int> MutationFullAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        var runId = Required(i.Opts, "run-id");
        settings = WithSavedRepos(settings, runId);
        using var services = Services(settings, runId, ProcessEnvironment(), new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", runId)));
        var repos = services.IsSplit
            ? SplitMerge.Order(services.RepoGits.Keys).Select(n => (n, services.RepoGits[n])).ToList()
            : [("", services.Git)];
        var result = await MutationFull.RunAsync(services.Ledger, runId, repos, services.Mutation!, i.Ct);
        if (result.Refusal is not null) { await i.Error.WriteLineAsync(result.Refusal); return 1; }
        foreach (var line in result.Lines) await i.Out.WriteLineAsync(line);
        return 0;
    }
}
