using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Registry;
using Factory.Harness.Sandbox;
using Factory.S2.Executors;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Verify;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// The integration check as one module. `RunAsync` is the full check (checkpoint, resume and the PR gate call it); the executor also
/// uses the drift guards, holdout, UI results, mutants and QA that bracket it, so the whole set of integration checks lives here.
/// Reads only the Workspace, Verify and Ui settings groups. `svc` still supplies the adapters (runner, ledger, sandboxes, gits, QA) and is
/// handed on to the sub-checks that take it (PObserveRun, ApiScenarioCheck, UiAcceptanceHoldout, AcceptanceBaseline).
public sealed class FullCheck(FactoryServices svc, WorkspaceSettings workspace, VerifySettings verifySettings, UiSettings uiSettings)
{
    public FullCheck(FactoryServices svc) : this(svc, svc.Settings.Workspace, svc.Settings.Verify, svc.Settings.Ui) { }

    /// The full check as one callable operation: outcomes of every check, failures included, one at a time on this machine.
    public static async Task<List<VerifyOutcome>> RunAsync(FactoryServices svc, string runId, string integrationPath, CancellationToken ct) =>
        (await new FullCheck(svc).RunWithUiAsync(runId, integrationPath, ct)).Outcomes;

    /// Same as RunAsync, with the UI outcomes separately (the executor's holdout and ui_result need them).
    internal async Task<(List<VerifyOutcome> Outcomes, List<VerifyOutcome> Ui)> RunWithUiAsync(string runId, string integration, CancellationToken ct) =>
        svc.Sandboxes is GatedSandboxFactory gated
            ? await gated.Gate.HoldMachineAsync(() => CheckAsync(runId, integration, ct), ct)
            : await CheckAsync(runId, integration, ct);

    /// The full check: every built unit's gates again, the whole suite, PObserve, acceptance, UI, API scenarios, token lint, decision
    /// checks and the repo contract. One operation for before the PR opens, and for checkpoint and resume (a unit's own check is
    /// only its gates and its TestPlan tests). Returns every outcome and the UI ones separately; nothing here stops at the first failure.
    private async Task<(List<VerifyOutcome> Outcomes, List<VerifyOutcome> Ui)> CheckAsync(string runId, string integration, CancellationToken ct)
    {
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
        else if (SuiteDiscovery.Plan(verifySettings.IntegrationTestCommand, integration) is SuitePlan.Command suite)
            outcomes.Add(await svc.Verify.RunCommandAsync(runId, "integration tests", suite.Item, integration, timeout, ct, suite: true));
        else
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "no_suite",
                payload: JsonSerializer.Serialize(new { reason = "no integration.testCommand and no test project in the repo" }), ct: ct);

        outcomes.AddRange(await PObserveRun.RunAsync(svc, runId, RunFiles.Handover(workspace, runId), integration, timeout, ct));

        if (!RunFiles.Handover(workspace, runId).AcceptanceSpecs.IsEmpty)
            outcomes.Add(await AcceptanceAsync(runId, integration, ct));

        uiOutcomes = await UiChecksAsync(runId, integration, timeout, ct);
        outcomes.AddRange(uiOutcomes);

        // The generated API tests judge the serving repos after their own suites; nothing to do when none were seeded.
        if (!RunFiles.Handover(workspace, runId).ApiScenarios.IsEmpty)
            outcomes.AddRange(await new ApiScenarioCheck(svc).RunAsync(runId, RunFiles.Handover(workspace, runId), RunFiles.ValidatedPlan(workspace, runId).Plan.Tasks, ct));

        if (uiSettings.TokenLintCommand is not null && FSharpOption<string>.get_IsSome(RunFiles.Handover(workspace, runId).DesignTokens))
            outcomes.Add(await TokenLintAsync(runId, integration, ct));

        await DecisionChecksAsync(runId, outcomes, timeout, ct);

        // After both repos' own checks: the contract between them.
        if (split && verifySettings.Contract is { } contract && svc.RepoGits.TryGetValue("Api", out var apiGit) && svc.RepoGits.TryGetValue("Ui", out var uiWs))
            outcomes.AddRange(await ContractGate.RunAsync(svc.Verify, contract, runId,
                apiGit.IntegrationPath(runId), uiWs.IntegrationPath(runId), timeout, ct));

        return (outcomes, uiOutcomes);
    }

    /// Each built unit's tasks' verify entries once more on the integrated branch. Only a change handover has units; others return none.
    private async Task<List<VerifyOutcome>> UnitGatesAsync(string runId, string integration, CancellationToken ct)
    {
        var outcomes = new List<VerifyOutcome>();
        var handover = RunFiles.Handover(workspace, runId);
        if (handover.Units.IsEmpty) return outcomes;
        var built = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct)) built.Add(e);
        var gates = UnitReport.Gates(built);
        foreach (var task in RunFiles.ValidatedPlan(workspace, runId).Plan.Tasks.Where(t => t.Unit is { } u && gates.ContainsKey(u.Value)))
            outcomes.AddRange(await svc.Verify.RunTaskAsync(runId, "integration", task, 1, integration, ct, stage: "unit_regate"));
        return outcomes;
    }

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
    internal async Task<RunFinished?> FrozenSpecsChangedAsync(string runId, string integration, FSharpList<AcceptanceSpec> frozen, Git.GitWorkspace git, CancellationToken ct)
    {
        if (frozen.IsEmpty) return null;
        // Specs an earlier feature merged are on the run's base commit and not in this handover: unchanged, they are not drift.
        var onBase = ListModule.OfSeq((await git.AcceptanceOnBaseAsync(runId, workspace.BaseBranch, ct)).Select(f => Tuple.Create(f.Path, f.Hash)));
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
        var handover = RunFiles.Handover(workspace, runId);
        if (handover.Ui.IsEmpty) return [];
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        return await new UiPageCheck(svc.Ledger, svc.Sandboxes, uiSettings.UiCommand, writesResult: false, runDir: workspace.RunDir(runId), registry: workspace.RegistryRead)
            .RunAsync(runId, handover, RunFiles.ValidatedPlan(workspace, runId).Plan.Tasks, git, integration, timeout, ct);
    }

    internal async Task UiMutantsAsync(string runId, TimeSpan timeout, CancellationToken ct)
    {
        var handover = RunFiles.Handover(workspace, runId);
        if (handover.Ui.IsEmpty) return;
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        try { await new UiMutantCheck(svc.Ledger, svc.Sandboxes, UiPageCheck.JsonOnly(uiSettings.UiCommand), uiSettings.UiMutantsMax).RunAsync(runId, handover, handover.DesignTokens, git, timeout, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await svc.LogAsync(runId, "ui_mutants", LedgerKinds.Verify, outcome: "could_not_run",
                payload: JsonSerializer.Serialize(new { reason = e.Message }), ct: ct);
        }
    }

    internal async Task<HoldoutRun> HoldoutAsync(string runId, string integration, TimeSpan timeout, CancellationToken ct)
    {
        var handover = RunFiles.Handover(workspace, runId);
        if (handover.Ui.IsEmpty) return new HoldoutRun([], []);
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var tasks = RunFiles.ValidatedPlan(workspace, runId).Plan.Tasks;
        var page = await new UiHoldoutCheck(svc.Ledger, svc.Sandboxes, workspace.RegistryRead, uiSettings.UiHoldoutCommand)
            .RunAsync(runId, handover, tasks, git, timeout, ct);
        // The acceptance cases marked holdout: generated by designc, judged in their own scratch copy.
        var acceptance = await new UiAcceptanceHoldout(svc, workspace.DesigncDir).RunAsync(runId, handover, tasks, git, timeout, ct);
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
    internal async Task WriteUiResultsAsync(string runId, string integration, List<VerifyOutcome> uiOutcomes, HoldoutRun? holdout, CancellationToken ct)
    {
        var handover = RunFiles.Handover(workspace, runId);
        if (handover.Ui.IsEmpty) return;
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var commit = await git.HeadAsync(integration, ct);
        var page = new UiPageCheck(svc.Ledger, svc.Sandboxes, uiSettings.UiCommand, writesResult: false);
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
    internal async Task<RunFinished?> UiBaselinesChangedAsync(string runId, string integration, CancellationToken ct)
    {
        var drift = await UiContractSeed.DriftAsync(integration, workspace.RunDir(runId), ct);
        if (drift.Count == 0) return null;
        await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "ui_baselines_modified",
            payload: JsonSerializer.Serialize(new { drift }), ct: ct);
        var git = svc.RepoGits.Count > 0 && svc.RepoGits.GetValueOrDefault("Ui") is { } ui ? ui : svc.Git;
        var commit = await git.HeadAsync(integration, ct);
        foreach (var screen in UiOverlay.pages(RunFiles.Handover(workspace, runId).Ui))
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.UiResult, outcome: "fail",
                payload: JsonSerializer.Serialize(new { screen = screen.Screen, commit, outcome = "fail" }), ct: ct);
        return new RunFinished(runId, "integration_failed",
            "The approved UI files changed after they were seeded:\n" + string.Join("\n", drift.Select(l => "- " + l)));
    }

    /// The generated contract code is the Factory's: any file under generated/contracts/ (csharp and ts) that differs from what was seeded (or is new) fails the run.
    internal async Task<RunFinished?> GeneratedCodeChangedAsync(string runId, CancellationToken ct)
    {
        var drift = CodegenPhase.Drift(workspace, svc.Git, svc.RepoGits, runId);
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
        if (Directory.Exists(workspace.RegistryRead))
        {
            var decisions = RunFiles.Handover(workspace, runId).Decisions;
            // `p check` runs a compiled model and the registry holds sources: compile each project once, in the sandbox, in its own
            // folder of a scratch copy. Any project that fails to compile fails the run; its checks then run against the registry as before.
            string? pModel = null;
            IReadOnlyList<PModel.Project> pProjects = [];
            if (decisions.Any(d => d.Checks.Any(c => c.Kind == "p"))
                && PModel.Prepare(workspace.RegistryRead, Path.Combine(workspace.RunDir(runId), "p-model")) is { } prepared)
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
                        outcomes.Add(await svc.Verify.RunCommandAsync(runId, $"{d.Id.Value} [{check.Kind}]", check.Run, workspace.RegistryRead, timeout, ct, d.Id.Value));
                }
        }
        else
            await svc.LogAsync(runId, "integration_verify", LedgerKinds.Verify, outcome: "skipped_decision_checks",
                payload: JsonSerializer.Serialize(new { reason = $"registry not found at {workspace.RegistryPath}" }), ct: ct);
    }

    /// The handover's frozen design tokens must be well formed and keep text at or above the minimum; then the
    /// raw-value lint runs over the integrated worktree. Each violation is a TranslationError on the
    /// tasks whose `writes` cover the file, ledgered as token_lint_violation per task.
    private async Task<VerifyOutcome> TokenLintAsync(string runId, string integration, CancellationToken ct)
    {
        var tokens = DesignTokens.parse(RunFiles.Handover(workspace, runId).DesignTokens.Value);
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

        var (outcome, violations) = await svc.Verify.TokenLintAsync(runId, uiSettings.TokenLintCommand!, integration, ct);
        if (violations.Count == 0) return outcome;

        var tasks = RunFiles.ValidatedPlan(workspace, runId).Plan.Tasks;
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
        var handover = RunFiles.Handover(workspace, runId);
        var finalTests = new List<Factory.Harness.Verify.PlaywrightReport.TestResult>();
        var (outcome, failures, _) = await svc.Verify.AcceptanceAsync(runId, verifySettings.AcceptanceCommand, integration,
            handover.AcceptanceSpecs.Select(a => a.Path).ToList(), ct, tests: finalTests);
        await AcceptanceBaseline.CompareAsync(svc, runId, handover, finalTests, ct); // "still works": passed before this run too
        if (failures.Count == 0) return outcome;

        var commit = await svc.Git.HeadAsync(integration, ct);
        var tasks = RunFiles.ValidatedPlan(workspace, runId).Plan.Tasks;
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
    internal async Task<RunFinished?> QaAsync(string runId, string integration, CancellationToken ct)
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
