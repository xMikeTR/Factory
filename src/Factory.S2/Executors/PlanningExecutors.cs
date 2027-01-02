using Factory.Harness.Registry;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.S2.Teams;
using Microsoft.Agents.AI.Workflows;

namespace Factory.S2.Executors;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

// Executors declare routes and sent types in ConfigureProtocol by hand. The [MessageHandler] source
// generator (Microsoft.Agents.AI.Workflows.Generators) needs the .NET 10 Roslyn host, and explicit
// routes keep each executor's message contract readable in one place.

/// Turns the handover package into plan.json with the planner agent. On rejection it gets the
/// validator's errors verbatim and tries again, up to MaxPlannerAttempts.
internal sealed class PlannerExecutor(FactoryServices svc) : Executor("Planner")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<StartRun>(HandleStartAsync)
            .AddHandler<PlanRejected>(HandleRejectedAsync))
        .SendsMessage<PlanDraft>()
        .SendsMessage<RunFinished>();

    private async ValueTask HandleStartAsync(StartRun msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var runDir = svc.Settings.Workspace.RunDir(msg.RunId);
        Directory.CreateDirectory(runDir);
        var handoverCopy = svc.Settings.Workspace.HandoverCopyPath(msg.RunId);
        if (!File.Exists(handoverCopy)) File.Copy(msg.HandoverPath, handoverCopy);
        var handover = RunFiles.Handover(svc.Settings, msg.RunId); // fail fast on a malformed package
        HandoverInput.CopyUiPreviewsToRun(handover, msg.HandoverPath, runDir);
        HandoverInput.CopyReferenceMapsToRun(handover, msg.HandoverPath, runDir);
        HandoverInput.CopyAcceptanceSpecsToRun(handover, msg.HandoverPath, runDir);
        // A resume is a new attempt, and names the procedures it runs with: each trace says which prompts and policies ran it.
        await svc.LogAsync(msg.RunId, "start", LedgerKinds.RunStarted,
            payload: Procedures.RunStartedPayload(Procedures.Fingerprint(AppContext.BaseDirectory, svc.Settings.Workspace.RepoPath), msg.ResumeArgs, svc.Agents.Policy.Loaded), ct: cancellationToken);
        // Once per run: a resume reads the row back and does not write it again.
        if (!handover.UiUnchecked.IsEmpty)
        {
            var written = false;
            await foreach (var e in svc.Ledger.ReadAsync(msg.RunId, cancellationToken))
                if (e.Kind == LedgerKinds.UiSkipped) { written = true; break; }
            if (!written) await svc.LogAsync(msg.RunId, "start", LedgerKinds.UiSkipped, payload: HandoverChecks.UiSkippedPayload(handover), ct: cancellationToken);
        }

        // The same, for the controls that stage a write with no data (UiRouteCheck): said once, for `explain`.
        if (UiRouteCheck.NotesPayload(handover) is { } routeNotes)
        {
            var noted = false;
            await foreach (var e in svc.Ledger.ReadAsync(msg.RunId, cancellationToken))
                if (e.Kind == LedgerKinds.UiRouteNote) { noted = true; break; }
            if (!noted) await svc.LogAsync(msg.RunId, "start", LedgerKinds.UiRouteNote, payload: routeNotes, ct: cancellationToken);
        }

        // Zero model calls: a design that cannot be planned fails here, not after the planner's attempts. A stored plan skips it (the validator decides).
        if (!File.Exists(svc.Settings.Workspace.PlanPath(msg.RunId)) && Core.PlanPreflight(handover) is { Length: > 0 } blocked)
        {
            await context.SendMessageAsync(new RunFinished(msg.RunId, "plan_preflight", string.Join("\n", blocked)), cancellationToken: cancellationToken);
            return;
        }

        // Also zero model calls: frozen acceptance checks that cannot start (a runner, config or package missing) stop the run here with the cause.
        if (!File.Exists(svc.Settings.Workspace.PlanPath(msg.RunId)) && !handover.AcceptanceSpecs.IsEmpty)
        {
            var uiRepo = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } uiWs ? uiWs : svc.Git;
            if (await RunnableChecksPreflight.RefusalAsync(uiRepo.RepoPath, svc.Settings.Workspace.BaseBranch, svc.Settings.Verify.AcceptanceCommand,
                    HandoverInput.RunSpecsFolder(runDir), handover, cancellationToken) is { } unrunnable)
            {
                await context.SendMessageAsync(new RunFinished(msg.RunId, "checks_unrunnable", unrunnable), cancellationToken: cancellationToken);
                return;
            }
        }

        await svc.StageAsync(msg.RunId, "planning", "planning the tasks", ct: cancellationToken);

        if (Factory.Harness.Policy.QualityPolicyFile.UnknownAllowListRepos(svc.Settings.Verify.QualityPolicy, svc.Settings.Workspace.RepoNames) is { Count: > 0 } badRepos)
            throw new FactoryRejectedException(".factory/policy.yaml quality.allowList is invalid", [.. badRepos]);

        // Generated contract code is an input to planning, not a nicety: no plan is drafted without it (when there is something to generate).
        if (await new CodegenPhase(svc.Settings.Codegen, svc.Settings.Workspace, svc.CodeGenerator, svc.Git, svc.RepoGits, svc.Ledger).GenerateAsync(msg.RunId, handover, cancellationToken) is { } codegenFailed)
        {
            await context.SendMessageAsync(codegenFailed, cancellationToken: cancellationToken);
            return;
        }

        // Baseline probe (FACTORY_PROBE=1): which elements the base branch already satisfies, before anything is planned.
        await BaselineProbe.RunAsync(svc, msg.RunId, handover, msg.HandoverPath, cancellationToken);
        // Which visible frozen tests already pass on the base: runs in the background while the planner drafts, never blocks (read at integration verify).
        AcceptanceBaseline.Start(svc, msg.RunId, handover, cancellationToken);

        // Regeneration: start from the previous run's plan, stamped with this freeze. The validator
        // still decides; if the plan no longer fits the handover, the planner redrafts as usual.
        await SeedFromEarlierPlanAsync(msg, handover, cancellationToken);

        // Resume: a stored plan that still validates is reused, not regenerated.
        if (File.Exists(svc.Settings.Workspace.PlanPath(msg.RunId)))
        {
            await context.SendMessageAsync(new PlanDraft(msg.RunId, 0), cancellationToken: cancellationToken);
            return;
        }

        File.Delete(LastErrorsPath(msg.RunId)); // a fresh drafting round compares only with its own attempts
        await DraftAsync(msg.RunId, 1, previous: null, errors: null, context, cancellationToken);
    }

    /// A run --since: the earlier plan is reused unless the design changed in a way no old task describes (an element added or removed, a
    /// changed one nobody covers, another work item or scope). Then no plan is seeded and no `since` is kept, so the planner redrafts
    /// and every task of the new plan runs. The reasons are ledgered and printed.
    private async Task SeedFromEarlierPlanAsync(StartRun msg, Handover handover, CancellationToken ct)
    {
        var runId = msg.RunId;
        if (msg.Since is not { } since || File.Exists(svc.Settings.Workspace.PlanPath(runId))) return;
        var earlier = await File.ReadAllTextAsync(svc.Settings.Workspace.PlanPath(since), ct);
        // A repair keeps its blamed-task selection: it never redrafts here.
        var reasons = File.Exists(svc.Settings.Workspace.RepairPath(runId)) ? [] : Core.RedraftReasons(RunFiles.Handover(svc.Settings, since), handover, earlier);
        if (reasons.Length > 0)
        {
            foreach (var reason in reasons) await Console.Error.WriteLineAsync($"redraft: {reason}");
            await svc.LogAsync(runId, "regenerate", LedgerKinds.Plan, outcome: "redraft: the earlier plan is not reused",
                payload: JsonSerializer.Serialize(new { since, reasons }), ct: ct);
            return;
        }
        var plan = JsonNode.Parse(earlier)!;
        plan["handover"] = new JsonObject { ["id"] = handover.Id, ["digest"] = handover.Digest };
        await File.WriteAllTextAsync(svc.Settings.Workspace.SincePath(runId), since, ct);
        await File.WriteAllTextAsync(svc.Settings.Workspace.PlanPath(runId), plan.ToJsonString(), ct);
    }

    private async ValueTask HandleRejectedAsync(PlanRejected msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var errors = Core.NormaliseErrors(msg.Errors);
        var lastPath = LastErrorsPath(msg.RunId);
        var repeated = File.Exists(lastPath) && JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(lastPath, cancellationToken))!.SequenceEqual(errors);
        if (repeated || msg.Attempt >= svc.Settings.Tasks.MaxPlannerAttempts)
        {
            var head = repeated
                ? "The planner repeated the same errors, so it stopped early:\n- "
                : $"planner did not produce a valid plan in {msg.Attempt} attempts:\n- ";
            var detail = head + string.Join("\n- ", msg.Errors);
            if (Core.PlanGuidance(msg.Errors) is { } guidance) detail += "\n" + guidance;
            await context.SendMessageAsync(new RunFinished(msg.RunId, "plan_rejected", detail), cancellationToken: cancellationToken);
            return;
        }
        await File.WriteAllTextAsync(lastPath, JsonSerializer.Serialize(errors), cancellationToken);
        var previous = File.Exists(svc.Settings.Workspace.PlanPath(msg.RunId)) ? await File.ReadAllTextAsync(svc.Settings.Workspace.PlanPath(msg.RunId), cancellationToken) : null;
        await DraftAsync(msg.RunId, msg.Attempt + 1, previous, msg.Errors, context, cancellationToken);
    }

    private string LastErrorsPath(string runId) => Path.Combine(svc.Settings.Workspace.RunDir(runId), "plan-last-errors.json");

    private async Task DraftAsync(string runId, int attempt, string? previous, string[]? errors, IWorkflowContext context, CancellationToken ct)
    {
        var handoverJson = await File.ReadAllTextAsync(svc.Settings.Workspace.HandoverCopyPath(runId), ct);
        using var schema = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "prompts", "plan.schema.json"), ct));
        // Whether each page gets a generated machine file is decided here, from the base branch, so the plan is drafted knowing it; the seed keeps it.
        if (UiOverlay.pages(RunFiles.Handover(svc.Settings, runId).Ui).Any(p => p.Machine is not null) || RunFiles.Handover(svc.Settings, runId).Ui.Any(s => s.Layout is not null))
        {
            var uiGit = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
            await using var baseline = await uiGit.BaselineCheckoutAsync(runId, ct, svc.Settings.Workspace.BaseBranch);
            UiContractSeed.DecideMachines(RunFiles.Handover(svc.Settings, runId), svc.Settings.Workspace.RunDir(runId), baseline.Path);
        }
        // Where each popup with a planned layout goes is decided against the repo that owns its file and kept the same way.
        await UiPlacements.DecideLayoutsAsync(svc, runId, ct);
        var handover = RunFiles.Handover(svc.Settings, runId);

        var brief = $"""
            ## Handover package
            ```json
            {handoverJson}
            ```
            """;
        if (Core.WriteScopeBrief(handover) is { } writeScope)
            brief += "\n\n" + writeScope.TrimEnd();
        // Only when something was generated: otherwise the brief is byte-identical to what it always was.
        if (CodegenPhase.BriefSection(handover, CodegenPhase.GeneratedFiles(svc.Settings.Workspace.RunDir(runId))) is { } generated)
            brief += "\n\n" + generated.TrimEnd();
        if (Briefs.EventsSection(handover, CodegenPhase.GeneratedFiles(svc.Settings.Workspace.RunDir(runId))) is { } events)
            brief += "\n\n" + events.TrimEnd();
        if (UiGeneratedTestsBrief.Section(handover) is { } uiTests)
            brief += "\n\n" + uiTests.TrimEnd();
        if (UiGeneratedTestsBrief.MachineFileSection(handover) is { } machineFiles)
            brief += "\n\n" + machineFiles.TrimEnd();
        if (UiGeneratedTestsBrief.PopupFilesSection(await UiPlacements.PopupFilesToBuildAsync(svc, handover, runId, ct)) is { } popupFiles)
            brief += "\n\n" + popupFiles.TrimEnd();
        if (BaselineProbe.Brief(svc.Settings, runId) is { } probe)
            brief += "\n\n" + probe.TrimEnd();
        var mapSource = new ReferenceMapSource(HandoverInput.RunMapsFolder(svc.Settings.Workspace.RunDir(runId)), handover.References.ToList());
        if (ReferenceMaps.BriefSection(mapSource) is { } refMaps)
            brief += "\n\n" + refMaps.TrimEnd();
        if (errors is not null)
            brief += $"""


                ## Your previous turn ended without an accepted plan. Fix every one of these and submit the whole plan again.
                - {string.Join("\n- ", errors)}
                """ + (previous is null ? "" : $"""


                ```json
                {previous}
                ```
                """);

        var pagesMissing = await UiPlacements.PagesMissingPlacementsAsync(svc, handover, runId, ct);
        var popupFilesToBuild = await UiPlacements.PopupFilesToBuildAsync(svc, handover, runId, ct);
        var nearLimit = await Quality.FileSizeGate.NearLimitFilesAsync(svc, runId, ct);
        var signals = new TurnSignals();
        var ws = new ScopedWorkspace(svc.Settings.Workspace.RepoPath, [], [], [], signals, referenceMaps: mapSource);
        var agent = svc.Agents.Create(new AgentScope(runId, Roles.Planner), ModelTier.Frontier, Briefs.Prompt("planner"),
            ws.PlannerTools(schema.RootElement, plan => Core.ValidatePlan(handover, plan, svc.Settings.Workspace.RepoNames, pagesMissing, nearLimit, svc.Settings.Verify.FileSizeRule.MaxLines, popupFilesToBuild).Errors), TurnBudget.ForPlanning("submit_plan"));
        var response = await agent.RunAsync(brief, cancellationToken: ct);

        if (signals.SubmittedPlan is { } plan) await File.WriteAllTextAsync(svc.Settings.Workspace.PlanPath(runId), plan, ct);
        else File.Delete(svc.Settings.Workspace.PlanPath(runId));
        await svc.Ledger.AppendAsync(new LedgerEvent(runId, "S2", "plan", LedgerKinds.Plan, Outcome: "drafted",
            Model: "frontier", TokensIn: response.Usage?.InputTokenCount, TokensOut: response.Usage?.OutputTokenCount,
            Payload: JsonSerializer.Serialize(new { attempt })), ct);

        await context.SendMessageAsync(new PlanDraft(runId, attempt), cancellationToken: ct);
    }

}

/// Deterministic gate on the planner's output. The planner proposes; this decides.
internal sealed class PlanValidatorExecutor(FactoryServices svc) : Executor("PlanValidator")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<PlanDraft>(HandleAsync))
        .SendsMessage<PlanAccepted>()
        .SendsMessage<PlanRejected>();

    private async ValueTask HandleAsync(PlanDraft msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var path = svc.Settings.Workspace.PlanPath(msg.RunId);
        var handover = RunFiles.Handover(svc.Settings, msg.RunId);
        var validation = File.Exists(path)
            ? Core.ValidatePlan(handover, await File.ReadAllTextAsync(path, cancellationToken), svc.Settings.Workspace.RepoNames, await UiPlacements.PagesMissingPlacementsAsync(svc, handover, msg.RunId, cancellationToken), await Quality.FileSizeGate.NearLimitFilesAsync(svc, msg.RunId, cancellationToken), svc.Settings.Verify.FileSizeRule.MaxLines, await UiPlacements.PopupFilesToBuildAsync(svc, handover, msg.RunId, cancellationToken))
            : new PlanValidation(null!, ["No plan was submitted: call submit_plan with the whole plan."]);
        // The probe's rule joins the validator's: a task only on satisfied elements needs a stated reason.
        if (validation.IsValid && BaselineProbe.PlanErrors(svc.Settings, msg.RunId, await File.ReadAllTextAsync(path, cancellationToken)) is { Length: > 0 } probeErrors)
            validation = new PlanValidation(null!, probeErrors);

        await svc.LogAsync(msg.RunId, "plan_validate", LedgerKinds.Plan,
            outcome: validation.IsValid ? "accepted" : "rejected",
            payload: JsonSerializer.Serialize(new { msg.Attempt, validation.Errors }), ct: cancellationToken);

        if (validation.Warnings.Length > 0)
            await svc.LogAsync(msg.RunId, "plan_validate", LedgerKinds.Plan, outcome: "file_size_code_area_too_narrow",
                payload: JsonSerializer.Serialize(new { msg.Attempt, validation.Warnings }), ct: cancellationToken);

        object next = validation.IsValid
            ? new PlanAccepted(msg.RunId)
            : new PlanRejected(msg.RunId, Math.Max(msg.Attempt, 1), validation.Errors);
        await context.SendMessageAsync(next, cancellationToken: cancellationToken);
    }
}

/// Teams and waves (pure F#), the integration branch, then one wave at a time.
internal sealed class DispatchExecutor(FactoryServices svc) : Executor("Dispatcher")
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocol) => protocol
        .ConfigureRoutes(routes => routes
            .AddHandler<PlanAccepted>(HandleAcceptedAsync)
            .AddHandler<WaveCompleted>(HandleWaveCompletedAsync))
        .SendsMessage<WaveReady>()
        .SendsMessage<IntegrationReady>();

    private async ValueTask HandleAcceptedAsync(PlanAccepted msg, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        await AcceptanceBaseline.CompleteAsync(msg.RunId); // before any task starts: its sandbox is done, so nothing else shares the port
        var dispatch = RunFiles.Dispatch(svc.Settings, msg.RunId);
        var json = Core.DispatchJson(dispatch);
        await File.WriteAllTextAsync(svc.Settings.Workspace.DispatchPath(msg.RunId), json, cancellationToken);
        await svc.LogAsync(msg.RunId, "dispatch", LedgerKinds.Dispatch, outcome: $"{dispatch.Waves.Length} waves", payload: json, ct: cancellationToken);
        // FACTORY_ROUTING=catalog: every (task, role) is routed once, before any wave; a pair with no eligible model refuses the run
        await svc.Router.RouteAsync(msg.RunId, RunFiles.Handover(svc.Settings, msg.RunId), RunFiles.ValidatedPlan(svc.Settings, msg.RunId).Plan.Tasks, logRows: true, cancellationToken);
        await RegenerationAsync(msg.RunId, cancellationToken);

        // A split project cuts an integration branch in every repo; a single-repo run, the one.
        foreach (var git in svc.RepoGits.Count > 0 ? svc.RepoGits.Values : [svc.Git])
            await git.EnsureIntegrationAsync(msg.RunId, svc.Settings.Workspace.BaseBranch, cancellationToken);
        // The generated contract code (read-only to agents, drift-checked), seeded before any task starts.
        await new CodegenPhase(svc.Settings.Codegen, svc.Settings.Workspace, svc.CodeGenerator, svc.Git, svc.RepoGits, svc.Ledger).SeedAsync(msg.RunId, cancellationToken);
        await SkeletonSeed.SeedAsync(svc.Settings.Codegen, svc.Settings.Workspace, svc.Git, svc.RepoGits, svc.Ledger, msg.RunId, RunFiles.Handover(svc.Settings, msg.RunId), cancellationToken); // gap files (codegen.skeletons: on), after the contracts they implement
        // The ui: check's spec, manifests, approved pictures and page test, once, by the Factory, in the repo that holds the UI.
        var uiHandover = RunFiles.Handover(svc.Settings, msg.RunId);
        if (!uiHandover.Ui.IsEmpty)
        {
            var uiGit = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
            var machines = await UiContractSeed.SeedAsync(uiGit, msg.RunId, uiGit.IntegrationPath(msg.RunId), uiHandover, svc.Settings.Workspace.RunDir(msg.RunId), cancellationToken);
            foreach (var m in machines)
                await svc.LogAsync(msg.RunId, "dispatch", LedgerKinds.UiMachineFile, outcome: m.File is null ? "skipped" : "generated",
                    payload: JsonSerializer.Serialize(new { screen = m.Screen, file = m.File, reason = m.Reason }), ct: cancellationToken);
        }
        // The frozen acceptance specs (and fixtures), in the repo that holds the UI: the gate's own files, never the agents'.
        if (!uiHandover.AcceptanceSpecs.IsEmpty)
        {
            var specGit = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
            var replaced = await AcceptanceSeed.SeedAsync(specGit, msg.RunId, specGit.IntegrationPath(msg.RunId), uiHandover, svc.Settings.Workspace.RunDir(msg.RunId), cancellationToken);
            if (replaced.Count > 0)
                await svc.LogAsync(msg.RunId, "dispatch", LedgerKinds.AcceptanceReplaced, outcome: "replaced",
                    payload: System.Text.Json.JsonSerializer.Serialize(new { paths = replaced, reason = "an earlier Factory run seeded exactly these files (seed record or git history)" }), ct: cancellationToken);
        }
        await NextAsync(msg.RunId, 0, dispatch, context, cancellationToken);
    }

    /// A run --since an earlier freeze: decide once which tasks re-run, from the decisions that changed.
    private async Task RegenerationAsync(string runId, CancellationToken ct)
    {
        var s = svc.Settings;
        if (!File.Exists(s.Workspace.SincePath(runId)) || File.Exists(s.Workspace.RegenerationPath(runId))) return;
        var since = (await File.ReadAllTextAsync(s.Workspace.SincePath(runId), ct)).Trim();
        var plan = RunFiles.ValidatedPlan(svc.Settings, runId);
        if (File.Exists(s.Workspace.RepairPath(runId))) // a repair re-runs the blamed tasks, whatever the decisions did
        {
            var repair = JsonSerializer.Deserialize<RepairFile>(await File.ReadAllTextAsync(s.Workspace.RepairPath(runId), ct))!;
            var rerun = repair.Feedback.Keys.ToArray();
            var repairJson = JsonSerializer.Serialize(new RegenerationFile(since, [], rerun));
            await File.WriteAllTextAsync(s.Workspace.RegenerationPath(runId), repairJson, ct);
            await svc.LogAsync(runId, "regenerate", LedgerKinds.Plan,
                outcome: $"repair of {repair.Of}: {rerun.Length} of {plan.Plan.Tasks.Length} tasks re-run", payload: repairJson, ct: ct);
            return;
        }
        var r = Core.Regenerate(RunFiles.Handover(svc.Settings, since), plan);
        var json = JsonSerializer.Serialize(new RegenerationFile(since,
            r.Changed.Select(d => d.Value).ToArray(), r.Rerun.Select(t => t.Value).ToArray(),
            r.Reasons.Select(x => new RerunReasonFile(x.Input, x.Id, x.Tasks.Select(t => t.Value).ToArray())).ToArray()));
        foreach (var line in Core.RegenerationLines(r)) await Console.Error.WriteLineAsync(line);
        await File.WriteAllTextAsync(s.Workspace.RegenerationPath(runId), json, ct);
        await svc.LogAsync(runId, "regenerate", LedgerKinds.Plan,
            outcome: $"{r.Rerun.Length} of {plan.Plan.Tasks.Length} tasks re-run", payload: json, ct: ct);
    }

    private ValueTask HandleWaveCompletedAsync(WaveCompleted msg, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        new(NextAsync(msg.RunId, msg.WaveIndex + 1, RunFiles.Dispatch(svc.Settings, msg.RunId), context, cancellationToken));

    private static async Task NextAsync(string runId, int index, DispatchPlan dispatch, IWorkflowContext context, CancellationToken ct)
    {
        object next = index < dispatch.Waves.Length
            ? new WaveReady(runId, index, [])
            : new IntegrationReady(runId);
        await context.SendMessageAsync(next, cancellationToken: ct);
    }
}
