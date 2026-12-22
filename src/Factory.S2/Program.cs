using Factory.Core;
using Factory.Harness;
using Factory.Harness.Governance;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.Harness.Telemetry;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Setup;
using Factory.S2.Teams;
using Factory.S2.Verify;
using static Factory.S2.CliOptions;
using static Factory.S2.ServiceWiring;

// factory-s2 setup [--provider p --project x --region r --gateway-url u --gateway-timeout s --model-frontier m --model-standard m --model-small m --reviewer-model m --reviewer-same-family --yes]   the setup wizard: writes ~/.config/factory/factory.json (FACTORY_CONFIG), never a secret, no model call unless you answer yes to the test
// factory-s2 config show | set <NAME> <value> | unset <NAME>   the config file's FACTORY_* values, with their source (env / file / default)
// factory-s2 doctor   checks the effective configuration and the tools a run needs; one line per problem with its fix; exit 0 fine, 1 problems; no model call
// factory-s2 validate --handover h.json --plan plan.json      deterministic, no agents, no git
// factory-s2 check <handover dir | handover.json> [--registry ../registry] [--repo .] [--reference key=path]... [--json]   everything `run` would refuse the handover for, before any run, from the same functions; no model call; exit 0 ok, 1 errors, 2 usage. Also `check --elements e.json --handover-yaml h.yaml` (a draft: staged in a temp dir). --json prints {"ok","errors":[{"code","element"?,"decision"?,"message","fix"}],"warnings":[...]}
// factory-s2 dispatch --handover h.json --plan plan.json      prints teams and waves
// factory-s2 run --handover <h.json | designc handover dir> --repo . [--registry ../registry] [--base main] [--run-id id] [--github | --azdo] [--since <previous run id>] [--repair <integration_failed run id> [--diagnose]]
// factory-s2 qa --repo . --run-id <id> [--base main]   follow-up QA: the run's protected tests, measured again, no author
// factory-s2 digest --registry ../registry [--repo .] [--base main] [--last-look <epoch ms>] [--wip 3] [--notify-state <file>: print NOTIFY for new Needs/Failed rows only]   Needs decision / Failed a gate / Done / Waiting
// factory-s2 pull-plan --registry ../registry [--repo .] [--base main] [--wip 3]   what the scheduler would pull now and why the rest waits (nothing is pulled)
// factory-s2 metrics --registry ../registry [--repo .] [--base main]   S4 work metrics: throughput, lead time, human wait, deferrals, re-check rate, escapes
// factory-s2 jira-mirror --registry ../registry [--snapshot jira.json] [--state f] [--apply [--comment] | --applied] [--no-flag]   one-way ledger -> Jira plan; drift is flagged, never overwritten
// factory-s2 explain [run-id] [--repo .] [--json] [--save]   why a run ended the way it did: outcome and where it stopped, the cause, what to do next, a short timeline and the raw files; read-only (no model, no network, no docker); no run id is the latest run in the repo; --json prints the structure the registry run_ended carries as payload.explanation; --save writes explain.md into the run folder
// factory-s2 budget --repo . [--registry ../registry] [--no-report]   per-item token spend vs .factory/policy.yaml budget:; writes item_budget rows; exit 2 when an item is exceeded; `run` refuses a new run for an exceeded item (exit 4)
// factory-s2 budget-import --repo . [--prices <file>] [--spend <file>]   vendor-neutral import (CSV or JSON, schemas/budget-import.schema.json): effective-dated prices replace catalog placeholders, spend feeds budget.userMonthlyCost
// factory-s2 router-stats --repo . [--role implementer] [--json]   what the run ledgers have taught the model router: successes, failures, mean tokens and cost per success (catalog prices) per model, role and size
// factory-s2 parity --registry ../registry --item W-1 [--repo .] [--designc <dir>|FACTORY_DESIGNC_DIR] [--base-url <new app>] [--adapter web|fixture:<file>]   designc's recorder on the next side at the clean HEAD (appends parity_result), then parity-decisions; exit 0 pass, 1 fail, 3 could not run, 2 error
// factory-s2 features [--profile <name>: a saved run profile, see `setup profile`; options given here win] --registry <dir> [--handover <dir>] --repo <dir> --designc <dir>|FACTORY_DESIGNC_DIR --start "<command>" [--start ...] --base-url <url> [--api-base-url <url>] [--start-timeout 60] [--feature <id>|all] [--journey <id>] [--item W-1] [--adapter web|fixture:<file>] [--param name=value]... [--out <dir>]   starts the app itself (refuses a URL already served), runs each feature journey through designc's feature-run, reads back its effect and records one feature_result per feature at the clean HEAD via designc record; --handover reads the journeys from a frozen handover (hashes checked; with no --registry nothing is recorded); --item needs --registry; exit 0 pass, 1 fail, 3 could not run, 2 error (nothing recorded)
// factory-s2 preview --registry <dir> --screen <screen> --repo <app> [--designc <dir>|FACTORY_DESIGNC_DIR]   renders the screen's spec with the app's library in the runner image (scratch worktree at HEAD, FACTORY_UI_PREVIEW_CMD) into <registry>/ui/previews/<screen>/ and appends ui_preview_rendered; exit 0 rendered, 3 could not run, 2 error
// factory-s2 parity-decisions --registry ../registry   one open needs_decision (A build like legacy / B ask the PO) per scenario whose latest parity_result failed; exit 2 when any was raised
// factory-s2 gate-shadow --cases cases.json [--repo .]   the QA gate's jira.transition policy against recorded kit decisions: logs what it would allow or deny (nothing enforced) and lists where it disagrees with the kit
// factory-s2 intake --registry ../registry --id BUG-1 --summary "..." --spec tests/acceptance/<element>/<AC>.spec.ts --origin spec_gap|design_error|translation_error|gate_gap --ref <requirement|decision|task|gate> --gate "<new or strengthened gate>" [--strengthens <gate>] [--caught-by pipeline|scenario (a scenario escape is always spec_gap)]   closes a bug as an escape row
// factory-s2 mutation-full --repo . --run-id <id>   the whole-solution Stryker.NET run on a merged run's commit (report only, FACTORY_MUTATION_FULL_TIMEOUT_MIN, default 120); refused until `close` recorded the merge
// factory-s2 ci-report --repo . --run-id <id> --check "<CI check>" --log <file | -> [--file a.cs,b.cs | --task T-001] [--commit sha]   a CI failure after the run ended, blamed on the tasks whose write paths own the files; then run --repair <id> (at most FACTORY_MAX_FIX_ROUNDS rounds, default 2)
// factory-s2 verify --repo . --run-id <id> --check "T-001: <check name>" --by <you> [--outcome done|deferred] [--note "why"]   records a manual check; run again with --run-id <id> to reach the merge (Tiered: --by must be an approver; deferred needs --note)
// factory-s2 run|rerun ... [--reference key=path]...   binds each read-only reference the handover names (a legacy app) to a folder outside the repo; agents read it with read_reference/list_reference and never write it
// factory-s2 rerun --handover <h.json | dir> --plan plan.json --task T-001 [--k 3] --repo . [--base main]   k fresh attempts, no merge

var cmd = args.FirstOrDefault() ?? "help";
var opts = ParseOptions(args.Skip(1).ToArray());
// `--repo` may repeat as Name=path pairs; every command then works on the primary (first) one, `run` also gets the map.
var repoMap = RepoMap.FromArgs(args);
if (repoMap.Errors.Count > 0) throw new ArgumentException(string.Join("; ", repoMap.Errors));
if (repoMap.Primary is not null) opts["repo"] = repoMap.Primary;

try
{
    // The user-level config file (factory-s2 setup) fills in FACTORY_* variables that are unset, before anything reads the environment.
    // setup, config and doctor read the file themselves, so they can say where each value comes from.
    if (cmd is not ("setup" or "config" or "doctor" or "help"))
        FactoryConfigFile.ApplyToProcess(SetupContext.ConfigPathFrom(
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? ""),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    // The docker sandbox needs a container engine on the PATH (on Windows also a running podman machine with the image and enough memory): one line and the fix, exit 2, before anything starts.
    if (cmd is "preview" or "replay" or "run")
    {
        IReadOnlyList<string> sandboxNames;
        try { sandboxNames = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")); }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
        if (await SandboxPreflight.ProblemAsync(sandboxNames, localFallbackOk: cmd == "run" && sandboxNames.Contains("local"), OperatingSystem.IsWindows(),
                n => ExecutableLookup.FindOnProcessPath(n) is not null, ContainerEngine.Name, SandboxPreflight.RealEngine(ContainerEngine.Name),
                ContainerEngine.Image(Environment.GetEnvironmentVariable), CancellationToken.None) is { } sandboxProblem)
        {
            Console.Error.WriteLine(sandboxProblem);
            return 2;
        }
        if (cmd == "run" && NpmFeed.LocalProblem(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FACTORY_NPMRC")), sandboxNames) is { } localWarning)
            Console.Error.WriteLine("warning: " + localWarning);
    }
    switch (cmd)
    {
        case "validate":
        {
            var validation = Validate(opts);
            if (validation.IsValid) { Console.WriteLine("plan is valid"); return 0; }
            Console.WriteLine("plan rejected:");
            foreach (var e in validation.Errors) Console.WriteLine($"  - {e}");
            return 1;
        }

        case "check":
        {
            var report = await HandoverCheck.RunAsync(CheckInput(args.Skip(1).ToArray()),
                Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? ""),
                CancellationToken.None);
            Console.Write(args.Contains("--json") ? report.ToJson() + "\n" : report.ToText());
            return report.Ok ? 0 : 1;
        }

        case "dispatch":
        {
            var validation = Validate(opts);
            if (!validation.IsValid)
            {
                foreach (var e in validation.Errors) Console.Error.WriteLine($"  - {e}");
                return 1;
            }
            Console.WriteLine(Core.DispatchJson(Core.Dispatch(validation.Plan)));
            return 0;
        }

        case "run":
        {
            // --repair <failed run id>: cut from that run's integration branch, re-run only the tasks its failures blame.
            var repairOf = opts.GetValueOrDefault("repair");
            // A brand-new project has no repository yet: create it with an empty baseline before anything reads it.
            if (repairOf is null
                && await GitWorkspace.EnsureRepoAsync(Required(opts, "repo"),
                    opts.GetValueOrDefault("base") ?? Environment.GetEnvironmentVariable("FACTORY_BASE_BRANCH") ?? "main",
                    CancellationToken.None) is { } created)
                Console.WriteLine(created);
            // A repair cuts from the failed run's integration branch, which is `change/<name>` for a change run: its stored handover says so.
            if (repairOf is not null)
            {
                var stored = FactorySettings.FromEnvironment(Required(opts, "repo"), opts.GetValueOrDefault("registry"), null);
                GitWorkspace.ChangeOf = id => ServiceWiring.ChangeNameOf(stored.HandoverCopyPath(id));
            }
            var settings = FactorySettings.FromEnvironment(
                Required(opts, "repo"), opts.GetValueOrDefault("registry"),
                repairOf is null ? opts.GetValueOrDefault("base") : GitWorkspace.IntegrationBranch(repairOf));
            settings = settings with
            {
                Repos = repoMap.Named.ToDictionary(r => r.Key, r => Path.GetFullPath(r.Value)),
            };
            var runId = opts.GetValueOrDefault("run-id") ?? (repairOf is null ? $"{DateTime.UtcNow:yyyyMMdd-HHmmss}" : $"{repairOf}-r1");
            Directory.CreateDirectory(settings.StateDir);
            if (settings.Repos is { Count: > 1 } named)
            {
                Directory.CreateDirectory(settings.RunDir(runId));
                await File.WriteAllTextAsync(settings.ReposPath(runId), System.Text.Json.JsonSerializer.Serialize(named));
            }

            // result.json in the run folder says how this attempt ended and why, whatever the exit path.
            // An attempt that ended without reaching Finalize (crash, Ctrl+C, workflow error) is ended in the registry too.
            async Task Ended(RunOutcome o)
            {
                await Factory.Harness.Registry.RunAttempt.EndAsync(ProgressLedger(settings), runId, o.Status, o.Reason, CancellationToken.None);
                if (RunOutcome.NeedsExplaining(o.Status)) Console.WriteLine(ExplainCommand.Hint(runId, Required(opts, "repo")));
            }
            return await RunOutcomeFile.RecordAsync(settings.RunDir(runId), runId, async () =>
            {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            // A change handover builds from the registry commit a person approved on the PR host, read from a worktree at that commit.
            var handoverArg = Required(opts, "handover");
            ApprovedRegistry? approvedRegistry = null;
            if (Directory.Exists(handoverArg))
            {
                var approvers = settings.MergePolicy?.Enforcement is Factory.Core.MergeEnforcement.Tiered tiered ? [.. tiered.approvers] : new List<string>();
                var (approved, refusal, _) = await RegistryApproval.StartAsync(handoverArg, settings.RegistryPath, settings.RunDir(runId),
                    PullRequestHost(opts, settings.RegistryPath) as IApprovalComments, approvers,
                    opts.GetValueOrDefault("registry-pr"), opts.GetValueOrDefault("registry-commit"), cts.Token,
                    new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")), runId);
                if (refusal is not null)
                {
                    Console.Error.WriteLine("refused: " + refusal);
                    return new RunOutcome("refused", refusal.ToString(), 4);
                }
                if (approved is not null)
                {
                    var inCommit = RegistryApproval.InWorktree(handoverArg, approved.Worktree);
                    if (inCommit is null)
                    {
                        var missing = $"registry_handover_missing: {Path.GetFileName(Path.TrimEndingDirectorySeparator(handoverArg))} is not in the registry at {approved.Commit}; freeze and send the change again";
                        Console.Error.WriteLine("refused: " + missing);
                        return new RunOutcome("refused", missing, 4);
                    }
                    Console.WriteLine($"registry PR {approved.Pr} is approved at {approved.Commit}; reading the handover from it");
                    await new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")).AppendAsync(new LedgerEvent(runId, "S2", "registry_approved", LedgerKinds.RegistryApproved,
                        Outcome: "approved", Payload: System.Text.Json.JsonSerializer.Serialize(new { change = approved.Change, pr = approved.Pr, commit = approved.Commit })), cts.Token);
                    settings = settings with { ApprovedRegistry = approved.Worktree };
                    approvedRegistry = approved;
                    handoverArg = inCommit;
                }
            }
            var handoverPath = Path.GetFullPath(await HandoverInput.ResolveAsync(handoverArg, settings.StateDir, cts.Token));
            var parsed = Core.ParseHandover(await File.ReadAllTextAsync(handoverPath, cts.Token));
            // A resume under a new approved head (S2) builds from S2's handover; units already built are not rebuilt.
            if (approvedRegistry?.ReapprovedFrom is { } reapprovedFrom && File.Exists(settings.HandoverCopyPath(runId)))
            {
                File.Copy(handoverPath, settings.HandoverCopyPath(runId), overwrite: true);
                Console.WriteLine($"registry PR {approvedRegistry.Pr} is approved at a new head {approvedRegistry.Commit} (was {reapprovedFrom}); re-reading the handover from it");
            }
            RequireNewestHandover(Required(opts, "handover"), settings.RegistryPath, opts.ContainsKey(Factory.Harness.Registry.StaleHandover.Flag),
                resuming: File.Exists(settings.HandoverCopyPath(runId)), Console.Error);
            settings = settings with { References = RequireReferences(parsed, args, settings.RepoPath, settings.RegistryPath, Console.Error) };
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            // Traces leave the process only when OTEL_EXPORTER_OTLP_ENDPOINT is set (Langfuse or any
            // OTLP collector); disposing the provider at the end of the run flushes them.
            using var tracing = FactoryTelemetry.CreateTracerProvider(env);
            var localCodePrs = CodePrs.IsLocal();
            if (CodePrs.StartLine(opts, localCodePrs) is { } localLine) Console.WriteLine(localLine);
            var services = Services(settings, runId, env, CodePrs.Host(opts, settings.RepoPath, localCodePrs) as IPullRequests
                ?? new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)),
                // One PR host per named repo, bound to that repo's path; a dry run writes each repo's PR body in its own folder.
                (name, path) => CodePrs.Host(opts, path, localCodePrs) as IPullRequests
                    ?? new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId, name)));
            // A change run completes its registry PR after the code PR: that PR lives on the registry's host.
            if (approvedRegistry is not null) services.RegistryHost = PullRequestHost(opts, settings.RegistryPath) as IApprovalComments;

            RequireContracts(parsed, Environment.GetEnvironmentVariable("FACTORY_CONTRACTS"), Console.Error);
            RequireUiContract(parsed, Console.Error);

            // A new run for an item already over its token budget is refused (a resume of a started run is not new;
            // started means the workflow copied the handover, so a refused attempt's result.json does not count).
            if (!File.Exists(settings.HandoverCopyPath(runId)) && File.Exists(handoverPath))
            {
                using var handoverDoc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(handoverPath, cts.Token));
                if (handoverDoc.RootElement.TryGetProperty("workItem", out var wi) && wi.GetString() is { Length: > 0 } workItem)
                {
                    var refusal = await Factory.Harness.Registry.ItemBudgetReport.GateAsync(
                        settings.StateDir, new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")),
                        Factory.Harness.Policy.BudgetPolicyFile.Load(settings.RepoPath), workItem,
                        opts.GetValueOrDefault("registry"), DateTimeOffset.UtcNow, cts.Token);
                    refusal ??= await Factory.Harness.Spending.BudgetStateReader.RefusalAsync(
                        settings.StateDir, new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")),
                        Factory.Harness.Policy.CostBudgetPolicyFile.Load(settings.RepoPath), workItem, DateTimeOffset.UtcNow, cts.Token);
                    if (refusal is not null)
                    {
                        Console.Error.WriteLine("refused: " + refusal);
                        return new RunOutcome("refused", refusal, 4);
                    }
                }
            }

            if (repairOf is not null && !File.Exists(settings.RepairPath(runId)))
            {
                var maxRounds = int.TryParse(Environment.GetEnvironmentVariable("FACTORY_MAX_FIX_ROUNDS"), out var mr) && mr > 0 ? mr : 2;
                if (Repair.RoundsRefusal(settings, repairOf, maxRounds) is { } tooMany)
                {
                    Console.Error.WriteLine("refused: " + tooMany);
                    return new RunOutcome("refused", tooMany, 1);
                }
                var repair = await Repair.FromFailedRunAsync(services, repairOf, cts.Token);
                if (repair is null)
                {
                    var nothing = $"run {repairOf} recorded no acceptance, token-lint or CI failure that names a task: nothing to repair";
                    Console.Error.WriteLine(nothing);
                    return new RunOutcome("refused", nothing, 1);
                }
                if (opts.ContainsKey("diagnose"))
                {
                    // A read-only agent explains each blamed task's failure from its trace (a paid call, so opt-in).
                    await using var checkout = await services.Git.BaselineCheckoutAsync(runId, cts.Token, GitWorkspace.IntegrationBranch(repairOf));
                    repair = await Factory.S2.Quality.InvestigationRunner.DiagnoseAsync(services, repair, checkout.Path, cts.Token);
                }
                Directory.CreateDirectory(settings.RunDir(runId));
                await File.WriteAllTextAsync(settings.RepairPath(runId), System.Text.Json.JsonSerializer.Serialize(repair), cts.Token);
                Console.WriteLine($"repairing {repairOf}: re-running {string.Join(", ", repair.Feedback.Keys)}");
            }

            // A change run (new or resumed): registry main moved on? new approved head? Park as a checkpoint before building anything more.
            if (approvedRegistry is not null && File.Exists(settings.HandoverCopyPath(runId)) && File.Exists(settings.PlanPath(runId))
                && await Checkpoint.ResumeGateAsync(services, runId, approvedRegistry, cts.Token) is { } checkpoint)
            {
                Console.WriteLine(RunReport.Line(checkpoint));
                return new RunOutcome(checkpoint.Status, checkpoint.Detail, 3);
            }

            // The code PR already merged on an earlier attempt: only the registry PR is left; nothing is rebuilt.
            if (approvedRegistry is not null && await PairedMerge.RecoverCodeMergedAsync(services, runId, approvedRegistry.ReapprovedFrom ?? approvedRegistry.Commit, cts.Token) is { } merged)
            {
                var finished = await PairedMerge.FinishAsync(services, runId, approvedRegistry, merged, cts.Token);
                Console.WriteLine(RunReport.Line(finished));
                return new RunOutcome(finished.Status, finished.Detail, RunOutcome.ExitCodeOf(finished.Status));
            }

            Console.WriteLine($"run {runId}: re-run with --run-id {runId} to resume");
            var result = await WorkflowHost.RunAsync(
                S2Workflow.Build(services),
                new StartRun(runId, handoverPath,
                    repairOf ?? opts.GetValueOrDefault("since"), Factory.Harness.Registry.ResumeCommand.Args(args, runId)),
                new ConsoleHumanChannel(),
                cts.Token);

            Console.WriteLine(result is null ? "run ended without a result" : RunReport.Line(result));
            return result is null
                ? new RunOutcome("no_result", "run ended without a result", 1)
                : new RunOutcome(result.Status, result.Detail, RunOutcome.ExitCodeOf(result.Status));
            }, Ended);
        }

        case "digest":
        {
            var (digest, problems) = await Factory.Harness.Registry.WorkDigestReport.BuildAsync(
                Required(opts, "registry"), opts.GetValueOrDefault("repo"), opts.GetValueOrDefault("base") ?? "main",
                long.Parse(opts.GetValueOrDefault("last-look") ?? "0"), int.Parse(opts.GetValueOrDefault("wip") ?? "3"), CancellationToken.None);
            Console.Write(Factory.Harness.Registry.WorkDigestReport.Render(digest, problems));
            if (opts.GetValueOrDefault("notify-state") is { } statePath)
            {
                var seen = File.Exists(statePath) ? File.ReadAllLines(statePath).ToHashSet() : [];
                var fresh = DigestModule.newAlerts(Microsoft.FSharp.Collections.SetModule.OfSeq(seen), digest);
                foreach (var key in fresh) Console.WriteLine("NOTIFY " + key);
                File.AppendAllLines(statePath, fresh);
            }
            return digest.Failed.IsEmpty && problems.Count == 0 ? 0 : 1;
        }

        case "repro":
        {
            // factory-s2 repro --repo . --summary "<report>" [--run-id id] [--branch main]: a read-only agent reproduces a
            // reported escape and the steps are ledgered (`reproduction`). Intake still needs the failing spec. A paid call.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            var runId = opts.GetValueOrDefault("run-id") ?? $"repro-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            Directory.CreateDirectory(settings.StateDir);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            using var tracing = FactoryTelemetry.CreateTracerProvider(env);
            var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)));
            await using var checkout = await services.Git.BaselineCheckoutAsync(runId, cts.Token, opts.GetValueOrDefault("branch") ?? settings.BaseBranch);
            var steps = await Factory.S2.Quality.InvestigationRunner.ReproduceAsync(
                services, runId, Required(opts, "summary"), checkout.Path, cts.Token);
            Console.WriteLine(steps ?? "not reproduced: the agent recorded no steps");
            return steps is null ? 1 : 0;
        }

        case "ux-review":
        {
            // factory-s2 ux-review --repo . --handover <h> [--judge] [--run-id id]: freeze-time screenshots for one human
            // review; --judge also scores them with the model (a paid call, a gradient, never a gate). With --judge --item <id>
            // --registry <path> [--judge-name ux] [--threshold 3.5] the mean is also written as that item's `item_judge` row.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            if (settings.ScreenshotCommand is not { } shotCommand)
            {
                Console.Error.WriteLine("FACTORY_SCREENSHOT_CMD is not set: the command that writes <element>__<state>__<breakpoint>.png files to $FACTORY_SCREENSHOT_DIR");
                return 1;
            }
            var runId = opts.GetValueOrDefault("run-id") ?? $"ux-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            Directory.CreateDirectory(settings.StateDir);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var handover = Core.ParseHandover(await File.ReadAllTextAsync(
                await HandoverInput.ResolveAsync(Required(opts, "handover"), settings.StateDir, cts.Token), cts.Token));
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            using var tracing = FactoryTelemetry.CreateTracerProvider(env);
            var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)));
            var result = await Factory.S2.Quality.UxReviewRunner.RunAsync(
                services, handover, runId, shotCommand, settings.RepoPath, opts.ContainsKey("judge"), cts.Token);
            Console.Write(Factory.S2.Quality.UxReviewRunner.Render(result));
            if (opts.GetValueOrDefault("item") is { } judgedItem && opts.GetValueOrDefault("registry") is { } judgeRegistry && result.Scores.Count > 0)
            {
                // The judge's mean score for the item at HEAD, as an `item_judge` row (a gradient: never decides Done).
                var threshold = double.Parse(opts.GetValueOrDefault("threshold") ?? "3.5", System.Globalization.CultureInfo.InvariantCulture);
                var (score, pass) = UxReview.itemJudgement(threshold, Microsoft.FSharp.Collections.ListModule.OfSeq(result.Scores.Select(x => Tuple.Create(x.Shot, x.Score)))).Value;
                var commit = await services.Git.HeadAsync(settings.RepoPath, cts.Token);
                var rubricHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(UxReview.rubric)))[..16];
                await Factory.Harness.Registry.ItemJudgeReport.WriteAsync(judgeRegistry,
                    new Factory.Harness.Registry.ItemJudgement(judgedItem, opts.GetValueOrDefault("judge-name") ?? "ux", score, threshold,
                        commit, Roles.UxJudge, rubricHash), DateTimeOffset.UtcNow, cts.Token);
                Console.WriteLine($"item_judge {judgedItem}: {score:0.0} vs {threshold:0.0} ({(pass ? "pass" : "fail")}) at {commit[..Math.Min(8, commit.Length)]}");
            }
            Console.WriteLine($"screenshots kept in {Path.Combine(settings.RunDir(runId), "ux-screenshots")}");
            return result.Shots.Count > 0 ? 0 : 1;
        }

        case "compare-browser":
        {
            // factory-s2 compare-browser --repo . --runs id1,id2,...   (each run's acting turns say which browser tool it had)
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), null, null);
            var ledger = new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl"));
            var stats = await Factory.Harness.Registry.BrowserToolComparison.CompareAsync(ledger, Required(opts, "runs").Split(',', StringSplitOptions.RemoveEmptyEntries), CancellationToken.None);
            Console.Write(Factory.Harness.Registry.BrowserToolComparison.Render(stats));
            return 0;
        }

        case "pull-plan":
        {
            var plan = await Factory.Harness.Registry.WorkDigestReport.PullPlanAsync(
                Required(opts, "registry"), opts.GetValueOrDefault("repo"), opts.GetValueOrDefault("base") ?? "main",
                int.Parse(opts.GetValueOrDefault("wip") ?? "3"), CancellationToken.None);
            Console.Write(Factory.Harness.Registry.WorkDigestReport.RenderPullPlan(plan));
            return 0;
        }

        case "jira-mirror":
        {
            // factory-s2 jira-mirror --registry r --snapshot jira.json [--state jira-mirrored.json] [--applied] [--no-flag]
            // snapshot = { "DEMO-7": "In Progress" }, the issues' current statuses. Prints the transitions the ledger implies;
            // S2 writes nothing to Jira. Drift (a status the mirror did not write) is never overwritten and is flagged to a
            // person (item_awaiting_human) unless --no-flag. --comment: with --apply, each issue moved also gets a comment with the
            // item's commit and latest gate results; without --apply it prints the comment it would post. --applied records the planned transitions as mirrored.
            // With JIRA_URL + JIRA_TOKEN (+ JIRA_USER for Cloud) set, statuses are read over REST and --apply moves the
            // issues; without them --snapshot is required and nothing is written to Jira (a person or a browser does it).
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            var rest = Factory.Harness.Registry.JiraRestClient.FromEnvironment(env);
            if (opts.ContainsKey("apply") && rest is null)
            {
                Console.Error.WriteLine("--apply needs JIRA_URL and JIRA_TOKEN (and JIRA_USER for Jira Cloud) in the environment");
                return 1;
            }
            Dictionary<string, string> snapshot;
            if (opts.TryGetValue("snapshot", out var snapshotPath))
                snapshot = await Factory.Harness.Registry.JiraMirrorReport.ReadMapAsync(snapshotPath, CancellationToken.None);
            else if (rest is not null)
            {
                snapshot = [];
                foreach (var k in await Factory.Harness.Registry.JiraMirrorReport.KeysAsync(Required(opts, "registry"), CancellationToken.None))
                    if (await rest.StatusAsync(k, CancellationToken.None) is { } s) snapshot[k] = s;
            }
            else
            {
                Console.Error.WriteLine("give --snapshot jira.json, or set JIRA_URL and JIRA_TOKEN to read statuses over REST");
                return 1;
            }
            var statePath = opts.GetValueOrDefault("state") ?? Path.Combine(Required(opts, "registry"), "ledger", "jira-mirrored.json");
            var mirrored = await Factory.Harness.Registry.JiraMirrorReport.ReadMapAsync(statePath, CancellationToken.None);
            var plan = await Factory.Harness.Registry.JiraMirrorReport.PlanAsync(
                Required(opts, "registry"), opts.GetValueOrDefault("repo"), opts.GetValueOrDefault("base") ?? "main", snapshot, mirrored, CancellationToken.None);
            Console.Write(Factory.Harness.Registry.JiraMirrorReport.Render(plan));
            var drift = plan.OfType<Factory.Core.MirrorAction.Drift>().Count();
            if (drift > 0 && !opts.ContainsKey("no-flag"))
                await Factory.Harness.Registry.JiraMirrorReport.FlagDriftAsync(Required(opts, "registry"), plan, DateTimeOffset.UtcNow, CancellationToken.None);
            if (opts.ContainsKey("comment") && !opts.ContainsKey("apply"))
                foreach (var t in plan.OfType<Factory.Core.MirrorAction.Transition>())
                    Console.WriteLine($"  would comment on {t.key}:\n" + string.Join('\n',
                        (await Factory.Harness.Registry.JiraMirrorReport.EvidenceAsync(Required(opts, "registry"), t.item, t.target, CancellationToken.None)).Split('\n').Select(l => "    " + l)));
            if (opts.ContainsKey("apply") && rest is not null)
            {
                var registryPath = Required(opts, "registry");
                var (moved, failed) = await Factory.Harness.Registry.JiraMirrorReport.ApplyAsync(rest, plan, CancellationToken.None,
                    opts.ContainsKey("comment")
                        ? (t, ct) => Factory.Harness.Registry.JiraMirrorReport.EvidenceAsync(registryPath, t.item, t.target, ct)
                        : null);
                foreach (var (k, s) in moved) { mirrored[k] = s; Console.WriteLine($"  moved  {k} -> {s}"); }
                foreach (var f in failed) Console.Error.WriteLine("  FAILED " + f);
                await File.WriteAllTextAsync(statePath, System.Text.Json.JsonSerializer.Serialize(mirrored));
                if (failed.Count > 0 && drift == 0) return 1;
            }
            if (opts.ContainsKey("applied"))
            {
                foreach (var t in plan.OfType<Factory.Core.MirrorAction.Transition>()) mirrored[t.key] = t.target;
                await File.WriteAllTextAsync(statePath, System.Text.Json.JsonSerializer.Serialize(mirrored));
            }
            return drift > 0 ? 2 : 0;
        }

        case "metrics":
        {
            var m = await Factory.Harness.Registry.WorkDigestReport.MetricsAsync(
                Required(opts, "registry"), opts.GetValueOrDefault("repo"), opts.GetValueOrDefault("base") ?? "main", CancellationToken.None);
            Console.Write(Factory.Harness.Registry.WorkDigestReport.RenderMetrics(m));
            return 0;
        }

        case "explain":
            return await ExplainCommand.RunAsync(args.Skip(1).ToArray(), opts, Console.Out, Console.Error, CancellationToken.None);

        case "budget":
        {
            // Per-item token spend (every run whose handover names the item) against .factory/policy.yaml `budget:`.
            var settings = FactorySettings.FromEnvironment(
                Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            var policy = Factory.Harness.Policy.BudgetPolicyFile.Load(Path.GetFullPath(Required(opts, "repo")));
            var spend = await Factory.Harness.Registry.ItemBudgetReport.SpendAsync(
                settings.StateDir, new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")), CancellationToken.None);
            var readings = Factory.Harness.Registry.ItemBudgetReport.Readings(policy, spend);
            Console.Write(readings.Count == 0 ? "no item has a budget limit (set budget: in .factory/policy.yaml)\n"
                : Factory.Harness.Registry.ItemBudgetReport.Render(readings));
            if (opts.TryGetValue("registry", out var registry) && !opts.ContainsKey("no-report"))
                await Factory.Harness.Registry.ItemBudgetReport.WriteAsync(registry, readings, DateTimeOffset.UtcNow, CancellationToken.None);
            return readings.Any(r => r.Status.IsExceeded) ? 2 : 0;
        }

        case "parity":
        {
            // designc's recorder replays every parity scenario on the new app, labelled with the repo's HEAD, and appends
            // the parity_result rows itself; then uncovered failures become needs_decision rows. Work VM only.
            var repo = Path.GetFullPath(opts.GetValueOrDefault("repo") ?? ".");
            var designc = opts.GetValueOrDefault("designc") ?? Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR")
                ?? throw new ArgumentException("--designc <designc app dir> (or FACTORY_DESIGNC_DIR) is required");
            var git = new Factory.S2.Git.GitWorkspace(repo, Path.Combine(repo, ".factory"));
            if ((await git.ChangedPathsAsync(repo, CancellationToken.None)).Count > 0)
            {
                Console.Error.WriteLine("the repo has uncommitted changes: parity is recorded against a commit, so commit first");
                return 2;
            }
            var registry = Path.GetFullPath(Required(opts, "registry"));
            var check = new Factory.Harness.Registry.ParityCheck(registry, await git.HeadAsync(repo, CancellationToken.None),
                Required(opts, "item"), opts.GetValueOrDefault("base-url"), opts.GetValueOrDefault("adapter"));
            var (recorded, output) = await Factory.Harness.Registry.ParityRecorder.RecordAsync(designc, check, CancellationToken.None);
            Console.Write(output);
            if (recorded == Factory.Harness.Registry.ParityRecording.Error)
            {
                Console.Error.WriteLine("parity recorder error (no baseline, bad scenario or the app did not open): nothing judged");
                return 2;
            }
            var raised = await Factory.Harness.Registry.ParityDecisionReport.RaiseAsync(registry, DateTimeOffset.UtcNow, CancellationToken.None);
            Console.WriteLine($"parity {recorded} at {check.Commit[..Math.Min(8, check.Commit.Length)]}; {raised} needs_decision raised");
            return recorded switch { Factory.Harness.Registry.ParityRecording.Pass => 0, Factory.Harness.Registry.ParityRecording.Fail => 1, _ => 3 };
        }

        case "setup":
        case "config":
        case "doctor":
            return await SetupCommands.RunAsync(cmd, args.Skip(1).ToArray(), SetupContext.FromProcess(), Console.In, Console.Out, Console.Error, CancellationToken.None);

        case "features":
        {
            // --profile <name>: the saved run profile (factory-s2 setup profile <name>) fills in every option not given here
            var featureArgs = args.Skip(1).ToList();
            FeaturesProfile? profile = null;
            if (featureArgs.IndexOf("--profile") is var at and >= 0)
            {
                if (at + 1 >= featureArgs.Count) throw new ArgumentException("--profile needs a name");
                profile = FeaturesProfile.Load(SetupContext.FromProcess().ConfigPath, featureArgs[at + 1]);
                featureArgs.RemoveRange(at, 2);
            }
            return await FeaturesCommand.RunAsync(FeaturesCommand.Parse(featureArgs.ToArray(), Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR"), profile),
                Console.Out, Console.Error, CancellationToken.None);
        }

        case "preview":
        {
            // Not an agent run: the preview test is generated from the spec. Only the runner image can render an approvable baseline.
            var designc = opts.GetValueOrDefault("designc") ?? Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR")
                ?? throw new ArgumentException("--designc <designc app dir> (or FACTORY_DESIGNC_DIR) is required");
            var image = Environment.GetEnvironmentVariable("FACTORY_RUNNER_IMAGE") ?? "factory-s2-runner:latest";
            ISandboxFactory previewSandboxes = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")).Contains("docker")
                ? new DockerSandboxFactory(new DockerSandboxOptions(Image: image, NpmFeed: NpmFeedFromEnvironment(("the repo", opts.GetValueOrDefault("repo") ?? "."),
                    ("the registry", Required(opts, "registry")), ("the designc folder", designc))))
                : new LocalSandboxFactory();
            var result = await new Factory.S2.Verify.UiPreviewRunner(previewSandboxes).RunAsync(new Factory.S2.Verify.UiPreviewRequest(
                Required(opts, "registry"), Required(opts, "screen"), opts.GetValueOrDefault("repo") ?? ".", Path.GetFullPath(designc), image,
                Environment.GetEnvironmentVariable("FACTORY_UI_PREVIEW_CMD")), CancellationToken.None);
            (result.ExitCode == 0 ? Console.Out : Console.Error).WriteLine(result.Message);
            return result.ExitCode;
        }

        case "replay":
        {
            // Not an agent run, no ledger row: the page against the legacy HAR in a scratch copy of the repo's HEAD (docs/ui-contract-verify.md §7).
            var image = Environment.GetEnvironmentVariable("FACTORY_RUNNER_IMAGE") ?? "factory-s2-runner:latest";
            ISandboxFactory replaySandboxes = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")).Contains("docker")
                ? new DockerSandboxFactory(new DockerSandboxOptions(Image: image, NpmFeed: NpmFeedFromEnvironment(("the repo", opts.GetValueOrDefault("repo") ?? "."),
                    ("the registry", Required(opts, "registry")))))
                : new LocalSandboxFactory();
            var result = await new Factory.S2.Verify.UiReplayRunner(replaySandboxes).RunAsync(new Factory.S2.Verify.UiReplayRequest(
                Required(opts, "registry"), Required(opts, "scenario"), opts.GetValueOrDefault("repo") ?? ".",
                Environment.GetEnvironmentVariable("FACTORY_UI_CMD") ?? Factory.S2.UiPageCheck.DefaultCommand), CancellationToken.None);
            (result.ExitCode == 0 ? Console.Out : Console.Error).WriteLine(result.Message);
            return result.ExitCode;
        }

        case "parity-decisions":
        {
            // One open needs_decision per scenario whose latest parity_result failed: build it like legacy, or ask the PO.
            var raised = await Factory.Harness.Registry.ParityDecisionReport.RaiseAsync(
                Required(opts, "registry"), DateTimeOffset.UtcNow, CancellationToken.None);
            Console.WriteLine(raised == 0 ? "no new uncovered parity differences" : $"{raised} needs_decision raised for failed parity scenarios");
            return raised == 0 ? 0 : 2;
        }

        case "gate-shadow":
        {
            var settings = FactorySettings.FromEnvironment(opts.GetValueOrDefault("repo") ?? ".", null, null);
            var gate = new JiraTransitionGate(AcsToolPolicy.Load(Environment.GetEnvironmentVariable("FACTORY_POLICY_DIR") ?? AcsToolPolicy.DefaultDirectory),
                new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")), enforce: false);
            var rows = await GateShadow.RunAsync(gate, "gate-shadow-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), await File.ReadAllTextAsync(Required(opts, "cases")));
            Console.Write(GateShadow.Render(rows));
            return rows.All(r => r.Agrees) ? 0 : 2;
        }

        case "intake":
        {
            var why = await Factory.Harness.Registry.BugIntake.RecordAsync(
                Required(opts, "registry"),
                new Factory.Harness.Registry.BugIntakeRequest(
                    Required(opts, "id"), Required(opts, "summary"), Required(opts, "spec"), Required(opts, "origin"),
                    Required(opts, "ref"), opts.GetValueOrDefault("gate") ?? "", opts.GetValueOrDefault("strengthens"),
                    opts.GetValueOrDefault("caught-by")),
                DateTimeOffset.UtcNow, CancellationToken.None);
            Console.WriteLine(why is null ? $"escape {opts["id"]} recorded" : $"not closed: {why}");
            return why is null ? 0 : 1;
        }

        case "mutation-full":
        {
            // Report only: after `close`, mutate the whole solution on the merged commit and log the score. Never changes the close.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            var runId = Required(opts, "run-id");
            if (File.Exists(settings.ReposPath(runId)))
                settings = settings with { Repos = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(settings.ReposPath(runId))) };
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)));
            var repos = services.IsSplit
                ? SplitMerge.Order(services.RepoGits.Keys).Select(n => (n, services.RepoGits[n])).ToList()
                : [("", services.Git)];
            var result = await Factory.S2.Quality.MutationFull.RunAsync(services.Ledger, runId, repos, services.Mutation!, CancellationToken.None);
            if (result.Refusal is not null) { Console.Error.WriteLine(result.Refusal); return 1; }
            foreach (var line in result.Lines) Console.WriteLine(line);
            return 0;
        }

        case "ci-report":
        {
            // CI failed after the run ended: blame the tasks that own the failing files; run --repair <run-id> then re-runs only those.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), null, opts.GetValueOrDefault("base"));
            var runId = Required(opts, "run-id");
            if (!File.Exists(settings.PlanPath(runId))) { Console.Error.WriteLine($"no run {runId} with a plan in {settings.StateDir}"); return 1; }
            var logPath = Required(opts, "log");
            var log = logPath == "-" ? await Console.In.ReadToEndAsync() : await File.ReadAllTextAsync(logPath);
            var services = Services(settings, runId, new Dictionary<string, string>(), new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)));
            var why = await CiReport.RecordAsync(services, runId, Required(opts, "check"), log,
                (opts.GetValueOrDefault("file") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                opts.GetValueOrDefault("task"), opts.GetValueOrDefault("commit"), CancellationToken.None);
            Console.WriteLine(why is null ? $"recorded; repair with: factory-s2 run --handover <handover> --repo . --repair {runId}" : $"not recorded: {why}");
            return why is null ? 0 : 1;
        }

        case "verify":
        {
            // A manual check a person did (or deferred) for a parked run; the next attempt of the same run id reads it at the merge.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), null, opts.GetValueOrDefault("base"));
            var runId = Required(opts, "run-id");
            if (!File.Exists(settings.PlanPath(runId))) { Console.Error.WriteLine($"no run {runId} with a plan in {settings.StateDir}"); return 1; }
            var plan = Core.ValidatePlan(Core.ParseHandover(File.ReadAllText(settings.HandoverCopyPath(runId))), File.ReadAllText(settings.PlanPath(runId)));
            if (!plan.IsValid) { Console.Error.WriteLine($"run {runId}: its stored plan no longer validates"); return 1; }
            var why = await ManualChecks.RecordAsync(new JsonlLedger(Path.Combine(settings.StateDir, "ledger.jsonl")), runId, Core.Dispatch(plan.Plan),
                (settings.MergePolicy ?? Core.DefaultMergePolicy).Enforcement, Required(opts, "check"), Required(opts, "by"),
                opts.GetValueOrDefault("outcome") ?? "done", opts.GetValueOrDefault("note"), CancellationToken.None);
            Console.WriteLine(why is null ? $"recorded; run again with --run-id {runId} to reach the merge" : $"not recorded: {why}");
            return why is null ? 0 : 1;
        }

        case "close":
        {
            // A person merged a review-mode run's PR: confirm the merge, run the suite on the merged commit, record it so the registry closes the handover.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            var runId = Required(opts, "run-id");
            var closeLocal = CodePrs.IsLocal();
            var host = CodePrs.Host(opts, settings.RepoPath, closeLocal);
            // A split run's repos were saved by `run`; the primary is the first of them.
            if (File.Exists(settings.ReposPath(runId)))
                settings = settings with { Repos = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(settings.ReposPath(runId))) };
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)));
            var branch = GitWorkspace.IntegrationBranch(runId);
            var split = services.IsSplit;
            async Task<string?> MergedIn(string repoPath, CancellationToken ct) =>
                CodePrs.Host(opts, repoPath, closeLocal) is { } h
                    ? await h.MergedPullRequestAsync(branch, ct) is { } url ? $"pr {url}" : null
                    : await RunClose.BranchMergedAsync(repoPath, branch, settings.BaseBranch, ct);
            var splitMerged = new RunClose.SplitMerged([.. SplitMerge.Order(services.RepoGits.Keys)
                .Select(n => new RunClose.RepoMerge(n, ct => MergedIn(services.RepoGits[n].RepoPath, ct)))]);
            var why = await RunClose.RecordAsync(services.Ledger, runId,
                async ct => split ? await splitMerged.AllAsync(ct)
                    : host is not null
                        ? await host.MergedPullRequestAsync(branch, ct) is { } url ? $"pr {url}" : null
                        : await RunClose.BranchMergedAsync(settings.RepoPath, branch, settings.BaseBranch, ct),
                async ct =>
                {
                    // Merged on the PR host: the merged commit is origin's base, not the local one.
                    if (split) return await RunClose.CheckMergedSplitAsync(services, runId, host is not null, ct);
                    if (host is not null) await services.Git.FetchAsync(settings.BaseBranch, ct);
                    return await RunClose.CheckMergedAsync(services, runId, host is not null ? $"origin/{settings.BaseBranch}" : settings.BaseBranch, ct);
                },
                opts.GetValueOrDefault("by"), canState: host is null, CancellationToken.None, split ? splitMerged.NotMerged : null);
            if (why is null && Directory.Exists(settings.RegistryPath))
                await Factory.Harness.Registry.RegistryProgress.SyncAsync(services.Ledger, settings.RegistryPath, runId,
                    Factory.Harness.Registry.HandoverRef.From(services.LoadHandover(runId)), settings.TaskLimits, CancellationToken.None);
            Console.WriteLine(why is null ? $"run {runId}: merge recorded; the handover is closed" : $"not recorded: {why}");
            // Complete (now or by an earlier close): its worktrees and local branches go; the ledger and run folder stay.
            if (await RunClose.CleanUpAsync(services.Ledger, split ? services.RepoGits.Values : [services.Git], runId, CancellationToken.None))
                Console.WriteLine($"run {runId}: worktrees and local factory/{runId}/* branches removed");
            return why is null ? 0 : 1;
        }

        case "rerun":
        {
            var settings = FactorySettings.FromEnvironment(
                Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            Directory.CreateDirectory(settings.StateDir);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var handover = Core.ParseHandover(await File.ReadAllTextAsync(
                await HandoverInput.ResolveAsync(Required(opts, "handover"), settings.StateDir, cts.Token), cts.Token));
            settings = settings with
            {
                References = RequireReferences(handover, args, settings.RepoPath, settings.RegistryPath, Console.Error),
                Repos = repoMap.Named.ToDictionary(r => r.Key, r => Path.GetFullPath(r.Value)),
            };
            var validation = Core.ValidatePlan(handover, await File.ReadAllTextAsync(Required(opts, "plan"), cts.Token));
            if (!validation.IsValid) throw new FactoryRejectedException("plan rejected", validation.Errors);
            var taskId = Required(opts, "task");
            var task = validation.Plan.Plan.Tasks.FirstOrDefault(t => t.Id.Value == taskId)
                ?? throw new ArgumentException($"--task {taskId} is not in the plan");
            var k = int.Parse(opts.GetValueOrDefault("k") ?? "3", System.Globalization.CultureInfo.InvariantCulture);
            var prefix = $"rerun-{taskId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            using var tracing = FactoryTelemetry.CreateTracerProvider(env);
            var services = Services(settings, prefix, env, new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", prefix)));

            var report = await TaskRerun.RunAsync(services, handover, task, k, prefix, cts.Token);
            foreach (var a in report.Attempts)
                Console.WriteLine($"  {a.RunId}: {a.Outcome}, {a.Turns} turns, tokens {a.TokensIn}/{a.TokensOut}{(a.Failure is null ? "" : $" — {a.Failure}")}");
            Console.WriteLine(report.Line());
            return 0;
        }

        case "qa":
        {
            var settings = FactorySettings.FromEnvironment(
                Required(opts, "repo"), opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
            var runId = Required(opts, "run-id");
            Directory.CreateDirectory(settings.StateDir);
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            var services = Services(settings, runId, env, new DryRunPullRequests(Path.Combine(settings.StateDir, "runs", runId)));
            if (services.Qa is not AgentQaRunner qa) throw new FactoryRejectedException("no QA environment: the repo has no .factory/qa-env.yaml", []);
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            var run = await qa.RerunAsync(runId, services.Git.IntegrationPath(runId), cts.Token);
            if (run.TimedOut) { Console.WriteLine("QA timed out: not evidence either way"); return 3; }
            if (run.Tests.Count == 0) { Console.WriteLine("no QA tests recorded for this run"); return 1; }
            var findings = Qa.judge(Core.ToList(run.Requirements), Core.ToList(run.Tests));
            Console.WriteLine(findings.IsEmpty ? $"QA clean: {run.Tests.Count} tests" : QaGate.Brief(findings));
            return findings.IsEmpty ? 0 : 1;
        }

        case "budget-import":
        {
            // The vendor-neutral import (schemas/budget-import.schema.json): prices and/or spend as CSV or JSON files.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), null, null);
            if (!opts.ContainsKey("prices") && !opts.ContainsKey("spend")) throw new FactoryRejectedException("nothing to import", ["pass --prices <file> and/or --spend <file>"]);
            var result = await Factory.Harness.Spending.BudgetStore.ImportAsync(settings.StateDir,
                opts.TryGetValue("prices", out var pf) ? await File.ReadAllTextAsync(pf) : null,
                opts.TryGetValue("spend", out var sf) ? await File.ReadAllTextAsync(sf) : null,
                DateTimeOffset.UtcNow, CancellationToken.None);
            if (result.Errors.Count > 0) throw new FactoryRejectedException("the budget import is invalid; nothing was imported", [.. result.Errors]);
            Console.WriteLine($"imported {result.PricesAdded} new price row(s), {result.SpendRows} spend row(s) into {Path.Combine(settings.StateDir, "budget")}");
            return 0;
        }

        case "router-stats":
        {
            // What the run ledgers have taught the router: per model, role and size, with cost per success at catalog prices.
            var settings = FactorySettings.FromEnvironment(Required(opts, "repo"), null, null);
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
            var catalog = Factory.Harness.Policy.CatalogFile.Load(env);
            if (catalog.Errors.Count > 0) throw new FactoryRejectedException("model catalog is invalid", [.. catalog.Errors]);
            var routing = Factory.Harness.Policy.RoutingPolicyFile.Load(Path.GetFullPath(Required(opts, "repo")));
            var known = catalog.Models.Select(m => m.Id).ToHashSet();
            var stats = await Factory.Harness.Routing.LearningReader.StatsAsync(
                settings.StateDir, known.Contains, routing.Learning, DateTimeOffset.UtcNow, CancellationToken.None, settings.RegistryPath);
            var (priced, unmatched) = Factory.Harness.Spending.BudgetStore.ApplyPrices(
                catalog.Models, Factory.Harness.Spending.BudgetStore.LoadPrices(settings.StateDir), DateOnly.FromDateTime(DateTime.UtcNow));
            var rows = Factory.Harness.Routing.RouterStatsReport.Rows(stats, priced, opts.GetValueOrDefault("role"));
            Console.Write(Factory.Harness.Routing.RouterStatsReport.Render(rows, opts.ContainsKey("json")));
            if (unmatched.Count > 0)
                Console.Error.WriteLine("placeholder price (no imported price): " + string.Join(", ", unmatched) + "  (factory-s2 budget-import --prices <file>)");
            return 0;
        }

        default:
            Console.WriteLine("usage: factory-s2 setup|config|doctor|check|validate|dispatch|run|rerun|qa|digest|pull-plan|metrics|explain|jira-mirror|budget|budget-import|router-stats|parity|parity-decisions|preview|intake|ci-report|verify|mutation-full|repro|ux-review|compare-browser  (see README)");
            return 2;
    }
}
catch (FactoryRejectedException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
{
    // A missing or bad option (a number that is not one, too), or an unknown setting: a usage error, not a crash.
    Console.Error.WriteLine(e.Message);
    return 2;
}
