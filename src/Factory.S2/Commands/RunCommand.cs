using Factory.Core;
using Factory.Harness;
using Factory.Harness.Telemetry;
using Factory.S2.Git;
using Factory.S2.Teams;
using static Factory.S2.CliOptions;
using static Factory.S2.ServiceWiring;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// factory-s2 run: build a frozen handover. One attempt is a row of named steps, each with one job; a step that refuses returns the
/// attempt's outcome and the steps after it do not run. The gates before any model call are in RunPreflight.
public static class RunCommand
{
    /// What every step of one attempt reads: the input, the protected writers, the failed run a repair fixes and the run id.
    internal sealed record RunArgs(CommandInput I, TextWriter Out, TextWriter Error, string? RepairOf, string RunId)
    {
        public Dictionary<string, string> Opts => I.Opts;
        /// The arguments as given, command first (ResumeCommand and --reference read them so).
        public string[] AllArgs => [I.Name, .. I.Args];
    }

    /// The registry start of a change handover: the settings and handover to go on with, the approved registry commit (null for a
    /// handover that is not a change), or the refusal that ends the attempt.
    public sealed record RegistryStart(FactorySettings Settings, string HandoverArg, ApprovedRegistry? Approved, RunOutcome? Refusal);

    public static async Task<int> RunAsync(CommandInput i)
    {
        SafeConsole.Install(); // a closed terminal must not be able to crash the run before its end is recorded
        var o = SafeConsole.Protect(i.Out);
        var e = SafeConsole.Protect(i.Error);
        // --repair <failed run id>: cut from that run's integration branch, re-run only the tasks its failures blame.
        var repairOf = i.Opts.GetValueOrDefault("repair");
        await CreateRepoAsync(i.Opts, repairOf, o);
        var settings = ResolveSettings(i.Opts, i.Repos, repairOf);
        var run = new RunArgs(i, o, e, repairOf, RunIdOf(i.Opts, repairOf));
        Directory.CreateDirectory(settings.Workspace.StateDir);
        using var alive = RunLiveness.Hold(settings.Workspace.RunDir(run.RunId)); // a newer run for the same change checks this before it takes the branch
        await SaveReposAsync(settings, run.RunId);

        // result.json in the run folder says how this attempt ended and why, whatever the exit path.
        // An attempt that ended without reaching Finalize (crash, Ctrl+C, workflow error) is ended in the registry too.
        try
        {
            return await RunOutcomeFile.RecordAsync(settings.Workspace.RunDir(run.RunId), run.RunId, () => AttemptAsync(run, settings, holdsRun: alive != null),
                outcome => EndedAsync(run, settings, outcome), resets => UsageLimitAsync(settings, run.RunId, resets));
        }
        catch (OperationCanceledException) { await o.WriteLineAsync($"run {run.RunId} cancelled"); return 1; } // already recorded as `cancelled` by RecordAsync
    }

    /// A brand-new project has no repository yet: create it with an empty baseline before anything reads it. A repair never does.
    private static async Task CreateRepoAsync(Dictionary<string, string> opts, string? repairOf, TextWriter o)
    {
        if (repairOf is null
            && await GitWorkspace.EnsureRepoAsync(Required(opts, "repo"),
                opts.GetValueOrDefault("base") ?? Environment.GetEnvironmentVariable("FACTORY_BASE_BRANCH") ?? "main",
                CancellationToken.None) is { } created)
            await o.WriteLineAsync(created);
    }

    /// The settings the run starts with: a repair's base is the failed run's integration branch, and the --repo map is kept.
    private static FactorySettings ResolveSettings(Dictionary<string, string> opts, RepoMap repos, string? repairOf)
    {
        // A repair cuts from the failed run's integration branch, which is `change/<name>` for a change run: its stored handover says so.
        if (repairOf is not null)
        {
            var stored = FactorySettings.FromEnvironment(Required(opts, "repo"), opts.GetValueOrDefault("registry"), null);
            GitWorkspace.ChangeOf = id => ServiceWiring.ChangeNameOf(stored.Workspace.HandoverCopyPath(id));
        }
        var settings = FactorySettings.FromEnvironment(
            Required(opts, "repo"), opts.GetValueOrDefault("registry"),
            repairOf is null ? opts.GetValueOrDefault("base") : GitWorkspace.IntegrationBranch(repairOf));
        return settings with { Workspace = settings.Workspace with { Repos = repos.Named.ToDictionary(r => r.Key, r => Path.GetFullPath(r.Value)) } };
    }

    /// --run-id, else a timestamp; a repair is the failed run's id with `-r1`.
    private static string RunIdOf(Dictionary<string, string> opts, string? repairOf) =>
        opts.GetValueOrDefault("run-id") ?? (repairOf is null ? $"{DateTime.UtcNow:yyyyMMdd-HHmmss}" : $"{repairOf}-r1");

    /// A split run's repos are saved in the run folder, for the commands that act on the run later.
    private static async Task SaveReposAsync(FactorySettings settings, string runId)
    {
        if (settings.Workspace.Repos is not { Count: > 1 } named) return;
        Directory.CreateDirectory(settings.Workspace.RunDir(runId));
        await File.WriteAllTextAsync(settings.Workspace.ReposPath(runId), System.Text.Json.JsonSerializer.Serialize(named));
    }

    private static async Task EndedAsync(RunArgs run, FactorySettings settings, RunOutcome o)
    {
        using var endLedger = ProgressLedger(settings);
        await Factory.Harness.Registry.RunAttempt.EndAsync(endLedger, run.RunId, o.Status, o.Reason, CancellationToken.None);
        if (RunOutcome.NeedsExplaining(o.Status)) await run.Out.WriteLineAsync(ExplainCommand.Hint(run.RunId, Required(run.Opts, "repo")));
    }

    private static async Task<string> UsageLimitAsync(FactorySettings settings, string runId, string? resets)
    {
        using var usageLedger = ProgressLedger(settings);
        return await UsageLimitStop.LogAsync(usageLedger, runId, resets, CancellationToken.None);
    }

    /// One attempt, under its own cancellation (Ctrl+C, SIGTERM, SIGHUP and `factory-s2 stop`).
    private static async Task<RunOutcome> AttemptAsync(RunArgs run, FactorySettings settings, bool holdsRun)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(run.I.Ct);
        using var control = RunControlHost.Start(settings.Workspace.RunDir(run.RunId), run.RunId, cts, holdsRun: holdsRun);
        var start = await StartFromRegistryAsync(settings, run.Opts, run.RunId, () => PullRequestHost(run.Opts, settings.Workspace.RegistryPath) as IApprovalComments,
            run.Out, run.Error, cts.Token);
        if (start.Refusal is { } refused) return refused;
        var (handover, parsed, withReferences) = await ReadHandoverAsync(run, start, cts.Token);
        settings = withReferences;
        var env = RunCommands.ProcessEnvironment();
        // Traces leave the process only when OTEL_EXPORTER_OTLP_ENDPOINT is set (Langfuse or any
        // OTLP collector); disposing the provider at the end of the run flushes them.
        using var tracing = FactoryTelemetry.CreateTracerProvider(env);
        using var services = await ServicesAsync(run, settings, env, start.Approved);
        if (await RunPreflight.HandoverGateAsync(run, settings, parsed, cts.Token) is { } gate) return gate;
        if (await RunPreflight.BudgetGateAsync(run, settings, handover, cts.Token) is { } budget) return budget;
        if (await RunPreflight.RepairSetupAsync(run, settings, services, cts.Token) is { } repair) return repair;
        if (await CheckpointAsync(run, settings, services, start.Approved, cts.Token) is { } checkpoint) return checkpoint;
        if (await CodeMergedAsync(run, services, start.Approved, cts.Token) is { } merged) return merged;
        return await WorkflowAsync(run, services, handover, cts.Token);
    }

    /// A change handover builds from the registry commit a person approved on the PR host, read from a worktree at that commit.
    /// `host` is asked only for a handover directory.
    public static async Task<RegistryStart> StartFromRegistryAsync(FactorySettings settings, Dictionary<string, string> opts, string runId,
        Func<IApprovalComments?> host, TextWriter o, TextWriter e, CancellationToken ct)
    {
        var handoverArg = Required(opts, "handover");
        if (!Directory.Exists(handoverArg)) return new(settings, handoverArg, null, null);
        var approvers = settings.Merge.MergePolicy?.Enforcement is Factory.Core.MergeEnforcement.Tiered tiered ? [.. tiered.approvers] : new List<string>();
        using var startLedger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        var (approved, refusal, _) = await RegistryApproval.StartAsync(handoverArg, settings.Workspace.RegistryPath, settings.Workspace.RunDir(runId),
            host(), approvers, opts.GetValueOrDefault("registry-pr"), opts.GetValueOrDefault("registry-commit"), ct,
            startLedger, runId);
        if (refusal is not null)
        {
            await e.WriteLineAsync("refused: " + refusal);
            return new(settings, handoverArg, null, new RunOutcome("refused", refusal.ToString(), 4));
        }
        if (approved is null) return new(settings, handoverArg, null, null);
        var inCommit = RegistryApproval.InWorktree(handoverArg, approved.Worktree);
        if (inCommit is null)
        {
            var missing = $"registry_handover_missing: {Path.GetFileName(Path.TrimEndingDirectorySeparator(handoverArg))} is not in the registry at {approved.Commit}; freeze and send the change again";
            await e.WriteLineAsync("refused: " + missing);
            return new(settings, handoverArg, null, new RunOutcome("refused", missing, 4));
        }
        await o.WriteLineAsync($"registry PR {approved.Pr} is approved at {approved.Commit}; reading the handover from it");
        await startLedger.AppendAsync(new LedgerEvent(runId, "S2", "registry_approved", LedgerKinds.RegistryApproved,
            Outcome: "approved", Payload: System.Text.Json.JsonSerializer.Serialize(new { change = approved.Change, pr = approved.Pr, commit = approved.Commit })), ct);
        return new(settings with { Workspace = settings.Workspace with { ApprovedRegistry = approved.Worktree } }, inCommit, approved, null);
    }

    /// The handover JSON the run builds from, parsed, and the settings with its read-only references bound. Refuses a stale handover.
    private static async Task<(string Path, Handover Parsed, FactorySettings Settings)> ReadHandoverAsync(RunArgs run, RegistryStart start, CancellationToken ct)
    {
        var settings = start.Settings;
        var handoverPath = Path.GetFullPath(await HandoverInput.ResolveAsync(start.HandoverArg, settings.Workspace.StateDir, ct));
        var parsed = Core.ParseHandover(await File.ReadAllTextAsync(handoverPath, ct));
        // A resume under a new approved head (S2) builds from S2's handover; units already built are not rebuilt.
        if (start.Approved?.ReapprovedFrom is { } reapprovedFrom && File.Exists(settings.Workspace.HandoverCopyPath(run.RunId)))
        {
            File.Copy(handoverPath, settings.Workspace.HandoverCopyPath(run.RunId), overwrite: true);
            await run.Out.WriteLineAsync($"registry PR {start.Approved.Pr} is approved at a new head {start.Approved.Commit} (was {reapprovedFrom}); re-reading the handover from it");
        }
        RequireNewestHandover(Required(run.Opts, "handover"), settings.Workspace.RegistryPath, run.Opts.ContainsKey(Factory.Harness.Registry.StaleHandover.Flag),
            resuming: File.Exists(settings.Workspace.HandoverCopyPath(run.RunId)), run.Error);
        return (handoverPath, parsed, settings with { Workspace = settings.Workspace with { References = RequireReferences(parsed, run.AllArgs, settings.Workspace.RepoPath, settings.Workspace.RegistryPath, run.Error) } });
    }

    /// The run's services, with one PR host per named repo; a change run completes its registry PR on the registry's host.
    private static async Task<FactoryServices> ServicesAsync(RunArgs run, FactorySettings settings, Dictionary<string, string> env, ApprovedRegistry? approved)
    {
        var localCodePrs = CodePrs.IsLocal();
        if (CodePrs.StartLine(run.Opts, localCodePrs) is { } localLine) await run.Out.WriteLineAsync(localLine);
        var services = Services(settings, run.RunId, env, CodePrs.Host(run.Opts, settings.Workspace.RepoPath, localCodePrs) as IPullRequests
            ?? new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", run.RunId)),
            // One PR host per named repo, bound to that repo's path; a dry run writes each repo's PR body in its own folder.
            (name, path) => CodePrs.Host(run.Opts, path, localCodePrs) as IPullRequests
                ?? new DryRunPullRequests(Path.Combine(settings.Workspace.StateDir, "runs", run.RunId, name)));
        if (approved is not null) services.RegistryHost = PullRequestHost(run.Opts, settings.Workspace.RegistryPath) as IApprovalComments;
        return services;
    }

    /// A change run (new or resumed): registry main moved on? new approved head? Park as a checkpoint before building anything more.
    private static async Task<RunOutcome?> CheckpointAsync(RunArgs run, FactorySettings settings, FactoryServices services, ApprovedRegistry? approved, CancellationToken ct)
    {
        if (approved is null || !File.Exists(settings.Workspace.HandoverCopyPath(run.RunId)) || !File.Exists(settings.Workspace.PlanPath(run.RunId))
            || await Checkpoint.ResumeGateAsync(services, run.RunId, approved, ct) is not { } checkpoint)
            return null;
        await run.Out.WriteLineAsync(RunReport.Line(checkpoint));
        return new RunOutcome(checkpoint.Status, checkpoint.Detail, 3);
    }

    /// The code PR already merged on an earlier attempt: only the registry PR is left; nothing is rebuilt.
    private static async Task<RunOutcome?> CodeMergedAsync(RunArgs run, FactoryServices services, ApprovedRegistry? approved, CancellationToken ct)
    {
        if (approved is null || await PairedMerge.RecoverCodeMergedAsync(services, run.RunId, approved.ReapprovedFrom ?? approved.Commit, ct) is not { } merged)
            return null;
        var finished = await PairedMerge.FinishAsync(services, run.RunId, approved, merged, ct);
        await run.Out.WriteLineAsync(RunReport.Line(finished));
        return new RunOutcome(finished.Status, finished.Detail, RunOutcome.ExitCodeOf(finished.Status));
    }

    /// The workflow itself: plan, teams, verify, merge.
    private static async Task<RunOutcome> WorkflowAsync(RunArgs run, FactoryServices services, string handoverPath, CancellationToken ct)
    {
        await run.Out.WriteLineAsync($"run {run.RunId}: re-run with --run-id {run.RunId} to resume");
        var result = await WorkflowHost.RunAsync(
            S2Workflow.Build(services),
            new StartRun(run.RunId, handoverPath,
                run.RepairOf ?? run.Opts.GetValueOrDefault("since"), Factory.Harness.Registry.ResumeCommand.Args(run.AllArgs, run.RunId)),
            new ConsoleHumanChannel(),
            ct);

        await run.Out.WriteLineAsync(result is null ? "run ended without a result" : RunReport.Line(result));
        return result is null
            ? new RunOutcome("no_result", "run ended without a result", 1)
            : new RunOutcome(result.Status, result.Detail, RunOutcome.ExitCodeOf(result.Status));
    }
}
