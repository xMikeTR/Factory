using Factory.Harness.Sandbox;
using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Registry;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Factory.S2.Verify;
using Microsoft.Agents.AI.Workflows;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Executors;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// Runs every team in a wave in parallel. A blocked task gets a registry needs-decision id
/// (ND-xxxx, reused on resume). If designc has resolved every one, the wave re-runs with the
/// answers, where finished teams replay to Passed instantly; otherwise the run parks and exits,
/// and a later run with the same id picks up from the ledger.
internal sealed class WaveExecutor(FactoryServices svc) : Executor("Waves")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<WaveReady>(HandleReadyAsync))
        .SendsMessage<WaveCompleted>()
        .SendsMessage<RunFinished>();

    private ValueTask HandleReadyAsync(WaveReady msg, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        new(RunWaveAsync(msg.RunId, msg.WaveIndex, msg.Answers, context, cancellationToken));

    private async Task RunWaveAsync(string runId, int index, DecisionAnswer[] answers, IWorkflowContext context, CancellationToken ct)
    {
        if (RunPause.Requested(svc, runId)) { await context.SendMessageAsync(await RunPause.ParkAsync(svc, runId, ct), cancellationToken: ct); return; } // `stop --pause`: start nothing more
        await svc.EnsureRoutedAsync(runId, ct); // a resumed run is a new process: route again (same seed, same ladders)
        var handover = svc.LoadHandover(runId);
        var wave = svc.LoadDispatch(runId).Waves[index];
        var byTask = answers.ToDictionary(a => a.TaskId);

        // A team never spans repos (the dispatcher asserts it), so it runs against its repo's workspace.
        var plan = svc.LoadValidatedPlan(runId);
        var results = await Task.WhenAll(wave.Teams.Select(team =>
            RunTeamSafelyAsync(new TeamRunner(svc.ForRepo(TeamRepo(plan, team)), handover, runId), team, byTask, ct)));

        await svc.LogAsync(runId, "wave", LedgerKinds.Dispatch, outcome: $"wave {index}",
            payload: JsonSerializer.Serialize(results.Select(r => new { r.TeamId, Status = r.Status.ToString(), r.Failure })), ct: ct);

        // The model account's usage limit is nobody's failure: no unit gate, no design checkpoint, no blame. The run parks to be resumed as it is.
        if (results.FirstOrDefault(r => r.Status == TeamStatus.UsageLimit) is { } limited)
        {
            // What else happened in the wave is not lost: a failed team is said now (the resume replays it as failed), and a blocked task gets
            // its needs-decision raised now (the id is reused on resume), so designc can answer while the limit resets.
            var also = await AlsoInWaveAsync(runId, results, ct);
            var stop = await UsageLimitStop.LogAsync(svc.Ledger, runId, string.IsNullOrEmpty(limited.Failure) ? null : limited.Failure, ct, also);
            await context.SendMessageAsync(new RunFinished(runId, "parked", stop), cancellationToken: ct);
            return;
        }

        // Two branches changed the same lines: nobody's task failed, and only a person can merge them. Same run id goes on after that.
        if (results.Where(r => r.Conflict is not null).Select(r => r.Conflict!).ToList() is { Count: > 0 } clashes)
        {
            var stop = await MergeConflictStop.LogAsync(svc.Ledger, runId, clashes, ct, await AlsoInWaveAsync(runId, results, ct));
            await context.SendMessageAsync(new RunFinished(runId, "parked", stop), cancellationToken: ct);
            return;
        }

        // `stop --pause` was honoured by a team: the tasks that were running finished, none was started after. Park to be resumed as it is.
        if (results.Any(r => r.Status == TeamStatus.Paused)) { await context.SendMessageAsync(await RunPause.ParkAsync(svc, runId, ct), cancellationToken: ct); return; }

        var failed = results.Where(r => r.Status == TeamStatus.Failed).ToList();
        var blocked = results.Where(r => r.Status == TeamStatus.Blocked).Select(r => r.Blocked!).ToArray();
        var failedUnits = blocked.Length == 0
            ? await RecordUnitGatesAsync(runId, handover, plan.Plan.Tasks, svc.LoadDispatch(runId), index, failed.ToDictionary(f => f.TeamId, f => f.Failure ?? "failed"), ct)
            : [];

        if (failed.Count > 0 && handover.Change is not null && failedUnits.Count > 0)
        {
            // A failed unit is a checkpoint: no PR, no shipping without it. The earlier units' commits stay on the branch.
            var (unit, why) = failedUnits[0];
            var change = handover.Change!.Value;
            var message = Checkpoint.UnitMessage(runId, change, unit, why);
            await Checkpoint.LogAsync(svc, runId, "unit", change, message, unit: unit, ct: ct);
            await context.SendMessageAsync(new RunFinished(runId, Checkpoint.Status, message), cancellationToken: ct);
        }
        else if (failed.Count > 0)
        {
            await context.SendMessageAsync(new RunFinished(runId, "failed",
                string.Join("\n", failed.Select(f => $"{f.TeamId}: {f.Failure}"))), cancellationToken: ct);
        }
        else if (blocked.Length > 0)
        {
            if (await AnswerBlockedAsync(runId, blocked, context, ct) is not { } next) return;
            await RunWaveAsync(runId, index, next, context, ct);
        }
        else
        {
            await context.SendMessageAsync(new WaveCompleted(runId, index), cancellationToken: ct);
        }
    }

    /// What else happened in a wave that is cut short: a failed team is said now (the resume replays it as failed), and a blocked task gets its
    /// needs-decision raised now (the id is reused on resume), so designc can answer while the run is parked.
    private async Task<string> AlsoInWaveAsync(string runId, TeamResult[] results, CancellationToken ct)
    {
        var open = results.Where(r => r.Status == TeamStatus.Blocked).Select(r => r.Blocked!).ToArray();
        var ids = await NeedsDecisionIdsAsync(runId, open, ct);
        return string.Join("; ", results.Where(r => r.Status == TeamStatus.Failed).Select(f => $"{f.TeamId} failed ({f.Failure})")
            .Concat(open.Select(b => $"{b.TaskId} needs a decision ({ids[b.TaskId]})")));
    }

    /// A change handover's gate per unit, at the end of the unit's tasks: a unit whose last task ran in this wave is `passed` when every
    /// team holding its tasks passed, and `failed` when one of them failed. A unit that finished earlier already has its row.
    private async Task<List<(string Unit, string Failure)>> RecordUnitGatesAsync(string runId, Handover handover, IEnumerable<PlannedTask> allTasks, DispatchPlan dispatch, int index, Dictionary<string, string> failedTeams, CancellationToken ct)
    {
        var failedUnits = new List<(string, string)>();
        if (handover.Units.IsEmpty) return failedUnits;
        var thisWave = dispatch.Waves[index].Teams;
        var upTo = dispatch.Waves.Where(w => w.Index <= index).SelectMany(w => w.Teams).ToList();
        foreach (var unit in Units.ordered(handover))
        {
            var tasks = allTasks.Where(t => t.Unit is { } u && u.Value == unit.Id).ToList();
            if (tasks.Count == 0) continue;
            var ran = upTo.Where(t => t.Tasks.Any(x => tasks.Any(y => y.Id.Value == x.Id.Value))).ToList();
            var touchedNow = thisWave.Any(t => t.Tasks.Any(x => tasks.Any(y => y.Id.Value == x.Id.Value)));
            if (!touchedNow) continue;
            var failedHere = ran.Any(t => failedTeams.ContainsKey(t.Id.Value));
            var failure = failedHere ? string.Join("; ", ran.Where(t => failedTeams.ContainsKey(t.Id.Value)).Select(t => $"{t.Id.Value}: {failedTeams[t.Id.Value]}")) : null;
            var allRan = tasks.All(t => upTo.Any(team => team.Tasks.Any(x => x.Id.Value == t.Id.Value)));
            if (!failedHere && !allRan) continue; // later waves still hold some of its tasks
            await svc.LogAsync(runId, UnitReport.Stage, LedgerKinds.UnitGate, outcome: failedHere ? "failed" : "passed",
                payload: UnitReport.Payload(unit, tasks, failure), ct: ct);
            if (failure is not null) failedUnits.Add((unit.Id, failure));
        }
        return failedUnits;
    }

    /// Asks the registry whether every blocked task's needs-decision has been answered with an option the agent offered.
    /// If one has not, tells the run it is parked and returns null; otherwise logs the resolutions and returns the answers to rerun the wave with.
    private async Task<DecisionAnswer[]?> AnswerBlockedAsync(string runId, BlockedTask[] blocked, IWorkflowContext context, CancellationToken ct)
    {
        var ids = await NeedsDecisionIdsAsync(runId, blocked, ct);
        var resolutions = await new RegistryNeedsDecisions(svc.Settings.RegistryPath).ResolutionsAsync(ct);
        // A resolution naming an option the agent never offered answers nothing: the ND stays open.
        var answered = blocked.Select(b => (b, Answer: resolutions.TryGetValue(ids[b.TaskId], out var r)
            ? Core.AnswerDecision(ToNeedsDecision(b), r.Option!, r.Note!) : (FSharpResult<string, string>?)null)).ToList();
        var open = answered.Where(a => a.Answer is not { IsOk: true }).ToList();
        if (open.Count > 0)
        {
            foreach (var (b, answer) in open.Where(a => a.Answer is { IsError: true }))
                await svc.LogAsync(runId, "wave", LedgerKinds.NeedsDecision, outcome: "resolution_rejected",
                    payload: JsonSerializer.Serialize(new { id = ids[b.TaskId], reason = answer!.Value.ErrorValue }), teamId: b.TeamId, taskId: b.TaskId, ct: ct);
            await context.SendMessageAsync(new RunFinished(runId, "parked",
                string.Join(",", open.Select(a => a.Answer is { IsError: true } bad ? $"{ids[a.b.TaskId]} ({bad.ErrorValue})" : ids[a.b.TaskId]))), cancellationToken: ct);
            return null;
        }
        var next = new List<DecisionAnswer>();
        foreach (var (b, answer) in answered)
        {
            var r = resolutions[ids[b.TaskId]];
            await svc.LogAsync(runId, "wave", LedgerKinds.NeedsDecision, outcome: "resolved",
                payload: JsonSerializer.Serialize(new { id = r.Id, b.Question, b.Elements, r.Decision, r.Option, r.Note }), teamId: b.TeamId, taskId: b.TaskId, ct: ct);
            next.Add(new DecisionAnswer(b.TaskId, r.Decision ?? r.Id, answer!.Value.ResultValue, r.Option));
        }
        return next.ToArray();
    }

    /// The ND id for each blocked task: the one already raised for the same question, or the next free one.
    private async Task<Dictionary<string, string>> NeedsDecisionIdsAsync(string runId, BlockedTask[] blocked, CancellationToken ct)
    {
        var raised = new List<(string TaskId, string Question, string Id)>();
        var resolved = new HashSet<string>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
        {
            if (e.Kind != LedgerKinds.NeedsDecision || e.Payload is null) continue;
            var p = JsonSerializer.Deserialize<RaisedNeedsDecision>(e.Payload, CaseInsensitive);
            if (p?.Id is null) continue;
            if (e.Outcome == "resolved") resolved.Add(p.Id);
            else raised.Add((e.TaskId ?? "", p.Question ?? "", p.Id));
        }

        var registry = new RegistryNeedsDecisions(svc.Settings.RegistryPath);
        var ids = new Dictionary<string, string>();
        foreach (var b in blocked)
        {
            var existing = raised.LastOrDefault(r => r.TaskId == b.TaskId && r.Question == b.Question && !resolved.Contains(r.Id)).Id;
            if (existing is null)
            {
                existing = await registry.NextIdAsync(raised.Select(r => r.Id), ct);
                raised.Add((b.TaskId, b.Question, existing));
                await svc.LogAsync(runId, "wave", LedgerKinds.NeedsDecision, outcome: "raised",
                    payload: JsonSerializer.Serialize(new { id = existing, b.TeamId, b.TaskId, b.Question, b.Source, b.Elements, b.Options, b.Recommended }),
                    teamId: b.TeamId, taskId: b.TaskId, ct: ct);
            }
            ids[b.TaskId] = existing;
        }
        return ids;
    }

    private sealed record RaisedNeedsDecision(string? Id, string? Question);

    private static NeedsDecision ToNeedsDecision(BlockedTask b) => new(b.Question,
        Core.ToList(b.Elements.Select(ElementId.NewElementId)), b.Source,
        Core.ToList(b.Options.Select(o => new DecisionOption(o.Id, o.Summary, o.Consequence))),
        b.Recommended is { } r ? FSharpOption<string>.Some(r) : null);
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    internal static string? TeamRepo(ValidatedPlan plan, Team team) =>
        team.Tasks.Select(t => plan.RepoOf(t.Id)).FirstOrDefault(r => FSharpOption<string>.get_IsSome(r))?.Value;

    private static async Task<TeamResult> RunTeamSafelyAsync(TeamRunner runner, Team team, IReadOnlyDictionary<string, DecisionAnswer> answers, CancellationToken ct)
    {
        try { return await runner.RunAsync(team, answers, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (MergeConflictException.In(e) is { } clash) return new TeamResult(team.Id.Value, TeamStatus.MergeConflict, Failure: e.Message, Conflict: clash);
            if (ModelUsageLimitException.In(e) is { } limit) return new TeamResult(team.Id.Value, TeamStatus.UsageLimit, Failure: limit.Resets ?? "");
            return new TeamResult(team.Id.Value, TeamStatus.Failed, Failure: e.Message);
        }
    }
}

/// Whole-branch checks after every team has merged into integration: the full test suite, PObserve
/// over the test logs, and every bound decision's own check from the registry.
internal sealed class IntegrationVerifyExecutor(FactoryServices svc) : Executor("IntegrationVerify")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<IntegrationReady>(HandleAsync))
        .SendsMessage<IntegrationVerified>()
        .SendsMessage<RunFinished>();

    private async ValueTask HandleAsync(IntegrationReady msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var s = svc.Settings;
        if (RunPause.Requested(svc, msg.RunId)) { await context.SendMessageAsync(await RunPause.ParkAsync(svc, msg.RunId, cancellationToken), cancellationToken: cancellationToken); return; } // `stop --pause`
        // Parked only for the merge question, same commit: nothing is verified again, the question is asked straight away.
        if (await MergeWait.StillWaitingAsync(svc, msg.RunId, cancellationToken))
        {
            await context.SendMessageAsync(new IntegrationVerified(msg.RunId), cancellationToken: cancellationToken);
            return;
        }
        await svc.StageAsync(msg.RunId, "integration", "verifying the integrated result", ct: cancellationToken);
        // A split project verifies each repo; what judges the UI (acceptance specs, tokens, QA) belongs to the Ui repo.
        var split = svc.RepoGits.Count > 0;
        var integration = (split && svc.RepoGits.GetValueOrDefault("Ui") is { } uiGit ? uiGit : svc.Git).IntegrationPath(msg.RunId);
        var timeout = TimeSpan.FromMinutes(30);

        var frozen = svc.LoadHandover(msg.RunId).AcceptanceSpecs;
        var specGit = split && svc.RepoGits.GetValueOrDefault("Ui") is { } specRepo ? specRepo : svc.Git;
        if (await FrozenSpecsChangedAsync(msg.RunId, integration, frozen, specGit, cancellationToken) is { } changed)
        {
            await context.SendMessageAsync(changed, cancellationToken: cancellationToken);
            return;
        }

        if (await UiBaselinesChangedAsync(msg.RunId, integration, cancellationToken) is { } uiChanged)
        {
            await context.SendMessageAsync(uiChanged, cancellationToken: cancellationToken);
            return;
        }

        if (await GeneratedCodeChangedAsync(msg.RunId, cancellationToken) is { } generatedChanged)
        {
            await context.SendMessageAsync(generatedChanged, cancellationToken: cancellationToken);
            return;
        }

        // One full check at a time on this machine (other sessions may be running theirs).
        var (outcomes, uiOutcomes) = svc.Sandboxes is GatedSandboxFactory gated
            ? await gated.Gate.HoldMachineAsync(() => FullCheckAsync(msg.RunId, integration, cancellationToken), cancellationToken)
            : await FullCheckAsync(msg.RunId, integration, cancellationToken);

        var failed = outcomes.Where(o => o.ExitCode != 0).ToList();
        // The holdout runs only when everything visible passed, and before QA: nothing deterministic runs after it.
        HoldoutRun? holdout = null;
        if (failed.Count == 0)
        {
            holdout = await HoldoutAsync(msg.RunId, integration, timeout, cancellationToken);
            failed.AddRange(holdout.Outcomes);
        }
        await WriteUiResultsAsync(msg.RunId, integration, uiOutcomes, holdout, cancellationToken);
        // A holdout that has failed past the cap is a question for a person, not for another build.
        if (holdout is { Outcomes.Count: > 0 } && await HoldoutEscalation.CheckAsync(svc, msg.RunId, svc.LoadHandover(msg.RunId), cancellationToken) is { } question)
        {
            await context.SendMessageAsync(new RunFinished(msg.RunId, "integration_failed", question), cancellationToken: cancellationToken);
            return;
        }
        // UI mutants are a report, never a gate: they run once everything else has passed, only when mutation is on.
        if (failed.Count == 0 && svc.Settings.QualityPolicy?.Mutation is { Mode: not QualityMode.Off })
            await UiMutantsAsync(msg.RunId, timeout, cancellationToken);
        object next = failed.Count > 0
            ? IntegrationVerdict(msg.RunId, failed)
            : (object?)await QaAsync(msg.RunId, integration, cancellationToken) ?? new IntegrationVerified(msg.RunId);
        await context.SendMessageAsync(next, cancellationToken: cancellationToken);
    }

    /// The full check: every built unit's gates again, the whole suite, PObserve, acceptance, UI, API scenarios, token lint, decision
    /// checks and the repo contract. One operation for before the PR opens, and for checkpoint and resume (a unit's own check is
    /// only its gates and its TestPlan tests). Returns every outcome and the UI ones separately; nothing here stops at the first failure.
    internal async Task<(List<VerifyOutcome> Outcomes, List<VerifyOutcome> Ui)> FullCheckAsync(string runId, string integration, CancellationToken ct)
    {
        var s = svc.Settings;
        var split = svc.RepoGits.Count > 0;
        var timeout = TimeSpan.FromMinutes(30);
        var uiOutcomes = new List<VerifyOutcome>();
        var outcomes = new List<VerifyOutcome>();
        outcomes.AddRange(await UnitGatesAsync(runId, integration, ct));
        if (split)
        {
            foreach (var (name, git) in svc.RepoGits.OrderBy(r => r.Key, StringComparer.Ordinal))
                await RepoSuiteAsync(runId, name, git, outcomes, timeout, ct);
        }
        else if (SuiteDiscovery.Plan(s.IntegrationTestCommand, integration) is SuitePlan.Command suite)
            outcomes.Add(await svc.Verify.RunCommandAsync(runId, "integration tests", suite.Item, integration, timeout, ct, suite: true));
        else
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "no_suite",
                payload: JsonSerializer.Serialize(new { reason = "no integration.testCommand and no test project in the repo" }), ct: ct);

        outcomes.AddRange(await PObserveRun.RunAsync(svc, runId, svc.LoadHandover(runId), integration, timeout, ct));

        if (!svc.LoadHandover(runId).AcceptanceSpecs.IsEmpty)
            outcomes.Add(await AcceptanceAsync(runId, integration, ct));

        uiOutcomes = await UiChecksAsync(runId, integration, timeout, ct);
        outcomes.AddRange(uiOutcomes);

        // The generated API tests judge the serving repos after their own suites; nothing to do when none were seeded.
        if (!svc.LoadHandover(runId).ApiScenarios.IsEmpty)
            outcomes.AddRange(await new ApiScenarioCheck(svc).RunAsync(runId, svc.LoadHandover(runId), svc.LoadValidatedPlan(runId).Plan.Tasks, ct));

        if (s.TokenLintCommand is not null && FSharpOption<string>.get_IsSome(svc.LoadHandover(runId).DesignTokens))
            outcomes.Add(await TokenLintAsync(runId, integration, ct));

        await DecisionChecksAsync(runId, outcomes, timeout, ct);

        // After both repos' own checks: the contract between them.
        if (split && s.Contract is { } contract && svc.RepoGits.TryGetValue("Api", out var apiGit) && svc.RepoGits.TryGetValue("Ui", out var uiWs))
            outcomes.AddRange(await ContractGate.RunAsync(svc.Verify, contract, runId,
                apiGit.IntegrationPath(runId), uiWs.IntegrationPath(runId), timeout, ct));

        return (outcomes, uiOutcomes);
    }

    /// Each built unit's tasks' verify entries once more on the integrated branch. Only a change handover has units; others return none.
    private async Task<List<VerifyOutcome>> UnitGatesAsync(string runId, string integration, CancellationToken ct)
    {
        var outcomes = new List<VerifyOutcome>();
        var handover = svc.LoadHandover(runId);
        if (handover.Units.IsEmpty) return outcomes;
        var built = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct)) built.Add(e);
        var gates = UnitReport.Gates(built);
        foreach (var task in svc.LoadValidatedPlan(runId).Plan.Tasks.Where(t => t.Unit is { } u && gates.ContainsKey(u.Value)))
            outcomes.AddRange(await svc.Verify.RunTaskAsync(runId, "integration", task, 1, integration, ct, stage: "unit_regate"));
        return outcomes;
    }

    /// The full check as one callable operation (checkpoint, resume and the PR gate call it): outcomes of every check, failures included.
    public static async Task<List<VerifyOutcome>> RunFullCheckAsync(FactoryServices svc, string runId, string integrationPath, CancellationToken ct) =>
        (svc.Sandboxes is GatedSandboxFactory gated
            ? await gated.Gate.HoldMachineAsync(() => new IntegrationVerifyExecutor(svc).FullCheckAsync(runId, integrationPath, ct), ct)
            : await new IntegrationVerifyExecutor(svc).FullCheckAsync(runId, integrationPath, ct)).Outcomes;

    /// One repo's full suite in its own integration checkout: that repo's `integration.testCommand`, else discovered.
    private async Task RepoSuiteAsync(string runId, string repo, GitWorkspace git, List<VerifyOutcome> outcomes, TimeSpan timeout, CancellationToken ct)
    {
        var dir = git.IntegrationPath(runId);
        var command = IntegrationPolicyFile.TestCommand(git.RepoPath) ?? Environment.GetEnvironmentVariable("FACTORY_INTEGRATION_TEST_CMD");
        if (SuiteDiscovery.Plan(command, dir) is SuitePlan.Command suite)
            outcomes.Add(await svc.Verify.RunCommandAsync(runId, $"integration tests ({repo})", suite.Item, dir, timeout, ct, suite: true));
        else
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "no_suite",
                payload: JsonSerializer.Serialize(new { repo, reason = "no integration.testCommand and no test project in the repo" }), ct: ct);
    }

    /// The frozen acceptance specs are not the coding agent's to touch: any difference from the
    /// handover's hashes is a hard fail, ledgered, before anything else runs. Null means they are unchanged.
    private async Task<RunFinished?> FrozenSpecsChangedAsync(string runId, string integration, FSharpList<AcceptanceSpec> frozen, Git.GitWorkspace git, CancellationToken ct)
    {
        if (frozen.IsEmpty) return null;
        // Specs an earlier feature merged are on the run's base commit and not in this handover: unchanged, they are not drift.
        var onBase = ListModule.OfSeq((await git.AcceptanceOnBaseAsync(runId, svc.Settings.BaseBranch, ct)).Select(f => Tuple.Create(f.Path, f.Hash)));
        var drift = AcceptanceSpecs.driftFromBase(frozen, onBase, ListModule.OfSeq(AcceptanceFiles.Hashes(integration).Select(h => Tuple.Create(h.Path, h.Hash))));
        if (drift.IsEmpty) return null;
        var lines = drift.Select(AcceptanceSpecs.describe).ToList();
        await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "acceptance_specs_modified",
            payload: JsonSerializer.Serialize(new { drift = lines }), ct: ct);
        return new RunFinished(runId, "integration_failed",
            "The frozen acceptance specs changed after the handover was frozen:\n" + string.Join("\n", lines.Select(l => "- " + l)));
    }

    private async Task<List<VerifyOutcome>> UiChecksAsync(string runId, string integration, TimeSpan timeout, CancellationToken ct)
    {
        var handover = svc.LoadHandover(runId);
        if (handover.Ui.IsEmpty) return [];
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        return await new UiPageCheck(svc.Ledger, svc.Sandboxes, svc.Settings.UiCommand, writesResult: false, runDir: svc.Settings.RunDir(runId), registry: svc.Settings.RegistryRead)
            .RunAsync(runId, handover, svc.LoadValidatedPlan(runId).Plan.Tasks, git, integration, timeout, ct);
    }

    private async Task UiMutantsAsync(string runId, TimeSpan timeout, CancellationToken ct)
    {
        var handover = svc.LoadHandover(runId);
        if (handover.Ui.IsEmpty) return;
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        try { await new UiMutantCheck(svc.Ledger, svc.Sandboxes, UiPageCheck.JsonOnly(svc.Settings.UiCommand), svc.Settings.UiMutantsMax).RunAsync(runId, handover, handover.DesignTokens, git, timeout, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await svc.LogAsync(runId, "ui_mutants", LedgerKinds.Verify, outcome: "could_not_run",
                payload: JsonSerializer.Serialize(new { reason = e.Message }), ct: ct);
        }
    }

    private async Task<HoldoutRun> HoldoutAsync(string runId, string integration, TimeSpan timeout, CancellationToken ct)
    {
        var handover = svc.LoadHandover(runId);
        if (handover.Ui.IsEmpty) return new HoldoutRun([], []);
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var tasks = svc.LoadValidatedPlan(runId).Plan.Tasks;
        var page = await new UiHoldoutCheck(svc.Ledger, svc.Sandboxes, svc.Settings.RegistryRead, svc.Settings.UiHoldoutCommand)
            .RunAsync(runId, handover, tasks, git, timeout, ct);
        // The acceptance cases marked holdout: generated by designc, judged in their own scratch copy.
        var acceptance = await new UiAcceptanceHoldout(svc, svc.Settings.DesigncDir).RunAsync(runId, handover, tasks, git, timeout, ct);
        page.Outcomes.AddRange(acceptance.Outcomes);
        foreach (var (screen, outcome) in acceptance.Screens)
        {
            var rank = (string o) => o == "fail" ? 3 : o == "could_not_run" ? 2 : o == "pass" ? 1 : 0;
            if (!page.Screens.TryGetValue(screen, out var had) || rank(outcome) > rank(had)) page.Screens[screen] = outcome;
        }
        return page;
    }

    /// One `ui_result` per screen, after the holdout: fail when the ui: check or the holdout failed, could_not_run when either could not run,
    /// pass only when ui: and the holdout (or no holdout was frozen) both passed. A holdout that did not run (other checks failed first) adds nothing.
    private async Task WriteUiResultsAsync(string runId, string integration, List<VerifyOutcome> uiOutcomes, HoldoutRun? holdout, CancellationToken ct)
    {
        var handover = svc.LoadHandover(runId);
        if (handover.Ui.IsEmpty) return;
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var commit = await git.HeadAsync(integration, ct);
        var page = new UiPageCheck(svc.Ledger, svc.Sandboxes, svc.Settings.UiCommand, writesResult: false);
        foreach (var screen in UiOverlay.pages(handover.Ui))
        {
            var uiExit = uiOutcomes.FirstOrDefault(o => o.Name == "ui:" + screen.Screen)?.ExitCode ?? 0;
            var h = holdout is not null && holdout.Screens.TryGetValue(screen.Screen, out var r) ? r : "pass";
            var outcome = uiExit == 1 || h == "fail" ? "fail" : uiExit != 0 || h == "could_not_run" ? "could_not_run" : "pass";
            await page.WriteResultAsync(runId, screen.Screen, commit, outcome, handover, ct);
        }
    }

    /// The approved pictures, specs, manifests, templates, page tests, Vitest config and preview helper are the Factory's: any difference from what
    /// was seeded fails the run before a check runs, and every screen is judged failed. Null means nothing moved (or nothing was seeded).
    private async Task<RunFinished?> UiBaselinesChangedAsync(string runId, string integration, CancellationToken ct)
    {
        var drift = await UiContractSeed.DriftAsync(integration, svc.Settings.RunDir(runId), ct);
        if (drift.Count == 0) return null;
        await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "ui_baselines_modified",
            payload: JsonSerializer.Serialize(new { drift }), ct: ct);
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var commit = await git.HeadAsync(integration, ct);
        foreach (var screen in UiOverlay.pages(svc.LoadHandover(runId).Ui))
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.UiResult, outcome: "fail",
                payload: JsonSerializer.Serialize(new { screen = screen.Screen, commit, outcome = "fail" }), ct: ct);
        return new RunFinished(runId, "integration_failed",
            "The approved UI files changed after they were seeded:\n" + string.Join("\n", drift.Select(l => "- " + l)));
    }

    /// The generated contract code is the Factory's: any file under generated/contracts/ (csharp and ts) that differs from what was seeded (or is new) fails the run.
    private async Task<RunFinished?> GeneratedCodeChangedAsync(string runId, CancellationToken ct)
    {
        var drift = CodegenPhase.Drift(svc, runId);
        if (drift.Count == 0) return null;
        foreach (var (repo, lines) in drift)
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "generated_code_modified",
                payload: JsonSerializer.Serialize(new { repo, drift = lines }), ct: ct);
        return new RunFinished(runId, "integration_failed",
            "Generated code changed after it was seeded:\n" + string.Join("\n", drift.SelectMany(d => d.Drift.Select(l => "- " + (svc.IsSplit ? d.Repo + ": " : "") + l))));
    }

    /// The decisions' checks run against the registry; `p check` needs the registry's P sources compiled once, in the
    /// sandbox, in a scratch copy. A missing registry skips them and says so.
    private async Task DecisionChecksAsync(string runId, List<VerifyOutcome> outcomes, TimeSpan timeout, CancellationToken ct)
    {
        var s = svc.Settings;
        if (Directory.Exists(s.RegistryRead))
        {
            var decisions = svc.LoadHandover(runId).Decisions;
            // `p check` runs a compiled model and the registry holds sources: compile each project once, in the sandbox, in its own
            // folder of a scratch copy. Any project that fails to compile fails the run; its checks then run against the registry as before.
            string? pModel = null;
            IReadOnlyList<PModel.Project> pProjects = [];
            if (decisions.Any(d => d.Checks.Any(c => c.Kind == "p"))
                && PModel.Prepare(s.RegistryRead, Path.Combine(s.RunDir(runId), "p-model")) is { } prepared)
            {
                pProjects = PModel.Projects(prepared);
                var allCompiled = true;
                foreach (var step in PModel.CompileSteps(prepared, pProjects))
                {
                    var compiled = await svc.Verify.RunCommandAsync(runId, step.Name, step.Command, step.WorkDir, timeout, ct);
                    outcomes.Add(compiled);
                    allCompiled &= compiled.ExitCode == 0;
                }
                if (allCompiled) pModel = prepared;
            }
            foreach (var d in decisions)
                foreach (var check in d.Checks)
                {
                    if (check.Kind == "p" && pModel is not null)
                    {
                        // One outcome per project the check runs in (each names its project); any failure fails the check.
                        foreach (var step in PModel.CheckSteps(pModel, pProjects, check.Run, $"{d.Id.Value} [{check.Kind}]"))
                            outcomes.Add(await svc.Verify.RunCommandAsync(runId, step.Name, step.Command, step.WorkDir, timeout, ct, d.Id.Value));
                    }
                    else
                        outcomes.Add(await svc.Verify.RunCommandAsync(runId, $"{d.Id.Value} [{check.Kind}]", check.Run, s.RegistryRead, timeout, ct, d.Id.Value));
                }
        }
        else
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "skipped_decision_checks",
                payload: JsonSerializer.Serialize(new { reason = $"registry not found at {s.RegistryPath}" }), ct: ct);
    }

    /// When every failure is the sandbox's, nothing ran against the code: the run is unrunnable, not failed.
    static RunFinished IntegrationVerdict(string runId, List<VerifyOutcome> failed) =>
        IntegrationRun.classify(Core.ToList(failed)) is IntegrationReading.Unrunnable u
            ? new RunFinished(runId, "integration_unrunnable",
                $"The sandbox could not run {string.Join(", ", u.checks)}, so nothing ran against the code. " +
                "Fix the runner image, or name the repo's suite in integration.testCommand in .factory/policy.yaml, then resume with --run-id.\n\n" + Briefs.Failures(failed))
            : new RunFinished(runId, "integration_failed", Briefs.Failures(failed));

    /// The handover's frozen design tokens must be well formed and keep text at or above the minimum; then the
    /// raw-value lint runs over the integrated worktree. Each violation is a TranslationError on the
    /// tasks whose `writes` cover the file, ledgered as token_lint_violation per task.
    private async Task<VerifyOutcome> TokenLintAsync(string runId, string integration, CancellationToken ct)
    {
        var tokens = DesignTokens.parse(svc.LoadHandover(runId).DesignTokens.Value);
        var problems = new List<string>();
        if (tokens.IsError) problems.AddRange(tokens.ErrorValue);
        else problems.AddRange(DesignTokens.belowMinimumText(tokens.ResultValue)
            .Select(t => $"{t.Name} is {t.Value}, below the {DesignTokens.minimumTextPx}px minimum text size"));
        if (problems.Count > 0)
        {
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "design_tokens_invalid",
                payload: JsonSerializer.Serialize(new { problems }), ct: ct);
            return new VerifyOutcome("design tokens", 1, 0, string.Join("\n", problems));
        }

        var (outcome, violations) = await svc.Verify.TokenLintAsync(runId, svc.Settings.TokenLintCommand!, integration, ct);
        if (violations.Count == 0) return outcome;

        var tasks = svc.LoadValidatedPlan(runId).Plan.Tasks;
        var (errors, orphans) = TokenLint.translationErrors(tasks, ListModule.OfSeq(violations));
        var lines = new List<string>();
        foreach (var e in errors) lines.Add($"raw values in files written by task {e.Item.Value}");
        foreach (var o in orphans) lines.Add($"{o} has raw values but no task writes it");
        foreach (var v in violations)
            foreach (var task in tasks.Where(t => t.Writes.Any(w => PathPatternModule.matches(w, v.File))))
                await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "integration_verify", LedgerKinds.TokenLintViolation,
                    TaskId: task.Id.Value, Outcome: "failed",
                    Payload: JsonSerializer.Serialize(new { file = v.File, line = v.Line, rule = v.Rule, text = v.Text })), ct);
        return new VerifyOutcome(outcome.Name, outcome.ExitCode, outcome.DurationMs,
            string.Join("\n", lines) + "\n\n" + string.Join("\n", violations.Select(v => $"{v.File}:{v.Line} {v.Rule}: {v.Text}")));
    }

    /// Runs the frozen specs and maps each failing one to the tasks that change its element
    /// (TranslationError of TaskId), ledgered as ui_acceptance_failed per task.
    private async Task<VerifyOutcome> AcceptanceAsync(string runId, string integration, CancellationToken ct)
    {
        var handover = svc.LoadHandover(runId);
        var finalTests = new List<Factory.Harness.Verify.PlaywrightReport.TestResult>();
        var (outcome, failures, _) = await svc.Verify.AcceptanceAsync(runId, svc.Settings.AcceptanceCommand, integration,
            handover.AcceptanceSpecs.Select(a => a.Path).ToList(), ct, tests: finalTests);
        await AcceptanceBaseline.CompareAsync(svc, runId, handover, finalTests, ct); // "still works": passed before this run too
        if (failures.Count == 0) return outcome;

        var commit = await svc.Git.HeadAsync(integration, ct);
        var tasks = svc.LoadValidatedPlan(runId).Plan.Tasks;
        var lines = new List<string>();
        foreach (var f in failures)
        {
            var failure = AcceptanceSpecs.failure(handover.Elements, f.File);
            if (failure is null || !FSharpOption<SpecFailure>.get_IsSome(failure)) { lines.Add($"{f.File} failed (not an acceptance spec path)"); continue; }
            var spec = failure.Value;
            var element = FSharpOption<ElementSpec>.get_IsSome(spec.Element) ? spec.Element.Value.Id.Value : null;
            var blamed = AcceptanceSpecs.translationErrors(tasks, spec).Select(e => e.Item.Value).ToList();
            lines.Add($"{f.File} (acceptance {spec.Ac}{(element is null ? "" : $" on {element}")}) failed; " +
                      (blamed.Count == 0 ? "no task changes its element" : "tasks: " + string.Join(", ", blamed)));
            foreach (var task in blamed)
                await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "integration_verify", LedgerKinds.UiAcceptanceFailed,
                    TaskId: task, Element: element, Outcome: "failed",
                    Payload: JsonSerializer.Serialize(new { ac = spec.Ac, spec = f.File, commit, trace = f.Trace })), ct);
        }
        return new VerifyOutcome(outcome.Name, outcome.ExitCode, outcome.DurationMs, string.Join("\n", lines) + "\n\n" + outcome.OutputTail);
    }

    /// Black-box QA over the integrated result. Null means it may merge (no QA configured, or nothing found). A QA
    /// that never finished is no evidence either way, so it ends the run as an environment problem, not as a pass.
    private async Task<RunFinished?> QaAsync(string runId, string integration, CancellationToken ct)
    {
        if (svc.Qa is not { } qa) return null;
        var run = await qa.RunAsync(runId, integration, ct);
        if (run.TimedOut)
        {
            await svc.LogAsync(runId, "qa", LedgerKinds.Verify, "timeout", ct: ct);
            return new RunFinished(runId, "qa_unrunnable", "QA did not finish (environment or tests timed out), so it says nothing about the integrated result.");
        }
        var findings = Qa.judge(Core.ToList(run.Requirements), Core.ToList(run.Tests));
        await svc.LogAsync(runId, "qa", LedgerKinds.Verify, findings.IsEmpty ? "passed" : "failed",
            JsonSerializer.Serialize(new { requirements = run.Requirements, tests = run.Tests.Count, findings = findings.Select(f => f.ToString()) }), ct: ct);
        return findings.IsEmpty ? null : new RunFinished(runId, "qa_failed", QaGate.Brief(findings));
    }
}

/// Opens the PR and applies the merge policy (decided in F#). Any block ends the run unmerged in
/// every mode; otherwise merge-now enables GitHub auto-merge and higher tiers wait on the
/// merge-approval port.
internal sealed class MergeExecutor(FactoryServices svc) : Executor("Merge")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<IntegrationVerified>(HandleVerifiedAsync)
            .AddHandler<MergeApprovalResponse>(HandleApprovalAsync))
        .SendsMessage<MergeApprovalRequest>()
        .SendsMessage<RunFinished>();

    /// Sends the run's final result. From here the result wins: a stop held for the merge is dropped (RunGuard.Complete), not applied after it.
    private static ValueTask Final(IWorkflowContext context, RunFinished end, CancellationToken cancellationToken)
    {
        RunGuard.Complete(end.RunId);
        return context.SendMessageAsync(end, cancellationToken: cancellationToken);
    }

    /// Opening the PR and merging is not cut by a stop request: it is held until this handler is done (RunGuard), so nothing is left half-merged.
    private async ValueTask HandleVerifiedAsync(IntegrationVerified msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        using var noStopMidMerge = RunGuard.Critical(msg.RunId);
        await MergeVerifiedAsync(msg, context, cancellationToken);
    }

    private async ValueTask MergeVerifiedAsync(IntegrationVerified msg, IWorkflowContext context, CancellationToken cancellationToken)
    {
        var s = svc.Settings;
        await svc.StageAsync(msg.RunId, "merge", "opening the pull request and applying the merge policy", ct: cancellationToken);
        // Registry main moved past the approved design (someone else's design merged): no code PR until the design is brought up to date.
        if (RegistryApproval.Recorded(s.RunDir(msg.RunId)) is { } approved
            && await RegistryApproval.DriftAsync(s.RegistryPath, approved.Commit, cancellationToken) is { Count: > 0 } drift)
        {
            var text = Checkpoint.DriftMessage(msg.RunId, approved.Change, drift);
            await Checkpoint.LogAsync(svc, msg.RunId, "drift", approved.Change, text, commits: drift, ct: cancellationToken);
            await Final(context, new RunFinished(msg.RunId, Checkpoint.DriftStatus, text), cancellationToken: cancellationToken);
            return;
        }
        var handover = svc.LoadHandover(msg.RunId);
        var dispatch = svc.LoadDispatch(msg.RunId);
        var teams = dispatch.Waves.SelectMany(w => w.Teams).ToList();
        var (lines, files) = await DiffStatsAsync(msg.RunId, cancellationToken);

        var policy = s.MergePolicy ?? Core.DefaultMergePolicy;
        var verdict = Core.DecideMerge(policy, new MergeInput(Core.ToList(teams), handover, lines, Core.ToList(files)));
        // Manual checks a person recorded with `factory-s2 verify` (done or deferred) clear their blocks in any mode.
        var manual = Core.ToList(await ManualChecks.ReadAsync(svc.Ledger, msg.RunId, cancellationToken));
        verdict = Merge.recordManual(policy.Enforcement, manual, verdict);
        var deferred = ManualChecks.Deferred(policy.Enforcement, manual);

        var branch = GitWorkspace.IntegrationBranch(msg.RunId);
        var extras = await UnitSectionAsync(msg.RunId, handover, cancellationToken) + await ReviewSectionAsync(msg.RunId, cancellationToken) + await InstallScriptsSectionAsync(msg.RunId, cancellationToken) + await QualitySectionAsync(msg.RunId, cancellationToken) + await UiSkippedSectionAsync(msg.RunId, cancellationToken) + await FlakySectionAsync(msg.RunId, cancellationToken) + await AcceptanceBaseline.SectionAsync(svc, msg.RunId, cancellationToken) + await AnsweredQuestions.SectionAsync(svc, msg.RunId, cancellationToken);
        IReadOnlyList<SplitMerge.RepoPr> prs = [];
        string url;
        if (svc.IsSplit)
        {
            var order = SplitMerge.Order(svc.RepoGits.Keys);
            var note = "\n" + SplitMerge.MergeOrderNote(order, msg.RunId);
            prs = await SplitMerge.OpenAsync(order, msg.RunId, s.BaseBranch, svc.PullRequestsFor,
                repo => $"{UnitReport.Title(handover, teams.Sum(t => t.Tasks.Length))} ({repo})",
                repo => PullRequestBody(msg.RunId, handover, teams, verdict, deferred, lines, extras + note), cancellationToken,
                push: repo => svc.PullRequestsFor(repo) is GhCliPullRequests or AzCliPullRequests ? svc.RepoGits[repo].PushAsync(branch, cancellationToken) : Task.CompletedTask);
            url = prs[0].Url;
        }
        else
        {
            if (svc.PullRequests is GhCliPullRequests or AzCliPullRequests) await svc.Git.PushAsync(branch, cancellationToken);
            url = await svc.PullRequests.EnsurePullRequestAsync(branch, s.BaseBranch,
                UnitReport.Title(handover, teams.Sum(t => t.Tasks.Length)), PullRequestBody(msg.RunId, handover, teams, verdict, deferred, lines, extras), cancellationToken);
        }

        // Tiered mode on a PR host: allow-listed comments record manual checks and approvals.
        var github = (svc.IsSplit ? svc.PullRequestsFor(prs[0].Repo) : svc.PullRequests) as IApprovalComments;
        var approvers = policy.Enforcement is MergeEnforcement.Tiered t ? t.approvers : ListModule.Empty<string>();
        var comments = github is not null && policy.Enforcement.IsTiered ? await github.CommentsAsync(url, cancellationToken) : [];
        verdict = Core.RecordVerified(approvers, comments, verdict);
        var action = Core.MergeActionFor(policy, verdict);
        var blocks = verdict.Blocks.Select(Core.DescribeBlock).ToArray();

        await svc.LogAsync(msg.RunId, "merge", LedgerKinds.Merge, outcome: action.IsBlocked ? "blocked" : verdict.Tier.ToString(),
            payload: JsonSerializer.Serialize(new { url, tier = verdict.Tier.ToString(), verdict.Reasons, blocks, deferred, lines, files = files.Count }),
            ct: cancellationToken);

        // A split run ends at its PRs whatever the tier: a person merges them, Api first. Blocks and manual waits still end as they would.
        if (svc.IsSplit && !action.IsBlocked)
        {
            await Final(context, SplitMerge.Finished(msg.RunId, prs), cancellationToken);
            return;
        }
        await ApplyMergeActionAsync(msg.RunId, action, verdict, github, comments, url, branch, teams, context, cancellationToken);
    }

    /// Lines and files changed against the base, summed over every repo of a split run.
    private async Task<(int Lines, List<string> Files)> DiffStatsAsync(string runId, CancellationToken ct)
    {
        if (!svc.IsSplit) return await WithoutSeededFilesAsync(runId, svc.Git, await svc.Git.DiffStatsAsync(runId, svc.Settings.BaseBranch, ct), ct, repo: ".");
        var lines = 0;
        var files = new List<string>();
        foreach (var repo in SplitMerge.Order(svc.RepoGits.Keys))
        {
            var (l, f) = await WithoutSeededFilesAsync(runId, svc.RepoGits[repo], await svc.RepoGits[repo].DiffStatsAsync(runId, svc.Settings.BaseBranch, ct), ct, isUiRepo: repo == "Ui", repo: repo);
            lines += l;
            files.AddRange(f);
        }
        return (lines, files);
    }

    /// The seeded ui-contract and generated-contract files sit under protected paths, but they are the Factory's own: a file whose bytes
    /// still equal the baseline recorded at seeding (the same one integration verify's drift check compares) is not a change to judge.
    /// Anything else stays.
    private async Task<(int Lines, List<string> Files)> WithoutSeededFilesAsync(string runId, GitWorkspace git,
        (int Lines, List<string> Files) diff, CancellationToken ct, string repo, bool isUiRepo = true)
    {
        if (diff.Files.Count == 0) return diff;
        var integration = git.IntegrationPath(runId);
        var seeded = isUiRepo ? await UiContractSeed.UnchangedSeededAsync(integration, svc.Settings.RunDir(runId), ct) : [];
        seeded.UnionWith(CodegenPhase.UnchangedSeeded(integration, svc.Settings.RunDir(runId), repo));
        if (isUiRepo) seeded.UnionWith(AcceptanceSeed.UnchangedSeeded(integration, svc.LoadHandover(runId)));
        return (diff.Lines, diff.Files.Where(f => !seeded.Contains(f)).ToList());
    }

    /// Carries out what the merge policy decided: stop at the PR, park, block, wait for approval, merge now or enable auto-merge.
    private async Task ApplyMergeActionAsync(string runId, MergeAction action, MergeVerdict verdict, IApprovalComments? github,
        IReadOnlyList<PrComment> comments, string url, string branch, List<Team> teams, IWorkflowContext context, CancellationToken cancellationToken)
    {
        var s = svc.Settings;
        var blocks = verdict.Blocks.Select(Core.DescribeBlock).ToArray();
        switch (action)
        {
            case { IsOpenForReview: true }:
                // The factory never merges in review mode: the run ends at the PR and a person merges it.
                await Final(context, new RunFinished(runId, "ready_for_review",
                    svc.PullRequests is DryRunPullRequests ? $"merge {branch} into {s.BaseBranch} yourself ({url})" : url), cancellationToken: cancellationToken);
                break;
            case MergeAction.Blocked when verdict.Blocks.All(b => b.IsManualVerifyPending):
                // Nothing failed: the run waits on a person doing a check, so it parks and says how to record it.
                await Final(context, new RunFinished(runId, "parked", ManualWait(runId, teams, verdict.Blocks)), cancellationToken: cancellationToken);
                break;
            case MergeAction.Blocked:
                await Final(context, new RunFinished(runId, "merge_blocked", string.Join("\n", blocks)), cancellationToken: cancellationToken);
                break;
            case MergeAction.AwaitApproval approval when github is not null:
                // An approval names the commit it was given for. The PR on the host is what gets merged, so its head must be the
                // integration head the Factory pushed; a push straight to the PR branch parks the run for a person.
                var head = await svc.Git.HeadAsync(svc.Git.IntegrationPath(runId), cancellationToken);
                var prHead = await github.HeadAsync(url, cancellationToken);
                if (!string.Equals(prHead, head, StringComparison.OrdinalIgnoreCase))
                {
                    await Final(context, new RunFinished(runId, "parked",
                        $"pr_head_moved {url}: the PR branch is at {prHead} but the Factory pushed {head}. Someone pushed commits the Factory did not make (or GitHub is still catching up after our push); " +
                        "no approval counts until a person looks. Review the PR, then re-run with --run-id once it is settled."), cancellationToken: cancellationToken);
                    break;
                }
                string[] by;
                var singleOperator = false;
                if (github is IPolicyApprovals policies)
                {
                    // Azure DevOps: its branch policies are the approval, at the head the Factory built (checked above). No allow-list.
                    var p = await policies.ApprovedPerPolicyAsync(url, cancellationToken);
                    if (!p.Approved)
                    {
                        await Final(context, new RunFinished(runId, "parked",
                            p.PolicyMissing ? $"policy_missing {url}: {p.Why}" : $"{WaitAdvice.ApprovalOutcome} {url}: Azure DevOps policies are not satisfied at {head}: {p.Why}. Approve the PR on Azure DevOps, then re-run with --run-id."), cancellationToken: cancellationToken);
                        break;
                    }
                    by = ["azure devops policy"];
                }
                else
                {
                    var a = Core.Approvals(approval.tier, approval.approvers, head, comments);
                    if (!a.Approved)
                    {
                        var stale = a.Stale > 0 ? $"; {a.Stale} earlier /approve named another commit, so it no longer counts" : "";
                        await Final(context, new RunFinished(runId, "parked",
                            $"{WaitAdvice.ApprovalOutcome} {url} ({a.Missing} more /approve from {string.Join(", ", approval.approvers)}{stale}). Comment on the PR: {Core.ApproveLine(head)}"), cancellationToken: cancellationToken);
                        break;
                    }
                    by = [.. a.By];
                    singleOperator = a.SingleOperator;
                }
                try { await github.MergeAsync(url, head, cancellationToken); }
                catch (InvalidOperationException e)
                {
                    // The host refused: usually the head moved between the check and the merge. Nothing merged.
                    await Final(context, new RunFinished(runId, "parked",
                        $"merge_refused {url}: the host would not merge commit {head} (the PR head probably moved after approval, or a required check is pending). Nothing was merged. Look at the PR and re-run with --run-id. {e.Message}"), cancellationToken: cancellationToken);
                    break;
                }
                if (RegistryApproval.Recorded(s.RunDir(runId)) is { } registry)
                {
                    // A change run: the code is merged, now the registry PR at the approved commit. One `merged` row carries both.
                    var code = new CodeMerge(url, head, by, singleOperator, registry.Commit);
                    await PairedMerge.RecordCodeMergedAsync(svc, runId, code, cancellationToken);
                    await Final(context, await PairedMerge.FinishAsync(svc, runId, registry, code, cancellationToken), cancellationToken);
                    break;
                }
                await svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: "merged",
                    payload: JsonSerializer.Serialize(new { url, head, by, single_operator = singleOperator }), ct: cancellationToken);
                await Final(context, new RunFinished(runId, "merged", string.Join(", ", by)), cancellationToken: cancellationToken);
                break;
            case MergeAction.AwaitApproval approval: // no PR host to read: ask a human
                await context.SendMessageAsync(new MergeApprovalRequest(runId, url, approval.tier.ToString(), verdict.Reasons.ToArray()),
                    cancellationToken: cancellationToken);
                break;
            case { IsMergeNow: true } when svc.PullRequests is DryRunPullRequests:
                // No PR host can merge: a person merges the branch and says so, so the run never claims a merge that did not happen.
                await context.SendMessageAsync(new MergeApprovalRequest(runId, url, verdict.Tier.ToString(),
                    [$"no pull request host: merge {branch} into {s.BaseBranch} yourself", .. verdict.Reasons]), cancellationToken: cancellationToken);
                break;
            case { IsMergeNow: true } when RegistryApproval.Recorded(s.RunDir(runId)) is not null:
                // Host auto-merge completes the code PR later, unpinned and without the registry PR: a change run ships both together or neither.
                await Final(context, new RunFinished(runId, "parked",
                    $"auto_merge_refused {url}: a change run completes its code PR and its registry PR together, each pinned to the commit that was approved, and host auto-merge cannot do that. " +
                    "Nothing was merged. Use a tiered merge policy (Merge.enforcement tiered in .factory/policy.yaml) and re-run with --run-id."), cancellationToken: cancellationToken);
                break;
            default: // MergeNow
                // Host auto-merge completes later, so it is pinned to the commit the Factory evaluated (the head it pushed). If the PR branch
                // is somewhere else, a push got in after the decision and the gates never saw it: no auto-merge, a person looks.
                var autoHead = await svc.Git.HeadAsync(svc.Git.IntegrationPath(runId), cancellationToken);
                if (github is not null && await github.HeadAsync(url, cancellationToken) is var seen && !string.Equals(seen, autoHead, StringComparison.OrdinalIgnoreCase))
                {
                    await Final(context, new RunFinished(runId, "parked",
                        $"pr_head_moved {url}: the PR branch is at {seen} but the Factory pushed {autoHead}. Someone pushed commits the Factory did not make (or GitHub is still catching up after our push); " +
                        "auto-merge was not enabled. Review the PR, then re-run with --run-id once it is settled."), cancellationToken: cancellationToken);
                    break;
                }
                await svc.PullRequests.EnableAutoMergeAsync(url, autoHead, cancellationToken);
                await Final(context, new RunFinished(runId, "auto_merge_enabled", url), cancellationToken: cancellationToken);
                break;
        }
    }

    /// "waiting on a manual check: T-001: name (instructions)" per pending check, then the command that records one.
    private string ManualWait(string runId, IEnumerable<Team> teams, IEnumerable<MergeBlock> pending)
    {
        var instructions = teams.SelectMany(t => t.Tasks).SelectMany(t => t.Verify.OfType<VerifyEntry.Manual>()
            .Select(m => ($"{t.Id.Value}: {m.Item.Name}", m.Item.Instructions))).ToDictionary(x => x.Item1, x => x.Instructions);
        var checks = pending.OfType<MergeBlock.ManualVerifyPending>().Select(b => b.check).ToList();
        var lines = checks.Select(c => $"{WaitAdvice.ManualPrefix}{c} ({instructions.GetValueOrDefault(c, "no instructions")})");
        return string.Join("\n", lines) +
            $"\nRecord it with: {WaitAdvice.RecordCheckCommand(svc.Settings.RepoPath, runId, checks[0])}, then run again with --run-id {runId}";
    }

    private async ValueTask HandleApprovalAsync(MergeApprovalResponse msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        if (msg.NoAnswer)
        {
            // Nobody could be asked: the build is done and passed, so the run parks and says how to answer (never a merge, never a failure).
            await Final(context, await MergeWait.ParkAsync(svc, msg.RunId, cancellationToken), cancellationToken);
            return;
        }
        using var noStopMidMerge = RunGuard.Critical(msg.RunId);
        await svc.LogAsync(msg.RunId, "merge", LedgerKinds.Merge, outcome: msg.Merged ? "merged" : "not_merged",
            payload: JsonSerializer.Serialize(new { msg.ApprovedBy }), ct: cancellationToken);
        await Final(context, new RunFinished(msg.RunId, msg.Merged ? "merged" : "not_merged", msg.ApprovedBy ?? ""),
            cancellationToken: cancellationToken);
    }

    /// The per-unit table (a change handover only), from the unit_gate rows each unit left at the end of its tasks.
    private async Task<string> UnitSectionAsync(string runId, Handover handover, CancellationToken ct)
    {
        if (handover.Units.IsEmpty) return "";
        return "\n" + await UnitReport.SectionAsync(svc.Ledger, runId, handover, ct);
    }

    private async Task<string> QualitySectionAsync(string runId, CancellationToken ct)
    {
        var rows = new List<QualityRow>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e is { Kind: LedgerKinds.Verify, Stage: "quality" or "mutation" or "depth", TaskId: not null, Outcome: not null, Payload: not null })
                rows.Add(new QualityRow(e.Stage, e.TaskId, e.Outcome, e.Payload));
        return QualityReport.Section(rows) is { } section ? "\n" + section : "";
    }

    private async Task<string> FlakySectionAsync(string runId, CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Stage == FlakeRerun.Stage) rows.Add(e);
        return FlakeRerun.Section(rows) is { } section ? "\n" + section : "";
    }

    private async Task<string> UiSkippedSectionAsync(string runId, CancellationToken ct)
    {
        var rows = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.UiSkipped) rows.Add(e);
        return HandoverChecks.UiSkippedSection(rows) is { } section ? "\n" + section : "";
    }

    private async Task<string> InstallScriptsSectionAsync(string runId, CancellationToken ct)
    {
        var rows = new List<string>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Stage == "restore" && e.Payload is not null) rows.Add(e.Payload);
        return InstallScriptReport.Section(rows) is { } section ? "\n" + section : "";
    }

    /// Who reviewed (and whether they were independent of the implementer), the advice that never
    /// blocked, and any findings a designer let through at the round limit.
    private async Task<string> ReviewSectionAsync(string runId, CancellationToken ct)
    {
        var advice = new List<string>();
        var accepted = new List<string>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
        {
            if (e.Kind != LedgerKinds.Review || e.Payload is null) continue;
            var detail = JsonDocument.Parse(e.Payload).RootElement.GetProperty("detail");
            if (e.Outcome == "passed")
                advice.AddRange(detail.GetProperty("advisory").EnumerateArray().Select(f => Describe(e.TaskId, f)));
            else if (e.Outcome == "accepted")
                accepted.AddRange(detail.GetProperty("accepted").EnumerateArray().Select(f => Describe(e.TaskId, f)));
        }

        var sb = new StringBuilder("### Review\n");
        sb.AppendLine(svc.Reviewer.Independence.IsSameFamily
            ? "**Reviewed by the same model family as the implementer** (`independence: same-family`): not an independent check."
            : "Reviewed by a model family independent of the implementer (`independence: independent`).");
        if (advice.Count > 0) { sb.AppendLine().AppendLine("Advice (never blocked):"); foreach (var a in advice) sb.AppendLine($"- {a}"); }
        if (accepted.Count > 0) { sb.AppendLine().AppendLine("Accepted by a designer with these findings open:"); foreach (var a in accepted) sb.AppendLine($"- {a}"); }
        return sb.ToString();

        static string Describe(string? task, JsonElement f) =>
            $"{task} [{f.GetProperty("category").GetString()}] {f.GetProperty("file").GetString()}:{f.GetProperty("line").GetInt32()}: {f.GetProperty("message").GetString()}";
    }

    private static string PullRequestBody(string runId, Handover handover, List<Team> teams, MergeVerdict verdict, IReadOnlyList<string> deferred, int lines, string review)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Generated by System 2 from handover `{handover.Id}` ({handover.Digest}), run `{runId}`.").AppendLine();
        if (!verdict.Blocks.IsEmpty)
        {
            sb.AppendLine("**Merge blocked** (no merge in any mode until these are cleared)");
            foreach (var b in verdict.Blocks) sb.AppendLine($"- {Core.DescribeBlock(b)}");
            sb.AppendLine();
        }
        if (deferred.Count > 0)
        {
            sb.AppendLine("**Manual checks deferred** (not done; a person accepted merging without them)");
            foreach (var d in deferred) sb.AppendLine($"- {d}");
            sb.AppendLine();
        }
        sb.AppendLine($"**Merge tier: {verdict.Tier}**");
        foreach (var r in verdict.Reasons) sb.AppendLine($"- {r}");
        sb.AppendLine().AppendLine("### Decisions");
        foreach (var d in handover.Decisions) sb.AppendLine($"- {d.Id.Value}: {d.Statement}");
        sb.AppendLine().AppendLine("### Tasks");
        foreach (var t in teams.SelectMany(t => t.Tasks))
        {
            sb.AppendLine($"- {t.Id.Value}: {t.Title}");
            foreach (var v in t.Verify)
                if (v is VerifyEntry.Manual { Item: var m }) sb.AppendLine($"  - [ ] manual: {m.Name}. {m.Instructions}");
        }
        sb.AppendLine().Append(review);
        sb.AppendLine().AppendLine($"{lines} lines changed. Every task passed its verify block; integration tests, PObserve and decision checks passed.");
        return sb.ToString();
    }
}

internal sealed class FinalizeExecutor(FactoryServices svc) : Executor("Finalize")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<RunFinished>(HandleAsync))
        .YieldsOutput<RunFinished>();

    private async ValueTask HandleAsync(RunFinished msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        RunGuard.Complete(msg.RunId); // a stop during Finalize cannot replace the result
        await svc.LogAsync(msg.RunId, "finalize", LedgerKinds.Run, outcome: msg.Status, payload: JsonSerializer.Serialize(msg), ct: cancellationToken);
        if (Directory.Exists(svc.Settings.RegistryPath))
        {
            await RegistryProgress.SyncAsync(svc.Ledger, svc.Settings.RegistryPath, msg.RunId, HandoverRef.From(svc.LoadHandover(msg.RunId)), svc.Settings.TaskLimits, cancellationToken);
        }
        await context.YieldOutputAsync(msg, cancellationToken);
    }
}
