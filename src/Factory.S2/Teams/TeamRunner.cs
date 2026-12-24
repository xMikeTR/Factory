using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.S2.Verify;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Policy;
using Factory.Harness.Telemetry;
using Factory.S2.Quality;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Teams;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

public enum TeamStatus { Passed, Blocked, Failed, UsageLimit /* model usage ran out: neither passed nor failed; the run stops to be resumed */ }

public sealed record TeamResult(string TeamId, TeamStatus Status, BlockedTask? Blocked = null, string? Failure = null);

/// Runs one team's tasks, in order, in the team's worktree.
///
/// Deliberately a plain loop over the F# state machine rather than a nested MAF workflow: the
/// number of teams is only known after dispatch, teams in a wave must not wait on each other
/// (MAF runs executors in supersteps with a barrier between them), and every transition is
/// already persisted to the ledger, so a restarted runner resumes by replaying it.
public sealed class TeamRunner(FactoryServices svc, Handover handover, string runId)
{
    public async Task<TeamResult> RunAsync(Team team, IReadOnlyDictionary<string, DecisionAnswer> answers, CancellationToken ct)
    {
        var teamId = team.Id.Value;
        // Regeneration: a task no changed decision touches is carried; its work is already on base.
        var rerun = svc.LoadRerun(runId);
        var carried = team.Tasks.Where(t => rerun is not null && !rerun.Contains(t.Id.Value)).ToList();
        foreach (var task in carried)
            if (!await LoggedAsync(task.Id.Value, "carried", ct))
                await svc.LogAsync(runId, "team", LedgerKinds.Dispatch, outcome: "carried", teamId: teamId, taskId: task.Id.Value, ct: ct);
        if (carried.Count == team.Tasks.Length) return new TeamResult(teamId, TeamStatus.Passed);

        var worktree = await svc.Git.EnsureTeamAsync(runId, teamId, ct);
        IReadOnlyList<TestResult>? baseline;
        await using (await svc.Git.LeaveAsFoundAsync(worktree, ct))
            baseline = SuiteDiscovery.Plan(svc.Settings.IntegrationTestCommand, worktree) is SuitePlan.Command suite
                ? await svc.Verify.BaselineAsync(runId, teamId, suite.Item, worktree, ct) : null;

        foreach (var task in team.Tasks.Except(carried))
        {
            var stop = await new TaskLoop(svc, handover, runId, team, task, worktree, baseline).RunAsync(answers, ct);
            if (stop is not null) return stop;
        }

        await svc.Git.MergeTeamAsync(runId, teamId, ct);
        await svc.LogAsync(runId, "team", LedgerKinds.Dispatch, outcome: "merged_to_integration", teamId: teamId, ct: ct);
        return new TeamResult(teamId, TeamStatus.Passed);
    }

    private async Task<bool> LoggedAsync(string taskId, string outcome, CancellationToken ct)
    {
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.Dispatch && e.TaskId == taskId && e.Outcome == outcome) return true;
        return false;
    }
}

/// One task from its current state to Passed, Blocked or Failed.
/// `baseline` is the team's P2P baseline (null: the suite writes no results, so no P2P check).
internal sealed class TaskLoop(
    FactoryServices svc, Handover handover, string runId, Team team, PlannedTask task, string worktree, IReadOnlyList<TestResult>? baseline)
{
    private readonly string _teamId = team.Id.Value;
    private readonly string _taskId = task.Id.Value;
    private readonly Limits _limits = svc.Settings.TaskLimits;

    private string? _stage; // the last stage this loop reported, so a stage is reported once per change
    private string? _approachNote;
    private Selection? _selection; // frozen at the approach turn; contents are read fresh each turn
    private string? _lastFailures;
    private readonly StashCheckReuse _stashReuse = new(); // the last stash check answer, kept while the stashed tree stays the same
    private string? _handoff;

    /// Tool time after which a turn is handed off (FACTORY_IDLE_HANDOFF_SECONDS, default 200; 0 turns it off). The prompt
    /// cache lives five minutes from its last use, and the model's own time to answer counts against that too.
    private static TimeSpan? IdleLimit => int.TryParse(Environment.GetEnvironmentVariable("FACTORY_IDLE_HANDOFF_SECONDS"), out var s) ? (s > 0 ? TimeSpan.FromSeconds(s) : null) : TimeSpan.FromSeconds(200);
    private string? _resolvedDecision;
    private bool _doneDeclared;
    private bool _lastVerifyFailed;
    private int _turnsWithoutChange;
    private int _turnsReverted; // consecutive acting turns in which scope enforcement reverted something

    private string? _reverted;
    private readonly string? _repair = Repair.Feedback(svc.Settings, runId, task.Id.Value); // what the failed integration said about this task
    private readonly IReadOnlyList<byte[]> _repairImages = Repair.Images(svc.Settings, runId, task.Id.Value); // and the pictures that go with it

    /// Drive the task from whatever state the ledger says it is in to Passed (return null),
    /// Blocked or Failed (return a TeamResult). Every state change goes through ApplyAsync, which
    /// writes the ledger row first, so replay and reality cannot drift apart.
    public async Task<TeamResult?> RunAsync(IReadOnlyDictionary<string, DecisionAnswer> answers, CancellationToken ct)
    {
        // Every ledger row and model call below lands in this span's trace (LedgerEvent.TraceId).
        using var span = FactoryTelemetry.StartTask(runId, _teamId, task);
        _span = span;
        var payloads = await TaskPayloadsAsync(ct);
        var state = Core.Replay(_limits, payloads);
        (_lastFailures, _lastVerifyFailed) = ResumeContext.Derive(_limits, payloads); // what the last turn left for the next brief (finding 12)
        _resolvedDecision = await LastBoundDecisionAsync(ct);

        // Crashed between Passed and the commit: the leftovers are this task's work, but only commit
        // them if they are all in scope (anything else is not ours to keep).
        if (state.IsPassed)
        {
            var changed = await svc.Git.ChangedPathsAsync(worktree, ct);
            if (changed.All(p => InScope(p, task.Writes))) await CommitAsync(ct); // the tests were committed at TestsAuthored
            FactoryTelemetry.RecordTaskPassed(span, true);
            return null;
        }

        if (!task.Verify.Any(v => v.IsAutomated))
        {
            FactoryTelemetry.RecordTaskPassed(span, false);
            return new TeamResult(_teamId, TeamStatus.Failed, Failure: $"{_taskId}: no automated verify entry, so there is no red run and nothing can pass");
        }

        if (await svc.Git.RestoreStashAsync(worktree, StashKey, ct)) // crashed during a red run or stash check
            await svc.LogAsync(runId, "resume", LedgerKinds.Verify, outcome: "stash_restored", teamId: _teamId, taskId: _taskId, ct: ct);

        (_approachNote, _selection) = await LastApproachAsync(ct);
        var answerUsed = false;
        // "task 3 of 7" counts the whole plan; a run with no stored plan (a bare team) counts its own team.
        var planTasks = PlanTasks();
        var position = Math.Max(planTasks.FindIndex(t => t.Id.Value == _taskId), 0) + 1;

        while (true)
        {
            switch (state)
            {
                case TaskState.Passed:
                    await EnforceScopeAsync("task_passed", task.Writes, ct);
                    await CommitAsync(ct);
                    FactoryTelemetry.RecordTaskPassed(span, true);
                    return null;

                case TaskState.Failed f:
                    FactoryTelemetry.RecordTaskPassed(span, false);
                    return new TeamResult(_teamId, TeamStatus.Failed, Failure: $"{_taskId}: {f.Item1}");

                case TaskState.Running:
                    state = await ApplyAsync(state, TaskEvent.TurnEnded, ct); // crashed mid-turn
                    break;

                case TaskState.Blocked b when !answerUsed && answers.TryGetValue(_taskId, out var answer):
                    answerUsed = true;
                    if (b.Item3.Source == "ui") await UiAnswerAsync(answer, ct);
                    if (answer.DecisionId is { } id)
                    {
                        _resolvedDecision = $"{id}: {answer.Note}";
                        // Written before the event, like every state change: the event carries the id only, and a restart needs the note (finding 12).
                        await svc.LogAsync(runId, "task", LedgerKinds.DecisionBound,
                            payload: JsonSerializer.Serialize(new { decision = id, note = answer.Note }), teamId: _teamId, taskId: _taskId, ct: ct);
                        state = await ApplyAsync(state, TaskEvent.NewDecisionBound(DecisionId.NewDecisionId(id)), ct);
                    }
                    else
                        state = await ApplyAsync(state, TaskEvent.NewAbandon(answer.Note ?? "abandoned by the designer"), ct);
                    break;

                case TaskState.Blocked b:
                    var nd = b.Item3;
                    return new TeamResult(_teamId, TeamStatus.Blocked,
                        new BlockedTask(_teamId, _taskId, nd.Question, nd.Source, nd.Elements.Select(e => e.Value).ToArray(),
                            nd.Options.Select(o => new OfferedOption(o.Id, o.Summary, o.Consequence)).ToArray(), nd.Recommended?.Value));

                case TaskState.Reviewing { Item4: { } } when !answerUsed && answers.TryGetValue(_taskId, out var reviewAnswer):
                    answerUsed = true;
                    var progress = ((TaskState.Reviewing)state).Item1;
                    var answered = ReviewAnswer(reviewAnswer, progress);
                    state = await ApplyAsync(state, answered, ct);
                    if (answered is TaskEvent.ReviewAccepted accepted) // what the designer let through stays on the pull request
                        await LogReviewAsync("accepted", progress.ReviewRounds, await LastReviewTreeAsync(ct) ?? "",
                            new { note = accepted.note, accepted = progress.OpenFindings.Select(FindingJson) }, ct);
                    break;

                case TaskState.Reviewing { Item4: { } parked }:
                    return new TeamResult(_teamId, TeamStatus.Blocked,
                        new BlockedTask(_teamId, _taskId, parked.Value.Question, parked.Value.Source, parked.Value.Elements.Select(e => e.Value).ToArray(),
                            parked.Value.Options.Select(o => new OfferedOption(o.Id, o.Summary, o.Consequence)).ToArray(), parked.Value.Recommended?.Value));

                case TaskState.Reviewing rv:
                    await StageOnceAsync("review", $"reviewing task {position} of {planTasks.Count}", position, planTasks.Count, ct);
                    state = await ReviewAsync(state, rv.Item1, ct);
                    break;

                case TaskState.Verifying v:
                    await StageOnceAsync("building", $"building task {position} of {planTasks.Count}", position, planTasks.Count, ct);
                    state = await VerifyingAsync(state, v.Item1, span, ct);
                    break;

                case TaskState.Ready r:
                    await StageOnceAsync("building", $"building task {position} of {planTasks.Count}", position, planTasks.Count, ct);
                    state = await NextTurnAsync(state, r.Item1, r.Item2, ct);
                    break;

                default:
                    throw new InvalidOperationException($"unknown task state {state}");
            }
        }
    }

    private async Task StageOnceAsync(string stage, string detail, int index, int total, CancellationToken ct)
    {
        if (_stage == stage) return;
        _stage = stage;
        await svc.StageAsync(runId, stage, detail, index, total, ct);
    }

    /// One verify of the task: green runs, regression, page code, quality, mutation, UI guard and the stashed check, in that order; the first not green decides the next state.
    private async Task<TaskState> VerifyingAsync(TaskState state, Progress progress, System.Diagnostics.Activity? span, CancellationToken ct)
    {
        var attempt = progress.VerifyAttempts;
        FactoryTelemetry.RecordAttempt(span, attempt);
        List<VerifyOutcome> green;
        await using (await svc.Git.LeaveAsFoundAsync(worktree, ct))
        {
            green = await svc.Verify.RunTaskAsync(runId, _teamId, task, attempt, worktree, ct, conventionCommand: svc.Settings.Verify?.Command);
            // P2P on the tests this task names (and the ones its change affects): exit codes, so it runs without a JUnit-writing suite too.
            if (green.Count > 0 && green.All(o => o.ExitCode == 0)
                && await svc.Verify.P2pAsync(runId, _teamId, task, attempt, TestPlan.ofHandover(handover, task)?.Value, svc.Git, worktree, ct, UiPageTests.Excludes(handover, task)) is { } named)
                green.Add(named);
            // A task whose tests the handover names is checked on those (P2P above); the whole suite waits for the full check.
            var ownTests = TestPlan.ofHandover(handover, task)?.Value is { } own && !TestPlan.isEmpty(own);
            if (green.Count > 0 && green.All(o => o.ExitCode == 0) && baseline is not null && !ownTests
                && SuiteDiscovery.Plan(svc.Settings.IntegrationTestCommand, worktree) is SuitePlan.Command suite
                && await svc.Verify.RegressionAsync(runId, _teamId, task, baseline, suite.Item, worktree, ct) is { } regressed)
                green.Add(regressed); // P2P: a test that passed before fails now, so this is not green
        }
        if (green.Count > 0 && green.All(o => o.ExitCode == 0) && (UiPageStatic.TaskOutcome(handover, task, ListModule.OfSeq(PlanTasks()), worktree) ?? await svc.Verify.PagePathsAsync(runId, _teamId, handover, task, ListModule.OfSeq(PlanTasks()), attempt, worktree, ct)) is { } pageCode) green.Add(pageCode);
        await using var reads = NewReads(ct);
        if (green.Count > 0 && green.All(o => o.ExitCode == 0) && await QualityOutcomeAsync(attempt, reads, ct) is { } quality)
            green.Add(quality); // block mode: a ratchet violation is not green
        if (green.Count > 0 && green.All(o => o.ExitCode == 0) && await AllowListOutcomeAsync(attempt, reads, ct) is { } allowList)
            green.Add(allowList); // block mode: an edge the design does not allow is not green
        if (green.Count > 0 && green.All(o => o.ExitCode == 0) && await BoundaryOutcomeAsync(attempt, ct) is { } boundary)
            green.Add(boundary); // block mode: hand-written code for a generated operation or DTO is not green
        if (green.Count > 0 && green.All(o => o.ExitCode == 0) && await MutationOutcomeAsync(attempt, ct) is { } mutation)
        {
            if (mutation.ExitCode == 124) green.Add(mutation); // the tool never finished: parks below
            else
            {
                // Mutants survived the green tests: the tests are too weak for this change, so the TestAuthor strengthens them.
                _lastFailures = mutation.OutputTail;
                state = await ApplyAsync(state, TaskEvent.NewReturnedToTestAuthor(mutation.OutputTail), ct);
                return state;
            }
        }
        if (TimedOut(green) is { } greenTimeout)
        {
            state = await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(greenTimeout), ct);
            return state;
        }
        if (green.Count > 0 && green.All(o => o.ExitCode == 0) && await UiViolationsAsync(ct) is { Count: > 0 } uiViolations)
        {
            await svc.LogAsync(runId, "ui", LedgerKinds.Verify, "parked",
                JsonSerializer.Serialize(new { attempt, violations = uiViolations.Select(UiLine) }), _teamId, _taskId, ct);
            state = await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(UiDecision(uiViolations)), ct);
            return state;
        }
        var stashed = green.Count > 0 && green.All(o => o.ExitCode == 0)
            ? await RunWithImplStashedAsync(attempt, "stash_check", ct)
            : [];
        if (TimedOut(stashed) is { } stashTimeout)
        {
            state = await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(stashTimeout), ct);
            return state;
        }
        state = await ApplyAsync(state, TaskEvent.NewVerifyCompleted(Core.ToList(green), Core.ToList(stashed)), ct);
        _lastVerifyFailed = state.IsReady; // Reviewing is a verify that passed
        if (state is TaskState.Ready { Item2.IsTestAuthor: true })
            _lastFailures = "With the implementation stashed every test still passes, so the tests do not exercise the change: "
                + string.Join(", ", stashed.Select(o => o.Name));
        else if (state.IsReady) _lastFailures = Briefs.Failures(green);
        return state;
    }

    /// One review of the verified task, or the park once the rounds are used up. A malformed review
    /// is asked for once more, then parks: a review that cannot be had is never an approval.
    private async Task<TaskState> ReviewAsync(TaskState state, Progress progress, CancellationToken ct)
    {
        if (progress.ReviewRounds >= Core.MaxReviewRounds)
            return await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(ReviewDecision(
                $"Task {_taskId} still has blocking review findings after {progress.ReviewRounds} rounds:\n{FindingLines(progress.OpenFindings)}\nWhat now?")), ct);

        var round = progress.ReviewRounds + 1;
        var diff = await svc.Git.TaskDiffAsync(worktree, runId, ct);
        var tree = await svc.Git.SnapshotAsync(worktree, ct);
        var request = new ReviewRequest(runId, _teamId, _taskId, worktree,
            Briefs.Task(handover, task, [], _approachNote, null, _resolvedDecision, planTasks: PlanTasks()).Text, diff, round, progress.OpenFindings.ToList());

        var verdict = await svc.Reviewer.ReviewAsync(request, ct);
        if (verdict is ReviewVerdict.Malformed)
            verdict = await svc.Reviewer.ReviewAsync(request, ct);
        if (verdict is ReviewVerdict.Malformed malformed)
        {
            await LogReviewAsync("malformed", round, tree, new { reason = malformed.Reason }, ct);
            return await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(ReviewDecision(
                $"Task {_taskId} could not be reviewed after two tries ({malformed.Reason}). What now?")), ct);
        }

        var seen = Diff.parse(diff).Visible;
        var kept = Review.validate(FuncConvert.FromFunc<string, int, bool>((file, line) => seen.TryGetValue(file, out var lines) && lines.Contains(line)),
            ListModule.OfSeq(((ReviewVerdict.Submitted)verdict).Findings));
        var accepted = kept.Item1;
        var dropped = kept.Item2.Select(d => (d.Item1, d.Item2)).ToList();

        // From the second round on, a new finding must sit on a line the fix changed.
        if (round > 1 && await LastReviewTreeAsync(ct) is { } previous)
        {
            var changed = Diff.parse(await svc.Git.DiffSinceAsync(worktree, previous, ct)).Added;
            var onChangedLine = FuncConvert.FromFunc<string, int, bool>((file, line) => changed.TryGetValue(file, out var lines) && lines.Contains(line));
            var late = accepted.Where(f => !Review.reReviewAllows(progress.OpenFindings, onChangedLine, f)).ToList();
            dropped.AddRange(late.Select(f => (f, $"{f.File}:{f.Line} is not on a line the fix changed")));
            accepted = ListModule.OfSeq(accepted.Where(f => !late.Contains(f)));
        }

        var split = Review.split(accepted);
        var result = new ReviewResult(split.Item1, split.Item2, svc.Reviewer.Independence);
        await LogReviewAsync(result.Blocking.IsEmpty ? "passed" : "blocked", round, tree, new
        {
            independence = result.Independence.ToString(),
            blocking = result.Blocking.Select(FindingJson),
            advisory = result.Advisory.Select(FindingJson),
            dropped = dropped.Select(d => new { finding = FindingJson(d.Item1), reason = d.Item2 }),
        }, ct);

        state = await ApplyAsync(state, TaskEvent.NewReviewCompleted(result), ct);
        if (state.IsReady)
            _lastFailures = "A reviewer who did not write this code found problems that must be fixed before the task can pass:\n" + FindingLines(result.Blocking);
        return state;
    }

    private static object FindingJson(Finding f) => new { category = f.Category.ToString(), file = f.File, line = f.Line, message = f.Message };

    internal static string FindingLines(IEnumerable<Finding> findings) =>
        string.Join("\n", findings.Select(f => $"- [{f.Category}] {f.File}:{f.Line}: {f.Message}"));

    private static readonly FSharpList<DecisionOption> ReviewOptions = Core.ToList(new[]
    {
        new DecisionOption("A", "Accept the task with its open findings", "The task passes; the findings stay on the pull request for the human reviewer."),
        new DecisionOption("B", "Reject the task", "The task fails and the run does not merge."),
        new DecisionOption("C", "Send it back with guidance", "The note is given to the agent and the review rounds start again."),
    });

    private NeedsDecision ReviewDecision(string question) => new(question, task.Elements, "reviewer", ReviewOptions, null);

    /// A designer's answer to a parked review: A accepts, C guides (the note is the guidance), anything else rejects.
    private TaskEvent ReviewAnswer(DecisionAnswer answer, Progress progress)
    {
        switch (answer.OptionId)
        {
            case "A": return TaskEvent.NewReviewAccepted(answer.Note ?? "accepted by the designer", svc.Reviewer.Independence);
            case "C":
                _lastFailures = $"A designer read the open review findings and sends the task back: {answer.Note}\n\nOpen findings:\n{FindingLines(progress.OpenFindings)}";
                return TaskEvent.NewReviewGuided(answer.Note ?? "");
            default: return TaskEvent.NewAbandon(answer.Note ?? "rejected by the designer");
        }
    }

    private ValueTask LogReviewAsync(string outcome, int round, string tree, object detail, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToNode(new { round, tree, detail })!.AsObject();
        // The reviewer always runs at Standard; under FACTORY_ROUTING=catalog the verdict names the model, for learning.
        if (svc.Agents.ModelIdFor(Roles.Reviewer, ModelTier.Standard, _taskId) is { } modelId) payload["model_id"] = modelId;
        return svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "review", LedgerKinds.Review, TaskId: _taskId, TeamId: _teamId, Outcome: outcome,
            Payload: payload.ToJsonString()), ct);
    }

    /// The worktree snapshot taken at this task's last review (null before the first).
    private async Task<string?> LastReviewTreeAsync(CancellationToken ct)
    {
        string? tree = null;
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.Review && e.TaskId == _taskId && e.Payload is not null)
                tree = JsonDocument.Parse(e.Payload).RootElement.GetProperty("tree").GetString();
        return tree;
    }

    /// One turn from Ready. If the agent declared done: the TestAuthor's tests get their red run,
    /// the Implementer's code gets verified. Otherwise the configurator routes the turn (plan, act,
    /// escalate) and it runs in the phase's role.
    private async Task<TaskState> NextTurnAsync(TaskState state, Progress progress, Phase phase, CancellationToken ct)
    {
        if (_doneDeclared)
        {
            _doneDeclared = false;
            if (phase.IsTestAuthor) return await TestsDoneAsync(state, progress, ct);
            await EnforceScopeAsync("pre_verify", task.Writes, ct);
            return await ApplyAsync(state, TaskEvent.VerifyRequested, ct);
        }

        await EnsureContextAsync(phase.IsTestAuthor, ct);
        var decision = await svc.Configurator.DecideAsync(new TurnContext(
            _taskId, progress.Turns, progress.VerifyAttempts, _approachNote is not null, _lastVerifyFailed, _turnsWithoutChange), ct);
        await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "configurator", LedgerKinds.Configurator,
            TaskId: _taskId, TeamId: _teamId, Outcome: decision.Kind.ToString(), Model: decision.Tier.ToString(),
            Payload: JsonSerializer.Serialize(new { decider = decision.DecidedBy, reason = decision.Reason, confidence = decision.Confidence })), ct);

        return decision.Kind switch
        {
            // A stall is pipeline trouble, not a question about the design: the task fails with what the harness saw,
            // so no needs-decision reaches the registry's gate. A fresh run follows the fix.
            TurnKind.Escalate => await ApplyAsync(state, TaskEvent.NewAbandon(StallReason(decision.Reason)), ct),
            TurnKind.Plan => await PlanTurnAsync(state, decision.Tier, ct),
            TurnKind.Act => await ActTurnAsync(state, decision.Tier, phase, ct),
            _ => throw new InvalidOperationException($"unknown turn kind {decision.Kind}"),
        };
    }

    /// Asks for the bundle of the phase now holding the pen, once per phase per process, and records the answer (or the
    /// miss) on a `context` row. A source never throws; a run without a bundle carries on (trace bundle_id null).
    private async Task EnsureContextAsync(bool testAuthor, CancellationToken ct)
    {
        var role = ContextRecording.Role(testAuthor);
        if (_contextRole == role) return;
        _contextRole = role;
        var request = new BundleRequest(handover.Id, null, _taskId, role, task.Elements.Select(e => e.Value).ToList());
        var fetch = await svc.Context.FetchAsync(request, ct);
        if (fetch is BundleFetch.Fetched fetched) FactoryTelemetry.RecordBundle(_span, fetched.Bundle.BundleId);
        _bundle = svc.InjectContext && fetch is BundleFetch.Fetched f ? f.Bundle : null;
        if (ContextRecording.Outcome(fetch) is { } outcome) // no source set up: no row (a missing row reads as bundle none)
            await svc.LogAsync(runId, "context", LedgerKinds.Context, outcome, ContextRecording.Payload(role, fetch), _teamId, _taskId, ct);
    }

    private string? _contextRole;
    private System.Diagnostics.Activity? _span;
    private ContextBundle? _bundle; // the phase's bundle when injection is on; null otherwise
    private IReadOnlyList<(string Repo, string Path, string Source)>? _generated; // the codegen manifest's files, read once per task

    private async Task<TaskState> PlanTurnAsync(TaskState state, ModelTier tier, CancellationToken ct)
    {
        state = await ApplyAsync(state, TaskEvent.NewTurnStarted(tier), ct);
        if (state.IsFailed) return state;

        var signals = new TurnSignals();
        var defaults = await DefaultContextAsync(ct);
        Selection Select(IReadOnlyList<Nomination> nominations) => SelectContext(defaults, nominations);
        var agent = svc.Agents.Create(new AgentScope(runId, Roles.TaskPlanner, _teamId, _taskId), tier,
            Briefs.Prompt("task-planner"), Workspace(signals, sandbox: null, []).TaskPlannerTools(Select), TurnBudget.ForPlanning("submit_approach"));
        var response = await agent.RunAsync(Brief(task.Writes.Concat(task.TestWrites), null).Messages, cancellationToken: ct);

        if (signals.NeedsDecision is { } raised)
        {
            await LogTurnAsync("task_plan", Roles.TaskPlanner, tier, response.Usage, new { needs_decision = raised.Question }, ct);
            return await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(AgentDecision(raised)), ct);
        }

        // No submit_approach: the reply is the note and the pack is the defaults alone.
        _approachNote = signals.ApproachNote ?? response.Text;
        _selection = signals.ContextSelection ?? Select([]);
        await LogTurnAsync("task_plan", Roles.TaskPlanner, tier, response.Usage, new
        {
            note = _approachNote,
            context = _selection.Entries.Select(e => new { path = e.Path, reason = e.Source is ContextSource.Nominated n ? n.reason : null }),
            rejected = _selection.Rejected.Select(r => new { path = r.Item1, reason = r.Item2 }),
        }, ct);
        return await ApplyAsync(state, TaskEvent.TurnEnded, ct);
    }

    /// An acting turn in the phase's role. The TestAuthor writes only TestWrites and works with the
    /// implementation stashed (after a vacuous-tests verdict there is some), so its tests are
    /// written against the stub; the Implementer writes only Writes, the tests being committed.
    private async Task<TaskState> ActTurnAsync(TaskState state, ModelTier tier, Phase phase, CancellationToken ct)
    {
        var before = await svc.Git.WorkFingerprintAsync(worktree, ct);
        state = await ApplyAsync(state, TaskEvent.NewTurnStarted(tier), ct);
        if (state.IsFailed) return state;

        var signals = new TurnSignals();
        List<string> reverted;
        if (phase.IsTestAuthor)
        {
            await using (await svc.Git.StashImplAsync(worktree, await ImplPathsAsync(ct), StashKey, ct))
            {
                await RunActAsync(Roles.TestAuthor, "test-author", task.TestWrites, tier, signals, ct);
                reverted = await EnforceScopeAsync("turn_scope", task.TestWrites, ct); // before the implementation comes back
            }
        }
        else
        {
            await RunActAsync(Roles.Implementer, "implementer", task.Writes, tier, signals, ct);
            reverted = await EnforceScopeAsync("turn_scope", task.Writes, ct);
        }

        _reverted = reverted.Count > 0 ? string.Join(", ", reverted) : null;
        _turnsReverted = reverted.Count > 0 ? _turnsReverted + 1 : 0;
        _turnsWithoutChange = await svc.Git.WorkFingerprintAsync(worktree, ct) == before ? _turnsWithoutChange + 1 : 0;

        if (signals.NeedsDecision is { } raised)
            return await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(AgentDecision(raised)), ct);

        if (signals.ReturnedToTestAuthor is { } problem && !phase.IsTestAuthor)
        {
            state = await ApplyAsync(state, TaskEvent.TurnEnded, ct);
            _lastFailures = "The implementer cannot make your tests pass from its write paths and handed them back:\n" + problem
                + "\n\nFix the tests inside your write paths. They must still fail against the current code.";
            return await ApplyAsync(state, TaskEvent.NewReturnedToTestAuthor(problem), ct);
        }

        _doneDeclared = (signals.DoneSummary is not null || signals.Capped) && reverted.Count == 0;
        return await ApplyAsync(state, TaskEvent.TurnEnded, ct);
    }

    /// Feedback tools do not count against a turn's tool-call cap.
    private static readonly IReadOnlySet<string> ExemptFromCap = new HashSet<string> { "check_quality" };

    private string StallReason(string why) =>
        _reverted is not null && _turnsReverted >= Math.Max(_turnsWithoutChange, 1)
            ? $"not making progress ({why}): the harness reverted changes outside its writes every turn ({_reverted}), so done never counted; look at what the build or tests write there"
            : $"not making progress ({why})";

    private static readonly FSharpList<DecisionOption> NoOptions = FSharpList<DecisionOption>.Empty;

    private NeedsDecision AgentDecision(RaisedDecision raised) =>
        new(raised.Question, task.Elements, "agent", Core.ToList(raised.Options), raised.Recommended is { } r ? FSharpOption<string>.Some(r) : null);

    private async Task RunActAsync(string role, string prompt, IEnumerable<PathPattern> writable, ModelTier tier, TurnSignals signals, CancellationToken ct)
    {
        await using var sandbox = await svc.Sandboxes.ForTeamAsync(_teamId, worktree, ct);
        var workspace = Workspace(signals, sandbox, writable);
        var budget = new TurnBudget(exempt: ExemptFromCap, idleLimit: IdleLimit);
        var agent = svc.Agents.Create(new AgentScope(runId, role, _teamId, _taskId), tier,
            Briefs.Prompt(prompt), role == Roles.Implementer ? workspace.ImplementerTools(svc.Settings.PlaywrightCli) : role == Roles.TestAuthor ? workspace.TestAuthorTools() : workspace.ExecutorTools(), budget);
        var brief = Brief(writable, await ContextPackAsync(ct));
        _handoff = null; // the brief above carried it
        var response = await agent.RunAsync(brief.Messages, cancellationToken: ct);
        if (budget.IdleHandoff && !budget.Exhausted)
            _handoff = $"Your previous turn was ended early because a tool call took over {budget.IdleLimit!.Value.TotalSeconds:0} s and the model's cache had expired. "
                + "Your edits are on the worktree; read what you need again and carry on, do not start over.";
        foreach (var (id, reason) in signals.DeclaredEquivalents)
            if (_lastMutants.TryGetValue(id, out var claimed)) _claims[MutantKey(claimed)] = reason; // a mutant of the last run only
        // At the cap the turn counts as done: verify (or the red run) judges whatever is on the worktree.
        if (budget.Exhausted) signals.Capped = true;
        await LogTurnAsync("act", role, tier, response.Usage,
            new { role, tool_calls = budget.Calls, handoff = budget.IdleHandoff ? "idle" : null, browser = svc.Settings.BrowserVariant, files = signals.FilesWritten, done = signals.DoneSummary, capped = signals.Capped, needs_decision = signals.NeedsDecision?.Question, returned_to_test_author = signals.ReturnedToTestAuthor }, ct);
    }

    /// The TestAuthor declared done: run its tests without the implementation. They must fail;
    /// if they do, commit them (so the Implementer cannot touch them unseen) and hand over.
    private async Task<TaskState> TestsDoneAsync(TaskState state, Progress progress, CancellationToken ct)
    {
        var outcomes = await RunWithImplStashedAsync(progress.VerifyAttempts, "red_run", ct);
        if (TimedOut(outcomes) is { } timeout) return await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(timeout), ct);
        var kind = RedRun.classify(Core.ToList(outcomes));
        if (kind is RedReading.Refused refused)
        {
            // Not red evidence: the tests never ran. The TestAuthor's own project change is off the list.
            _lastFailures = "The restore was refused, so your tests did not run. Change the project files back onto the allow-list "
                + "(packages, project references, compile items, plain properties; no targets, imports, custom SDKs or package sources):\n"
                + refused.reasons;
            return state;
        }
        if (kind is RedReading.Unrunnable unrunnable)
            return await ApplyAsync(state, TaskEvent.NewNeedsDecisionRaised(new NeedsDecision(
                $"The sandbox could not run these checks, so they can never pass whatever the code does: {string.Join(", ", unrunnable.checks)}. "
                + "Fix the runner image or the check (no network during verify; only the image's tools), then resume.\n\n"
                + Briefs.Failures(outcomes.Where(o => unrunnable.checks.Contains(o.Name))),
                task.Elements, "environment", NoOptions, null)), ct);
        var red = RedEvidence.Create(Core.ToList(outcomes), ((RedReading.Red)kind).Item);
        if (red.IsError && await KilledMutantsAsync(ct) is { } killed and > 0)
            red = RedEvidence.CreateAgainstMutant(Core.ToList(outcomes), killed); // the behaviour exists; the tests pin it
        if (red.IsError)
        {
            _lastFailures = $"Your tests pass without the implementation, so they cannot show it works ({red.ErrorValue}). "
                + "Make them fail against the current code: " + string.Join(", ", outcomes.Select(o => o.Name));
            return state;
        }

        var tests = (await svc.Git.ChangedPathsAsync(worktree, ct)).Where(p => task.TestWrites.Any(w => Core.Matches(w, p))).ToList();
        await svc.Git.CommitPathsAsync(worktree, tests, $"{_taskId} (tests): {task.Title}\n\n{Trailers}", ct);
        _lastFailures = null;
        // Back from a hand-back, a review or a stash check, the implementation is still on the worktree: verify it
        // before the Implementer gets a turn, which it would spend finding nothing to change.
        _doneDeclared = (await ImplPathsAsync(ct)).Count > 0;
        return await ApplyAsync(state, TaskEvent.NewTestsAuthored(red.ResultValue), ct);
    }

    /// The whole plan's tasks; a run with no stored plan (a bare team) has only its own team's.
    private List<PlannedTask> PlanTasks() => _planTasks ??=
        File.Exists(svc.Settings.PlanPath(runId)) ? svc.LoadValidatedPlan(runId).Plan.Tasks.ToList() : team.Tasks.ToList();
    private List<PlannedTask>? _planTasks;

    private static readonly FSharpList<DecisionOption> UiOptions = Core.ToList(new[]
    {
        new DecisionOption("A", "Accept the removal", "The listed UI items are authorised for this task (ledgered) and the task goes on."),
        new DecisionOption("B", "Restore it", "The agent is told to put the listed UI items back."),
        new DecisionOption("C", "Send it back with guidance", "The note is given to the agent together with the list."),
    });

    private static readonly FSharpList<DecisionOption> UiMissingOptions = Core.ToList(new[]
    {
        new DecisionOption("A", "Accept that they are not there", "The listed UI items are authorised as absent for this task (ledgered) and the task goes on."),
        new DecisionOption("B", "Have them added", "The agent is told to add the listed UI items."),
        new DecisionOption("C", "Send it back with guidance", "The note is given to the agent together with the list."),
    });

    private static readonly FSharpList<DecisionOption> UiMixedOptions = Core.ToList(new[]
    {
        new DecisionOption("A", "Accept them as gone or not there", "The listed UI items are authorised as absent for this task (ledgered) and the task goes on."),
        new DecisionOption("B", "Restore or add them", "The agent is told to put back or add the listed UI items."),
        new DecisionOption("C", "Send it back with guidance", "The note is given to the agent together with the list."),
    });

    /// What the baseline (the integration branch before this task) offered, from the last UI check; a resume re-reads it.
    private IReadOnlySet<UiItem> _uiBaseline = new HashSet<UiItem>();

    /// A contract item the baseline never had is "not there yet"; one it had and the task took away is a removal, even when the contract lists it too.
    private bool NotThereYet(UiViolation v) => v is UiViolation.ContractMissing c && !_uiBaseline.Contains(c.Item);

    private NeedsDecision UiDecision(IEnumerable<UiViolation> violations)
    {
        var list = violations.ToList();
        var notYet = list.Where(NotThereYet).ToList();
        var taken = list.Where(v => !NotThereYet(v)).ToList();
        if (taken.Count == 0)
            return new($"Task {_taskId} leaves out UI features the design requires; they are not there yet:\n{UiLines(notYet)}\nAccept that they are not there, or have them added?", task.Elements, "ui", UiMissingOptions, null);
        if (notYet.Count == 0)
            return new($"Task {_taskId} takes UI features away:\n{UiLines(taken)}\nAccept the removal, or have it restored?", task.Elements, "ui", UiOptions, null);
        return new($"Task {_taskId} takes UI features away and leaves out others the design requires.\nTaken away:\n{UiLines(taken)}\nNot there yet:\n{UiLines(notYet)}\nAccept them as gone or not there, or have them restored and added?",
            task.Elements, "ui", UiMixedOptions, null);
    }

    /// The line of one violation. A contract item the baseline had reads as the removal it is.
    private string UiLine(UiViolation v) => v is UiViolation.ContractMissing c && !NotThereYet(v) ? UiGate.Line(UiViolation.NewRemoved(c.Item)) : UiGate.Line(v);

    private string UiLines(IEnumerable<UiViolation> violations) => string.Join("\n", violations.Select(UiLine));

    /// The UI items a designer accepted the removal of for this task (answer A), from the ledger so a resume keeps them.
    private async Task<List<UiItem>> UiAcceptedAsync(CancellationToken ct)
    {
        var accepted = new List<UiItem>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.Verify && e.Stage == "ui" && e.Outcome == "accepted" && e.TaskId == _taskId && e.Payload is not null)
                accepted.AddRange(UiGate.Decode(e.Payload));
        return accepted;
    }

    /// What the worktree takes away from the UI that is neither authorised nor already gone on the integration branch. Empty when the guard is off.
    private async Task<List<UiViolation>> UiViolationsAsync(CancellationToken ct)
    {
        // Bound screens (a handover with a `ui` section) switch the guard on even when the policy has no ui section.
        var ui = svc.Settings.QualityPolicy?.Ui ?? (handover.Ui.IsEmpty ? null : new UiPolicy([], []));
        if (ui is null) return [];
        var contract = (svc.Settings.UiContract ?? []).Concat(OwnedPlacements()).ToList();
        var (violations, baseline) = await UiGate.CheckWithBaselineAsync(svc.Git, worktree, runId, ui, contract, await UiAcceptedAsync(ct), ct);
        _uiBaseline = baseline;
        return violations.ToList();
    }

    /// The placement ids of the approved specs this task answers for: it writes the spec's page file and no later task that
    /// writes the page depends on it. A task that only builds data or components the page uses is not held to the page's placements.
    private IEnumerable<UiItem> OwnedPlacements() =>
        UiOverlay.pages(handover.Ui).Where(s => UiBlame.answersForPlacements(ListModule.OfSeq(PlanTasks()), task, s.File))
            .SelectMany(s => UiCodeCheck.placementIds(s.Spec.Text)).Distinct()
            .Select(id => new UiItem(UiItemKind.PlacementId, id));

    /// A designer's answer to a parked UI removal: A authorises exactly what is missing now; anything else sends the task back to restore it.
    private async Task UiAnswerAsync(DecisionAnswer answer, CancellationToken ct)
    {
        var violations = await UiViolationsAsync(ct);
        if (answer.OptionId == "A")
            await svc.LogAsync(runId, "ui", LedgerKinds.Verify, "accepted", UiGate.Encode(violations.Select(UiGate.ItemOf), answer.Note), _teamId, _taskId, ct);
        else
            _lastFailures = "A designer read the UI features this change removes and wants them kept. Restore them (the same data-testid, route or test):\n"
                + UiLines(violations) + (answer.OptionId == "C" ? $"\nGuidance: {answer.Note}" : "");
    }

    /// The quality ratchet over the task's diff. Block mode returns a failing outcome that joins the
    /// green ones (so it is refused and reaches the next brief); report mode only writes the ledger row.
    private async Task<VerifyOutcome?> QualityOutcomeAsync(int attempt, EdgeReads reads, CancellationToken ct)
    {
        if (svc.Settings.QualityPolicy is not { Mode: not QualityMode.Off } policy) return null;
        var started = DateTime.UtcNow;
        var lines = await QualityLinesAsync(policy, reads, ct);
        if (lines.Count == 0)
        {
            if (policy.Mode == QualityMode.Report) await svc.LogAsync(runId, "quality", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
            return null;
        }
        var block = policy.Mode == QualityMode.Block;
        await svc.LogAsync(runId, "quality", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new { attempt, violations = lines }), _teamId, _taskId, ct);
        return block ? new VerifyOutcome("quality", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds,
            "The change leaves code harder to maintain than the policy allows. Simplify it (extract, flatten, remove branches):\n" + string.Join("\n", lines)) : null;
    }

    private string? Repo => AllowedEdges.taskRepo(handover.Elements, task) is { } r ? r.Value : null;

    private readonly HashSet<(ElementId, ElementId)> _debtLogged = [];

    private EdgeReads NewReads(CancellationToken ct) => new(svc.Sandboxes, svc.Git, worktree, runId, ct);

    /// The design's allow list over the task's diff (project references, cross-assembly type use, TS imports). The mode is the task's
    /// repo's `quality.allowList`, else the global `quality.mode`. Report logs and lets the task through; block fails verify. Either way
    /// the line names the missing relationship. Pairs the baseline already crossed are debt: ledgered once as `asbuilt_edge`.
    private async Task<VerifyOutcome?> AllowListOutcomeAsync(int attempt, EdgeReads reads, CancellationToken ct)
    {
        if (svc.Settings.QualityPolicy is not { Mode: not QualityMode.Off } policy) return null;
        var started = DateTime.UtcNow;
        var repo = Repo;
        var found = await AllowedAsync(reads, repo, ct);
        foreach (var (from, to) in found.Debt)
            if (_debtLogged.Add((from, to)))
                await svc.LogAsync(runId, "quality", LedgerKinds.AsBuiltEdge, "debt",
                    JsonSerializer.Serialize(new { from = from.Value, to = to.Value }), _teamId, _taskId, ct);
        var mode = policy.AllowList?.ModeFor(repo) ?? policy.Mode;
        if (mode == QualityMode.Off) return null;
        var block = mode == QualityMode.Block;
        if (found.New.Count == 0)
        {
            if (mode == QualityMode.Report) await svc.LogAsync(runId, "allow_list", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
            return null;
        }
        var kind = (EdgeKind k) => k.IsProjectReference ? "project" : k.IsAssemblyUse ? "assembly" : "import";
        await svc.LogAsync(runId, "allow_list", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new
            {
                attempt, repo = repo ?? ".", mode = block ? "block" : "report",
                violations = found.New.Select(v => new { kind = kind(v.Kind), source = v.Edge.Source, target = v.Edge.Target, from = v.FromElement.Value, to = v.ToElement.Value, origin = "translation_error" })
            }), _teamId, _taskId, ct);
        if (!block)
        {
            foreach (var (from, to) in found.New.Select(v => (v.FromElement, v.ToElement)).Distinct())
                if (_debtLogged.Add((from, to)))
                    await svc.LogAsync(runId, "quality", LedgerKinds.AsBuiltEdge, "reported",
                        JsonSerializer.Serialize(new { from = from.Value, to = to.Value }), _teamId, _taskId, ct);
            return null;
        }
        return new VerifyOutcome("allow_list", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds,
            "The change adds dependencies the design does not allow (translation_error: the code must follow the design). Remove each one, or depend only on elements the design allows:\n"
            + string.Join("\n", found.New.Select(AllowedEdges.line)));
    }

    /// Hand-written clients and DTOs for what the Factory generated from the pinned contracts, in what the task wrote (not its tests: they may
    /// call endpoints raw). Mode is `codegen.handWritten`. Report logs and lets the task through; block fails verify and names the generated code to use.
    private async Task<VerifyOutcome?> BoundaryOutcomeAsync(int attempt, CancellationToken ct)
    {
        var mode = svc.Settings.CodegenHandWritten;
        if (mode == QualityMode.Off) return null;
        var started = DateTime.UtcNow;
        if (await BoundaryFindingsAsync(ct) is not { } found) return null;
        var block = mode == QualityMode.Block;
        if (found.Count == 0)
        {
            await svc.LogAsync(runId, "generated_boundary", LedgerKinds.Verify, "clean", JsonSerializer.Serialize(new { attempt }), _teamId, _taskId, ct);
            return null;
        }
        await svc.LogAsync(runId, "generated_boundary", LedgerKinds.Verify, block ? "blocked" : "reported",
            JsonSerializer.Serialize(new
            {
                attempt, repo = Repo ?? ".", mode = block ? "block" : "report",
                findings = found.Select(f => new { file = f.File, line = f.Line, kind = f.Kind, subject = f.Subject })
            }), _teamId, _taskId, ct);
        if (!block) return null;
        return new VerifyOutcome("generated_boundary", 1, (long)(DateTime.UtcNow - started).TotalMilliseconds,
            "The change hand-writes boundary code the Factory already generated from the pinned contract. Use the generated code instead:\n"
            + string.Join("\n", found.Select(f => "- " + GeneratedBoundary.line(f))));
    }

    /// The findings in this task's added lines, or null when the manifest lists no generated files for the task's repo.
    private async Task<List<GeneratedBoundary.Finding>?> BoundaryFindingsAsync(CancellationToken ct)
    {
        var (ops, dtos) = CodegenPhase.BoundaryInputs(svc.Settings.RunDir(runId), Repo ?? ".");
        if (ops.Count == 0 && dtos.Count == 0) return null;
        var added = Diff.addedLines(await svc.Git.TaskDiffAsync(worktree, runId, ct))
            .Where(f => task.Writes.Any(w => Core.Matches(w, f.Item1)))
            .Select(f => Tuple.Create(f.Item1, f.Item2)).ToList();
        return [.. GeneratedBoundary.findings(ListModule.OfSeq(ops), ListModule.OfSeq(dtos.Select(d => Tuple.Create(d.Source, d.Name))), ListModule.OfSeq(added))];
    }

    /// New violations and debt over all three edge kinds, for this task's repo.
    private async Task<AllowJudgement> AllowedAsync(EdgeReads reads, string? repo, CancellationToken ct)
    {
        var projects = (await QualityGate.AllowedAsync(svc.Git, worktree, runId, handover, repo, ct), await QualityGate.AllowedDebtAsync(svc.Git, worktree, runId, handover, repo, ct));
        var assembly = await NamespaceGate.AllowedAsync(reads, svc.Git, worktree, runId, handover, repo, ct);
        var imports = await TsGate.AllowedAsync(reads, svc.Git, worktree, runId, handover, repo, ct);
        return new AllowJudgement([.. projects.Item1, .. assembly.New, .. imports.New], [.. projects.Item2, .. assembly.Debt, .. imports.Debt]);
    }

    /// Tests that already pass on the existing code are still evidence if they kill a mutant of the code the task
    /// will change. Null when mutation is off or there is nothing to mutate; a tool that timed out kills nothing.
    private async Task<int?> KilledMutantsAsync(CancellationToken ct)
    {
        if (svc.Mutation is not { } runner || svc.Settings.QualityPolicy?.Mutation is not { Mode: not QualityMode.Off }) return null;
        var files = (await svc.Git.RepoFilesAsync(worktree, ct))
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && task.Writes.Any(w => Core.Matches(w, p))).ToList();
        if (files.Count == 0) return null;
        var run = await runner.RunAsync(worktree, files, ct);
        return run.TimedOut ? null : run.Mutants.Count(m => m.Status.IsKilled || m.Status.IsTimeout);
    }

    private readonly Dictionary<string, double?> _baselineScores = [];

    /// Whole-file mutation score of each file on a checkout of the integration branch (as before the run's tasks); a file the
    /// baseline does not have, or that has nothing to judge, has no entry. Measured once per file. Null if the tool timed out.
    private async Task<Dictionary<string, double>?> BaselineScoresAsync(IMutationRunner runner, IReadOnlyList<string> files, CancellationToken ct)
    {
        var missing = files.Where(f => !_baselineScores.ContainsKey(f)).ToList();
        if (missing.Count > 0)
        {
            await using var checkout = await svc.Git.BaselineCheckoutAsync(runId, ct);
            var present = missing.Where(f => File.Exists(Path.Combine(checkout.Path, f))).ToList();
            foreach (var f in missing.Except(present)) _baselineScores[f] = null;
            if (present.Count > 0)
            {
                var baseline = await runner.RunAsync(checkout.Path, present, ct);
                if (baseline.TimedOut) return null;
                foreach (var f in present)
                    _baselineScores[f] = Mutation.score(Core.ToList(baseline.Mutants.Where(m => m.File == f))) is { } sc ? sc.Value : null;
            }
        }
        return files.Where(f => _baselineScores[f] is not null).ToDictionary(f => f, f => _baselineScores[f]!.Value);
    }

    // Equivalence claims are kept by what the mutant is (file, line, mutator), not by the tool's id, which is per run.
    private Dictionary<string, Mutant> _lastMutants = [];
    private readonly Dictionary<string, string> _claims = [];
    private readonly HashSet<string> _confirmed = [], _rejected = [];

    private static string MutantKey(Mutant m) => $"{m.File}:{m.Line}:{m.Mutator}";

    /// Claims on survivors of this run that no reviewer has judged yet go to the reviewer once; a claim is never asked twice.
    private async Task JudgeClaimsAsync(IEnumerable<Mutant> mutants, CancellationToken ct)
    {
        var pending = mutants.Where(m => m.Status.IsSurvived || m.Status.IsNoCoverage)
            .Where(m => _claims.ContainsKey(MutantKey(m)) && !_confirmed.Contains(MutantKey(m)) && !_rejected.Contains(MutantKey(m)))
            .GroupBy(MutantKey).Select(g => g.First()).ToList();
        if (pending.Count == 0) return;
        var confirmed = await svc.Reviewer.ConfirmEquivalentsAsync(new EquivalenceRequest(runId, _teamId, _taskId, worktree,
            pending.Select(m => new EquivalenceClaim(m, _claims[MutantKey(m)])).ToList()), ct);
        foreach (var m in pending) (confirmed.Contains(m.Id) ? _confirmed : _rejected).Add(MutantKey(m));
        await svc.LogAsync(runId, "mutation", LedgerKinds.Verify, confirmed.Count > 0 ? "equivalent_confirmed" : "equivalent_rejected",
            JsonSerializer.Serialize(new { confirmed = pending.Where(m => confirmed.Contains(m.Id)).Select(MutantKey), rejected = pending.Where(m => !confirmed.Contains(m.Id)).Select(MutantKey) }),
            _teamId, _taskId, ct);
    }

    /// Mutation testing of the lines the task changed. Report mode writes the ledger row only; block mode returns the
    /// survivors as a brief for the TestAuthor. A tool that timed out returns exit 124 (never evidence).
    private async Task<VerifyOutcome?> MutationOutcomeAsync(int attempt, CancellationToken ct)
    {
        if (svc.Mutation is not { } runner || svc.Settings.QualityPolicy?.Mutation is not { Mode: not QualityMode.Off } policy) return null;
        var ranges = await QualityGate.ChangedRangesAsync(svc.Git, worktree, runId, ct);
        if (ranges.Count == 0) return null;
        var started = DateTime.UtcNow;
        var run = await runner.RunAsync(worktree, ranges.Select(r => r.File).Distinct().ToList(), ct);
        var elapsed = (long)(DateTime.UtcNow - started).TotalMilliseconds;
        if (run.TimedOut) return new VerifyOutcome("mutation", 124, elapsed, "the mutation tool did not finish");
        if (run.Skipped is not null && run.Mutants.Count == 0)
        {
            // Nothing was mutated, so there is no evidence either way: a row says why, and the task is not held up.
            await svc.LogAsync(runId, "mutation", LedgerKinds.Verify, "skipped", JsonSerializer.Serialize(new { attempt, reason = run.Skipped }), _teamId, _taskId, ct);
            return null;
        }
        _lastMutants = run.Mutants.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        await JudgeClaimsAsync(run.Mutants, ct);
        var declared = run.Mutants.Where(m => _claims.ContainsKey(MutantKey(m))).Select(m => m.Id).ToHashSet();
        var confirmedIds = run.Mutants.Where(m => _confirmed.Contains(MutantKey(m))).Select(m => m.Id).ToHashSet();
        var equivalents = Mutation.confirmedEquivalents(SetModule.OfSeq(declared), SetModule.OfSeq(confirmedIds));
        var changed = Core.ToList(ranges);
        var mutants = Core.ToList(run.Mutants);
        var baselines = MapModule.Empty<string, double>();
        var violations = Mutation.check(policy.Thresholds, baselines, equivalents, changed, mutants);
        if (!violations.IsEmpty)
        {
            // A file that already scored lower before the run is held to that score, not the threshold.
            var scores = await BaselineScoresAsync(runner, violations.Select(v => v.File).ToList(), ct);
            if (scores is null) return new VerifyOutcome("mutation", 124, elapsed, "the mutation tool did not finish on the baseline");
            baselines = MapModule.OfSeq(scores.Select(kv => Tuple.Create(kv.Key, kv.Value)));
            violations = Mutation.check(policy.Thresholds, baselines, equivalents, changed, mutants);
        }
        var summary = Mutation.summary(policy.Thresholds, baselines, equivalents, changed, mutants);
        if (violations.IsEmpty)
        {
            if (policy.Mode == QualityMode.Report) await svc.LogAsync(runId, "mutation", LedgerKinds.Verify, "clean", MutationPayload(attempt, summary, null), _teamId, _taskId, ct);
            return null;
        }
        var lines = violations.SelectMany(v => v.Survivors.Select(m =>
            $"- id={m.Id} {m.File}:{m.Line} {m.Mutator}; {Mutation.testsThatRan(m)} (file scored {v.Score:P0}, needs {v.Required:P0})"
            + (_rejected.Contains(MutantKey(m)) ? $" - you declared it equivalent and the reviewer did not accept it: {_claims[MutantKey(m)]}" : ""))).ToList();
        var block = policy.Mode == QualityMode.Block;
        await svc.LogAsync(runId, "mutation", LedgerKinds.Verify, block ? "blocked" : "reported", MutationPayload(attempt, summary, lines), _teamId, _taskId, ct);
        return block ? new VerifyOutcome("mutation", 1, elapsed,
            "Your tests pass, but mutants of the code this task changed survived them, so they do not pin the behaviour. "
            + "Strengthen the tests so each of these changes would make one fail. If a change truly cannot be observed by any test, "
            + "declare it with declare_equivalent (a reviewer must accept it):\n" + string.Join("\n", lines)) : null;
    }

    /// The evidence of a mutation row: the score over the changed lines and each file's counts (null where there is nothing to judge).
    private static string MutationPayload(int attempt, MutationSummary summary, IReadOnlyList<string>? survivors)
    {
        static double? Opt(Microsoft.FSharp.Core.FSharpOption<double> o) => o is null ? null : o.Value;
        var files = summary.Files.Select(f => new { file = f.File, score = Opt(f.Score), required = f.Required, baseline = Opt(f.Baseline), killed = f.Killed, survived = f.Survived, no_coverage = f.NoCoverage, timeout = f.Timeout });
        return survivors is null
            ? JsonSerializer.Serialize(new { attempt, score = Opt(summary.Score), files })
            : JsonSerializer.Serialize(new { attempt, score = Opt(summary.Score), files, survivors });
    }

    /// A check that timed out (exit 124 after the gate's isolated re-run) says nothing about the code, so
    /// it is neither red nor green evidence: the task parks as an environment problem instead.
    private NeedsDecision? TimedOut(IReadOnlyList<VerifyOutcome> outcomes) =>
        outcomes.Where(o => o.ExitCode == 124).Select(o => o.Name).ToList() is { Count: > 0 } names
            ? new NeedsDecision(
                $"These checks timed out, even when run alone, so they say nothing about the code: {string.Join(", ", names)}. "
                + "Raise the check's timeout, make it faster, or free the machine, then resume.\n\n"
                + Briefs.Failures(outcomes.Where(o => o.ExitCode == 124)),
                task.Elements, "environment", NoOptions, null)
            : null;

    /// The task's verify block with the implementation taken out. Used for the red run (after a
    /// vacuous verdict there is an implementation to take out) and the stash check after green.
    private async Task<List<VerifyOutcome>> RunWithImplStashedAsync(int attempt, string stage, CancellationToken ct)
    {
        await using (await svc.Git.LeaveAsFoundAsync(worktree, ct)) // outside the stash, so the implementation it puts back counts as found
        await using (await svc.Git.StashImplAsync(worktree, await ImplPathsAsync(ct), StashKey, ct))
            return stage == "stash_check" ? await _stashReuse.RunAsync(svc, runId, _teamId, task, attempt, worktree, ct) : await svc.Verify.RunTaskAsync(runId, _teamId, task, attempt, worktree, ct, stage);
    }

    /// The implementation: changed paths under Writes.
    private async Task<List<string>> ImplPathsAsync(CancellationToken ct) =>
        (await svc.Git.ChangedPathsAsync(worktree, ct)).Where(p => task.Writes.Any(w => Core.Matches(w, p))).ToList();

    private string StashKey => $"{runId}/{_teamId}";

    private async Task<FSharpList<string>> DefaultContextAsync(CancellationToken ct) =>
        ContextPack.defaults(ListModule.OfSeq(await svc.Git.RepoFilesAsync(worktree, ct)), ListModule.OfSeq(task.Writes), ListModule.OfSeq(task.TestWrites));

    private Selection SelectContext(FSharpList<string> defaults, IReadOnlyList<Nomination> nominations) =>
        ContextPack.select(ContextPack.defaultLimits, FuncConvert.FromFunc<string, bool>(p => File.Exists(Path.Combine(worktree, p))),
            defaults, ListModule.OfSeq(nominations));

    /// What the acting turn sees up front: the frozen selection (defaults if no approach turn ran) plus
    /// everything this task has written so far, each file read now so edits since the last turn show.
    private async Task<IReadOnlyList<PackFile>> ContextPackAsync(CancellationToken ct)
    {
        _selection ??= SelectContext(await DefaultContextAsync(ct), []);
        var written = (await svc.Git.TaskPathsAsync(worktree, runId, ct)).Where(p => !p.StartsWith(".git/") && !p.StartsWith(".factory/")).ToList();
        var contents = new List<Tuple<ContextEntry, string>>();
        foreach (var entry in ContextPack.withWritten(_selection, ListModule.OfSeq(written)))
        {
            var path = Path.Combine(worktree, entry.Path);
            if (!File.Exists(path)) continue; // deleted since it was selected
            var text = await File.ReadAllTextAsync(path, ct);
            contents.Add(Tuple.Create(entry, text.Length > ContextPack.defaultLimits.MaxChars ? text[..ContextPack.defaultLimits.MaxChars] : text));
        }
        return ContextPack.fit(ContextPack.defaultLimits, ListModule.OfSeq(contents)).ToList();
    }

    private TaskBrief Brief(IEnumerable<PathPattern> writable, IReadOnlyList<PackFile>? context)
    {
        var failures = _reverted is null
            ? _lastFailures
            : $"These changes were outside your writes and were reverted: {_reverted}\n\n{_lastFailures}".TrimEnd();
        if (_repair is not null) failures = $"{_repair}\n\n{failures}".TrimEnd();
        if (_handoff is not null) failures = $"{_handoff}\n\n{failures}".TrimEnd();
        return Briefs.Task(handover, task, writable, _approachNote, failures, _resolvedDecision, context, _bundle, _generated ??= CodegenPhase.GeneratedFiles(svc.Settings.RunDir(runId)),
            HandoverInput.RunMapsFolder(svc.Settings.RunDir(runId)), PlanTasks()) with { Images = _repairImages };
    }

    private bool InScope(string path, IEnumerable<PathPattern> writable) =>
        !handover.ProtectedPaths.Any(pp => Core.Matches(pp, path)) && writable.Any(w => Core.Matches(w, path));

    /// The last answer a designer gave this task, as the brief words it ("<decision id>: <note>"), or null.
    private async Task<string?> LastBoundDecisionAsync(CancellationToken ct)
    {
        string? last = null;
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.DecisionBound && e.TaskId == _taskId && e.Payload is not null)
            {
                using var doc = JsonDocument.Parse(e.Payload);
                last = $"{doc.RootElement.GetProperty("decision").GetString()}: {(doc.RootElement.TryGetProperty("note", out var n) ? n.GetString() : null)}";
            }
        return last;
    }

    private async Task<List<string>> TaskPayloadsAsync(CancellationToken ct)
    {
        var payloads = new List<string>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.TaskEvent && e.TaskId == _taskId && e.Payload is not null) payloads.Add(e.Payload);
        return payloads;
    }

    /// Deterministic backstop to the workspace tools: anything changed outside the role's writable
    /// paths (e.g. by a build command) is reverted and logged. Returns the reverted paths.
    private async Task<List<string>> EnforceScopeAsync(string when, IEnumerable<PathPattern> writable, CancellationToken ct)
    {
        var changed = await svc.Git.ChangedPathsAsync(worktree, ct);
        var outside = changed.Where(p => !InScope(p, writable)).ToList();
        if (outside.Count == 0) return outside;

        await svc.Git.RevertPathsAsync(worktree, outside, ct);
        await svc.LogAsync(runId, when, LedgerKinds.ScopeViolation, outcome: "reverted",
            payload: JsonSerializer.Serialize(new { paths = outside }), teamId: _teamId, taskId: _taskId, ct: ct);
        return outside;
    }

    /// Commit trailers: the run and team, and `factory-unit: <id>` when the task builds one unit of a change (the unit's commits are found by it).
    private string Trailers => $"factory-run: {runId}\nfactory-team: {_teamId}" + (task.Unit is { } unit ? $"\nfactory-unit: {unit.Value}" : "");

    private Task<bool> CommitAsync(CancellationToken ct) =>
        svc.Git.CommitAllAsync(worktree, $"{_taskId}: {task.Title}\n\n{Trailers}", ct);

    private ScopedWorkspace Workspace(TurnSignals signals, Factory.Harness.Sandbox.ICommandSandbox? sandbox, IEnumerable<PathPattern> writableAreas) =>
        Workspace(signals, sandbox, writableAreas.ToList());

    private ScopedWorkspace Workspace(TurnSignals signals, Factory.Harness.Sandbox.ICommandSandbox? sandbox, IReadOnlyList<PathPattern> writable) =>
        new(worktree, writable.ToList(), handover.ProtectedPaths.ToList(), svc.Settings.CommandAllowList, signals, sandbox,
            svc.Settings.QualityPolicy is { Mode: not QualityMode.Off } or { Ui: not null } ? ct => FastFindingsAsync(writable, ct) : null,
            svc.Settings.References, referenceMaps: new ReferenceMapSource(HandoverInput.RunMapsFolder(svc.Settings.RunDir(runId)), handover.References.ToList()));

    /// What `check_quality` shows the Implementer: the same ratchet verify applies (and the UI guard's findings), so nothing surprises it there,
    /// plus the paths changed outside the writable ones (which verify would revert). The parts run side by side under one 3 s budget; a part
    /// that does not finish is named as not run and left to verify, so a slow check never holds the turn (and the prompt cache).
    private async Task<string> FastFindingsAsync(IReadOnlyList<PathPattern> writable, CancellationToken ct)
    {
        var policy = svc.Settings.QualityPolicy!;
        var parts = new List<FastCheck.Part>
        {
            new("scope", async c => (await svc.Git.ChangedPathsAsync(worktree, c)).Where(p => !InScope(p, writable)).Select(p => $"- {p} is outside your write paths; verify reverts it").ToList()),
            new("ui", async c => (await UiViolationsAsync(c)).Select(UiLine).ToList()),
        };
        await using var reads = NewReads(ct);
        if (policy.Mode != QualityMode.Off)
        {
            parts.Add(new("quality", async c => await QualityLinesAsync(policy, reads, c)));
            parts.Add(new("allow_list", async c => (await AllowedAsync(reads, Repo, c)).New.Select(AllowedEdges.line).ToList()));
        }
        if (svc.Settings.CodegenHandWritten != QualityMode.Off)
            parts.Add(new("generated_boundary", async c => (await BoundaryFindingsAsync(c) ?? []).Select(f => GeneratedBoundary.line(f)).ToList()));
        // awaited, not ContinueWith(OnlyOnRanToCompletion): that turned a fault in a part into a bare TaskCanceledException.
        var found = await FastCheck.RunAsync(parts, FastCheck.DefaultBudget, ct);
        return found == "no findings" ? "" : found;
    }

    private async Task<List<string>> QualityLinesAsync(QualityPolicy policy, EdgeReads reads, CancellationToken ct) =>
    [
        .. (await QualityGate.EvaluateAsync(svc.Git, worktree, runId, policy.Thresholds, ct, svc.Sandboxes, policy.Coverage)).Select(QualityLine),
        .. (await QualityGate.ForbiddenAsync(svc.Git, worktree, runId, policy.Forbid, ct)).Select(RuleLine),
        .. (await TsGate.CheckAsync(reads, svc.Git, worktree, runId, policy.Forbid, ct)).Select(RuleLine),
        .. (await NamespaceGate.CheckAsync(reads, policy.ForbidNamespaces)).Select(RuleLine),
        .. (await QualityGate.AssertionsAsync(svc.Git, worktree, runId, ct)).Select(AssertionLine),
    ];

    private static string AssertionLine(AssertionDrop d) =>
        $"- {d.File}: {d.After} assertions, {d.Before} on the integration branch; tests must not get weaker (restore them, or add ones that check the new behaviour)";

    private static string RuleLine(RuleViolation v) => $"- {v.Edge.Source} references {v.Edge.Target}: forbidden by the repo's rules ({v.Rule.Why})";

    private static string QualityLine(QualityViolation v) => $"- {v.Function.File}:{v.Function.Line} {v.Function.Name}: {v.Measure} {v.Value:0.#} "
        + (v.Baseline is { } b ? $"(was {b:0.#}; touched code must not get worse)" : $"(limit {v.Limit:0.#} for new code)");

    private async Task<TaskState> ApplyAsync(TaskState state, TaskEvent ev, CancellationToken ct)
    {
        var next = Core.Transition(_limits, state, ev); // throws on an illegal transition: a runner bug, not an agent error
        await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "task", LedgerKinds.TaskEvent,
            TaskId: _taskId, TeamId: _teamId, Element: task.Elements.Select(e => e.Value).FirstOrDefault(),
            Outcome: next.GetType().Name, Payload: Core.EncodeEvent(ev)), ct);
        return next;
    }

    /// Roles whose last turn touched the prompt cache, so their next turn is expected to read it.
    private readonly HashSet<string> _warmRoles = [];

    private ValueTask LogTurnAsync(string stage, string role, ModelTier tier, Microsoft.Extensions.AI.UsageDetails? usage, object detail, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToNode(detail)!.AsObject();
        var modelId = svc.Agents.ModelIdFor(role, tier, _taskId);
        if (modelId is not null) payload["model_id"] = modelId;
        var warm = _warmRoles.Contains(role);
        TurnUsage.AddCache(payload, usage, warm);
        if (TurnUsage.Touched(usage)) _warmRoles.Add(role);
        return svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", stage, LedgerKinds.Turn,
            TaskId: _taskId, TeamId: _teamId, Model: tier.ToString(),
            TokensIn: usage?.InputTokenCount, TokensOut: usage?.OutputTokenCount, Cost: svc.CostOf(modelId, usage),
            Payload: payload.ToJsonString()), ct);
    }

    /// The approach note and the frozen context selection from the task's last task_plan turn.
    private async Task<(string? Note, Selection? Selection)> LastApproachAsync(CancellationToken ct)
    {
        string? note = null;
        Selection? selection = null;
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
        {
            if (e.Kind != LedgerKinds.Turn || e.Stage != "task_plan" || e.TaskId != _taskId || e.Payload is null) continue;
            using var doc = JsonDocument.Parse(e.Payload);
            var root = doc.RootElement;
            if (!root.TryGetProperty("note", out var n)) continue;
            note = n.GetString();
            if (!root.TryGetProperty("context", out var ctx)) { selection = null; continue; }
            var entries = ctx.EnumerateArray().Select(c => new ContextEntry(
                c.GetProperty("path").GetString()!,
                c.GetProperty("reason").ValueKind == JsonValueKind.String
                    ? ContextSource.NewNominated(c.GetProperty("reason").GetString()!)
                    : ContextSource.Default));
            var rejected = root.GetProperty("rejected").EnumerateArray()
                .Select(r => Tuple.Create(r.GetProperty("path").GetString()!, r.GetProperty("reason").GetString()!));
            selection = new Selection(ListModule.OfSeq(entries), ListModule.OfSeq(rejected));
        }
        return (note, selection);
    }
}
