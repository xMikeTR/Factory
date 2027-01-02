using Factory.S2.Quality;
using Factory.S2.Setup;
using static Factory.S2.CliOptions;

namespace Factory.S2;

/// What a command needs before it starts. Program.cs applies these from the table, so it checks no command names itself.
[Flags]
public enum CommandNeeds
{
    None = 0,
    /// The user-level config file (factory-s2 setup) fills in FACTORY_* variables that are unset, before anything reads the
    /// environment. The default; off only for the commands that read the file themselves, so they can say where each value comes from.
    Config = 1,
    /// The sandbox preflight: the docker sandbox needs a container engine on the PATH (on Windows also a running podman machine
    /// with the image and enough memory), else one line with the fix and exit 2. A stale runner image is a warning.
    Sandbox = 2,
    /// The sandbox preflight as `run` needs it: a local fallback in FACTORY_SANDBOX is accepted, a stale runner image is left to
    /// the run (it refuses only a handover that binds UI pages), and a local npm feed warns.
    RunSandbox = 4,
}

/// What a command gets when it runs: its own arguments (the command name taken off), the parsed options, the --repo map and the console.
/// `StaleImage` is what the RunSandbox preflight found wrong with the runner image, left for `run` to judge once it has read the handover.
public sealed record CommandInput(string Name, string[] Args, Dictionary<string, string> Opts, RepoMap Repos,
    TextReader In, TextWriter Out, TextWriter Error, CancellationToken Ct, Factory.Harness.Sandbox.SandboxProblem? StaleImage = null);

/// One entry of the command table: the single source of `factory-s2 help`, of what the command needs before it starts and of
/// where it runs.
public sealed record CliCommand(string Name, string Group, string Summary, string Usage, string[] Flags, string Example, string Exit,
    CommandNeeds Needs = CommandNeeds.Config, Func<CommandInput, Task<int>>? Run = null);

/// `factory-s2 help` and `factory-s2 help <command>`. The table below is the one place the command list lives: adding a command
/// is one entry here (with its Run) and its section in docs/cli.md. A test fails when the table and docs/cli.md disagree.
public static class CliHelp
{
    public static readonly string[] Groups = ["Set up", "Run", "Debug", "Track work", "Rarely used"];

    private static CliCommand C(string name, string group, string summary, string usage, string[] flags, string example, string exit,
        CommandNeeds needs = CommandNeeds.Config, Func<CommandInput, Task<int>>? run = null) =>
        new(name, group, summary, usage, flags, example, exit, needs, run);

    /// setup, config and doctor share one entry point, which tells them apart by name.
    private static Task<int> SetupAsync(CommandInput i) => SetupCommands.RunAsync(i.Name, i.Args, SetupContext.FromProcess(), i.In, i.Out, i.Error, i.Ct);

    public static readonly CliCommand[] All =
    [
        // ---- Set up
        C("setup", "Set up", "Ask a few questions and write the config file (no secrets, no model call).",
            "factory-s2 setup [--section models|sandbox|contracts|pobserve|file-size|langfuse|npm|code-prs|commands] [flags] [--yes]\n       factory-s2 setup profile <name>",
            ["--section <name>   ask only one section", "--yes   accept every default without asking",
             "--provider p, --project x, --region r, --gateway-url u, --gateway-timeout s   answer the provider questions",
             "--model-frontier m, --model-standard m, --model-small m   answer the model questions",
             "--reviewer-model m | --reviewer-same-family   answer the reviewer question",
             "--code-prs host|local, --commands \"<prefixes;...>\", --repo <folder>   code PRs and the commands an agent may run",
             "--file-size-mode off|report|block, --max-file-lines <n>   file-size section (the per-file line limit)",
             "--sandbox s, --designc-dir <designc app folder>   sandbox section",
             "setup profile <name>   save a run profile for `features`"],
            "factory-s2 setup --section models", "0 written or nothing to write, 2 usage error or input ended",
            needs: CommandNeeds.None, run: SetupAsync),
        C("config", "Set up", "Show, set or remove one FACTORY_* setting in the config file.",
            "factory-s2 config show [--profile <name>] | config set <NAME> <value> | config unset <NAME>",
            ["show   every setting with where it came from (env, file or default); secrets only as set or unset",
             "set <NAME> <value>   write one setting; a secret is refused",
             "unset <NAME>   remove one setting from the file", "--profile <name>   show a saved run profile"],
            "factory-s2 config set FACTORY_SANDBOX docker", "0 ok, 2 usage error",
            needs: CommandNeeds.None, run: SetupAsync),
        C("doctor", "Set up", "Check the settings, the tools a run needs and, if configured, the tracing connection. One line per problem, with the fix.",
            "factory-s2 doctor", [], "factory-s2 doctor", "0 all fine, 1 problems found",
            needs: CommandNeeds.None, run: SetupAsync),
        C("check", "Set up", "Everything `run` would refuse a handover for, before any run. No model call.",
            "factory-s2 check <handover dir | handover.json> [--registry <dir>] [--repo <dir>] [--reference key=path]... [--json]\n       factory-s2 check --elements e.json --handover-yaml h.yaml",
            ["--registry <dir>   the registry checkout", "--repo <dir>   the code repo (default .)", "--reference key=path   bind a read-only reference (repeatable)",
             "--json   print {ok, errors:[{code, element, ...}]}", "--elements, --handover-yaml   check a draft staged in a temp folder"],
            "factory-s2 check ../registry/handovers/fares-v3 --registry ../registry --repo .", "0 ok, 1 errors, 2 usage error",
            run: PlanCommands.CheckAsync),
        C("validate", "Set up", "Check a plan file against a handover. No agents, no git.",
            "factory-s2 validate --handover <h.json> --plan <plan.json>", ["--handover <file>   the handover", "--plan <file>   the plan"],
            "factory-s2 validate --handover h.json --plan plan.json", "0 valid, 1 invalid",
            run: PlanCommands.ValidateAsync),
        C("features", "Set up", "Run each feature journey against a running app and record the result.",
            "factory-s2 features [--profile <name>] --registry <dir> --repo <dir> --designc <dir> --start \"<cmd>\" --base-url <url> [flags]",
            ["--profile <name>   a saved run profile (flags given here win)", "--registry, --repo, --designc   folders (designc: or FACTORY_DESIGNC_DIR)",
             "--start \"<cmd>\"   command that starts the app (repeatable)", "--base-url <url>, --api-base-url <url>, --start-timeout <s>",
             "--feature <id>|all, --journey <id>, --item W-1, --adapter web|fixture:<file>, --param name=value, --out <dir>", "--handover <dir>   read the journeys from a frozen handover"],
            "factory-s2 features --profile myapp --feature all", "0 pass, 1 fail, 3 could not run, 2 error",
            run: FeaturesCommand.RunCliAsync),

        // ---- Run
        C("run", "Run", "Build a frozen handover: plan, teams, verify, merge.",
            "factory-s2 run --handover <h.json | handover dir> --repo <dir> [--registry <dir>] [--base main] [--run-id <id>] [--github | --azdo] [flags]",
            ["--handover <path>   the frozen handover (a designc handover folder or its json)", "--repo <dir>   the code repo (a worktree is made per run)",
             "--registry <dir>   the registry checkout (approvals and status)", "--base <branch>   branch to merge into (default main)",
             "--run-id <id>   name the run; the same id resumes a run that stopped at a checkpoint or was parked",
             "--github | --azdo   open and merge PRs on that host (with FACTORY_CODE_PRS=host)", "--registry-pr <url> --registry-commit <sha>   give a change handover's approved registry PR by hand, when the ledger row is not available",
             "--since <run id>   the previous run this one follows", "--repair <run id> [--diagnose]   fix an integration_failed run (at most FACTORY_MAX_FIX_ROUNDS rounds)",
             "--reference key=path   bind a read-only reference (repeatable)", "--allow-stale-handover   run a handover although the registry holds a newer one for the same item (warns)"],
            "factory-s2 run --handover ../registry/handovers/fares-v3 --repo . --registry ../registry --run-id first",
            "0 merged / auto_merge_enabled / ready_for_review, 3 parked or checkpoint, 1 anything else, 4 refused (budget), 2 usage error",
            needs: CommandNeeds.Config | CommandNeeds.RunSandbox, run: RunCommand.RunAsync),
        C("rerun", "Run", "Run one task k times, fresh each time. No merge.",
            "factory-s2 rerun --handover <h.json | dir> --plan <plan.json> --task T-001 [--k 3] --repo <dir> [--registry <dir>] [--base main]",
            ["--task <id>   the task", "--k <n>   attempts (default 3)", "--plan <file>   the plan"], "factory-s2 rerun --handover h.json --plan plan.json --task T-001 --k 3 --repo .", "0",
            run: RunCommands.RerunAsync),
        C("close", "Run", "Record that a person merged a review-mode run's PR, so the registry closes the handover.",
            "factory-s2 close --repo <dir> --run-id <id> [--registry <dir>] [--by <you>] [--base main] [--github | --azdo]",
            ["--run-id <id>   the run whose PR was merged", "--by <you>   who merged", "--github | --azdo   confirm the merge on that host"],
            "factory-s2 close --repo . --run-id first --registry ../registry --github", "0 merge recorded, 1 otherwise",
            run: CloseCommand.RunAsync),
        C("verify", "Run", "Record a manual check for a task, so the run can reach the merge.",
            "factory-s2 verify --repo <dir> --run-id <id> --check \"T-001: <check name>\" --by <you> [--outcome done|deferred] [--note \"why\"]",
            ["--check \"<task>: <name>\"   the check", "--by <you>   who did it (Tiered: an approver)", "--outcome done|deferred   (deferred needs --note)", "--note \"why\""],
            "factory-s2 verify --repo . --run-id first --check \"T-001: login\" --by me", "0 recorded, 1 refused",
            run: RunCommands.VerifyAsync),
        C("dev-session", "Run", "Run one foreground app in a dedicated development checkout.",
            "factory-s2 dev-session --repo <app> --command <command> --port <port> [--base <revision>] [--ready-path <path>] [--ready-timeout <seconds>] [--check-profile <path>]",
            ["--repo <app>", "--command <command>   a foreground command that binds to loopback", "--port <port>   app port", "--base <revision>   default HEAD", "--ready-path <path>   default /", "--ready-timeout <seconds>   default 60", "--check-profile <path>   optional JSON check profile for trusted local mode"],
            "factory-s2 dev-session --repo . --command 'npm run dev -- --host 127.0.0.1 --port 5173 --strictPort' --port 5173", "0 stopped, 1 failed, 2 usage error",
            run: i => { SafeConsole.Install(); return DevSessionCommand.StartAsync(Required(i.Opts, "repo"), Required(i.Opts, "command"), Required(i.Opts, "port"),
                i.Opts.GetValueOrDefault("ready-path") ?? "/", i.Opts.GetValueOrDefault("ready-timeout") ?? "60", i.Opts.GetValueOrDefault("base") ?? "HEAD", SafeConsole.Protect(i.Out), SafeConsole.Protect(i.Error), i.Opts.GetValueOrDefault("check-profile")); }),
        C("dev-session-status", "Run", "Read the development session's latest state as JSON.",
            "factory-s2 dev-session-status --repo <app> --session <id> [--json]",
            ["--repo <app>", "--session <id>   from dev-session"], "factory-s2 dev-session-status --repo . --session <id> --json", "0 state found, 2 invalid or unknown session",
            run: i => Task.FromResult(DevSessionCommand.Status(Required(i.Opts, "repo"), Required(i.Opts, "session"), i.Out))),
        C("dev-session-stop", "Run", "Request a graceful stop of the Factory-owned development session.",
            "factory-s2 dev-session-stop --repo <app> --session <id>",
            ["--repo <app>", "--session <id>   from dev-session"], "factory-s2 dev-session-stop --repo . --session <id>", "0 requested or already stopped, 2 invalid or unknown session",
            run: i => Task.FromResult(DevSessionCommand.Stop(Required(i.Opts, "repo"), Required(i.Opts, "session"), i.Out))),
        C("preview", "Run", "Render a screen's spec with the app's library in the runner image.",
            "factory-s2 preview --registry <dir> --screen <screen> --repo <app> [--designc <dir>]",
            ["--screen <name>", "--repo <app>   the app", "--designc <dir>   or FACTORY_DESIGNC_DIR"], "factory-s2 preview --registry ../registry --screen login --repo .", "0 rendered, 3 could not run, 2 error",
            needs: CommandNeeds.Config | CommandNeeds.Sandbox,
            run: VerifyCommands.PreviewAsync),
        C("replay", "Run", "Replay a recorded legacy scenario against the page in a scratch copy of the repo.",
            "factory-s2 replay --registry <dir> --scenario <id> [--repo <dir>]", ["--scenario <id>", "--registry <dir>", "--repo <dir>   (default .)"],
            "factory-s2 replay --registry ../registry --scenario S-1", "0 served from the HAR, 1 the page asked for a request the HAR lacks, 3 could not run, 2 error",
            needs: CommandNeeds.Config | CommandNeeds.Sandbox,
            run: VerifyCommands.ReplayAsync),

        C("kit", "Set up", "Add or update the UI preview kit in an app (ui-contract/preview/), or say whether it is current. Writes nothing else.",
            "factory-s2 kit add --app <dir> [--update] [--json]\n       factory-s2 kit status --app <dir> --json",
            ["--app <dir>   the app folder", "--update   overwrite files that differ from the kit (add refuses without it)", "--json   machine-readable output (state: missing | current | behind | edited)"],
            "factory-s2 kit status --app . --json", "0 ok, 1 add refused (a file differs and no --update, or a link under the preview folder), 2 usage error (or status found a link)",
            run: i => Task.FromResult(KitCommand.Run(i.Args, KitCommand.ShippedRoot, i.Out, i.Error))),

        // ---- Debug
        C("self-ratchet", "Debug", "Factory's own size and CRAP ratchet on its own src/: a file over 1000 lines may not grow, a function over CRAP 30 may not get worse, a new one may not start over. No model, no container. scripts/self-ratchet.sh runs the coverage and calls it.",
            "factory-s2 self-ratchet [--repo <dir>] [--baseline <file>] [--coverage <dir>] [--update [--allow-raise]]",
            ["--baseline <file>   the committed baseline (default quality/self-ratchet-baseline.json)", "--coverage <dir>   Cobertura reports to join (without them every function is uncovered: existing ones are skipped, new ones judged at 0%)", "--update   lower the baseline to the current numbers; refuses when one is higher", "--allow-raise   with --update: write the baseline as it is now (first run, or an agreed raise)"],
            "factory-s2 self-ratchet --coverage .factory/self-ratchet/coverage", "0, 1 a file or function grew, 2 cannot run",
            run: i => Task.FromResult(SelfRatchetCommand.Run(i.Opts, i.Out, i.Error))),
        C("arch", "Debug", "Judge the working tree against the design's allowed edges (project references, TS imports) with the run's own rules. No run, no model, no container.",
            "factory-s2 arch check [--handover <dir | handover.json>] [--repo [<alias>=]<dir>] [--baseline <file>] [--base <branch>] [--since <ref>] [--json]",
            ["--handover <path>   the frozen handover (default: the newest in <registry>/handovers)", "--repo <dir>   the code repo (default .); `--repo Ui=<dir>` judges only the elements of repo Ui",
             "--baseline <file>   element pairs to treat as debt (a saved --json output, or [{from,to}]) instead of the base branch",
             "--base <branch>   the branch whose crossed pairs are debt (default main)",
             "--since <ref>   also fail on existing debt in any file changed in the working tree since <ref>: touched files leave clean", "--json   print {ok, new, touchedDebt, debt, handover:{path, hash}}"],
            "factory-s2 arch check --handover ../registry/handovers/fares-v3", "0 clean or debt only, 1 a new violation (or debt in a touched file with --since), 2 usage error, no or unreadable handover or baseline",
            run: i => ArchCheck.RunAsync(i.Args, i.Opts, i.Repos, i.Out, i.Error, i.Ct)),
        C("explain", "Debug", "Why a run ended the way it did, and what to do next. Read-only.",
            "factory-s2 explain [run-id] [--repo <dir>] [--json] [--save]",
            ["run-id   the run (default: the latest run in the repo)", "--repo <dir>   (default .)", "--json   machine-readable output", "--save   write explain.md into the run folder"],
            "factory-s2 explain first --repo .", "0 explained, 1 no runs or no ledger rows",
            run: i => ExplainCommand.RunAsync(i.Args, i.Opts, i.Out, i.Error, i.Ct)),
        C("stop", "Run", "Stop a run: cancel it now, or pause it after the tasks running now. Never kills a process.",
            "factory-s2 stop <run-id> [--pause] [--repo <dir>]",
            ["run-id   the run to stop", "--pause   start no new task, let the running ones finish, then park the run (\"paused by you\")", "--repo <dir>   the code repo the run used (default .)"],
            "factory-s2 stop first --pause --repo .", "0 asked, recorded, or already ended, 1 no such run or cannot tell, 2 usage error",
            run: i => StopCommand.RunAsync(i.Args, i.Opts, i.Out, i.Error, i.Ct)),
        C("qa", "Debug", "Follow-up QA: measure the run's protected tests again, with no author.",
            "factory-s2 qa --repo <dir> --run-id <id> [--registry <dir>] [--base main]", ["--run-id <id>"], "factory-s2 qa --repo . --run-id first", "0 clean, 1 findings or no tests, 3 timed out",
            run: RunCommands.QaAsync),
        C("repro", "Debug", "Turn a bug report into reproduction steps. Makes a model call (paid).",
            "factory-s2 repro --repo <dir> --summary \"...\" [--run-id <id>] [--branch <b>] [--registry <dir>] [--base main]",
            ["--summary \"...\"   the bug", "--run-id <id>   a run to learn from", "--branch <b>"], "factory-s2 repro --repo . --summary \"login button does nothing\"", "0, 1 no steps",
            run: RunCommands.ReproAsync),
        C("ci-report", "Debug", "Blame a CI failure after a run on the tasks that own the failing files.",
            "factory-s2 ci-report --repo <dir> --run-id <id> --check \"<CI check>\" --log <file | -> [--file a.cs,b.cs | --task T-001] [--commit sha]",
            ["--log <file | ->   the CI log (- reads stdin)", "--file a.cs,b.cs | --task T-001   narrow the blame", "--commit <sha>", "then: factory-s2 run --repair <run id>"],
            "factory-s2 ci-report --repo . --run-id first --check build --log ci.log", "0 recorded, 1 refused",
            run: RunCommands.CiReportAsync),
        C("mutation-full", "Debug", "Whole-solution Stryker.NET run on a merged run's commit. Report only.",
            "factory-s2 mutation-full --repo <dir> --run-id <id> [--registry <dir>] [--base main]", ["--run-id <id>   must be a closed (merged) run"],
            "factory-s2 mutation-full --repo . --run-id first", "0, 1 refused (run not closed)",
            run: RunCommands.MutationFullAsync),
        C("ux-review", "Debug", "Take screenshots of the app for a handover and optionally have a model score them. Needs FACTORY_SCREENSHOT_CMD.",
            "factory-s2 ux-review --repo <dir> --handover <dir> --run-id <id> [--judge ...] [--item ...] [--registry <dir>] [--threshold n]",
            ["--judge   also score the shots with a model (paid, opt-in)", "--item <id> --registry <dir>   record an item_judge row for that item", "--threshold <n>   pass mark (default 3.5)", "--judge-name <name>   who is recorded as judge (default ux)"], "factory-s2 ux-review --repo . --handover h --run-id first", "0, 1 no screenshots or FACTORY_SCREENSHOT_CMD unset",
            run: UxReviewCommand.RunAsync),
        C("compare-browser", "Debug", "Compare browser runs of the same app.",
            "factory-s2 compare-browser --repo <dir> --runs <ids>", ["--runs <ids>   the runs to compare"], "factory-s2 compare-browser --repo . --runs a,b", "0",
            run: RegistryCommands.CompareBrowserAsync),

        // ---- Track work
        C("digest", "Track work", "What needs a person, what failed a gate, what is done, what waits.",
            "factory-s2 digest --registry <dir> [--repo <dir>] [--base main] [--last-look <epoch ms>] [--wip 3] [--notify-state <file>]",
            ["--wip <n>   work-in-progress limit", "--last-look <epoch ms>   what changed since", "--notify-state <file>   print NOTIFY only for new rows"],
            "factory-s2 digest --registry ../registry", "0, 1 failed rows or problems",
            run: RegistryCommands.DigestAsync),
        C("pull-plan", "Track work", "What the scheduler would pull now and why the rest waits. Pulls nothing.",
            "factory-s2 pull-plan --registry <dir> [--repo <dir>] [--base main] [--wip 3]", ["--wip <n>"], "factory-s2 pull-plan --registry ../registry", "0",
            run: RegistryCommands.PullPlanAsync),
        C("metrics", "Track work", "Throughput, lead time, human wait, deferrals, re-check rate, escapes.",
            "factory-s2 metrics --registry <dir> [--repo <dir>] [--base main]", [], "factory-s2 metrics --registry ../registry", "0",
            run: RegistryCommands.MetricsAsync),
        C("budget", "Track work", "Per-item token spend against the budget in .factory/policy.yaml.",
            "factory-s2 budget --repo <dir> [--registry <dir>] [--no-report]", ["--no-report   do not write item_budget rows"], "factory-s2 budget --repo .", "0, 2 an item is over budget (run then refuses it, exit 4)",
            run: BudgetCommands.BudgetAsync),
        C("budget-import", "Track work", "Import prices and spend from a CSV or JSON file.",
            "factory-s2 budget-import --repo <dir> [--prices <file>] [--spend <file>]", ["--prices <file>   effective-dated prices", "--spend <file>   spend"], "factory-s2 budget-import --repo . --prices prices.csv", "0",
            run: BudgetCommands.ImportAsync),
        C("router-stats", "Track work", "What the run ledgers taught the model router, per model, role and size.",
            "factory-s2 router-stats --repo <dir> [--role implementer] [--json]", ["--role <name>", "--json"], "factory-s2 router-stats --repo . --role implementer", "0",
            run: BudgetCommands.RouterStatsAsync),
        C("jira-mirror", "Track work", "One-way ledger to Jira plan. Drift is flagged, never overwritten.",
            "factory-s2 jira-mirror --registry <dir> [--snapshot jira.json] [--state <file>] [--apply [--comment] | --applied] [--no-flag]",
            ["--snapshot <file>   Jira state", "--apply [--comment]   make the moves (needs JIRA_URL and JIRA_TOKEN)", "--applied   show what was applied", "--no-flag   do not flag drift"],
            "factory-s2 jira-mirror --registry ../registry --snapshot jira.json", "0, 2 drift, 1 no snapshot / no JIRA settings / failed moves",
            run: JiraMirrorCommand.RunAsync),
        C("intake", "Track work", "Close a bug as an escape row (what the gates missed).",
            "factory-s2 intake --registry <dir> --id BUG-1 --summary \"...\" --spec <file> --origin spec_gap|design_error|translation_error|gate_gap --ref <req|decision|task|gate> --gate \"<gate>\" [--strengthens <gate>] [--caught-by pipeline|scenario]",
            ["--origin <kind>", "--ref <what>", "--gate \"<new or strengthened gate>\"", "--caught-by pipeline|scenario   (a scenario escape is always spec_gap)"],
            "factory-s2 intake --registry ../registry --id BUG-1 --summary \"bad total\" --spec tests/acceptance/x/AC-1.spec.ts --origin spec_gap --ref decision --gate \"total check\"", "0, 1 refused",
            run: RegistryCommands.IntakeAsync),

        // ---- Rarely used
        C("dispatch", "Rarely used", "Print the teams and waves of a plan. No agents, no git.",
            "factory-s2 dispatch --handover <h.json> --plan <plan.json>", ["--handover <file>", "--plan <file>"], "factory-s2 dispatch --handover h.json --plan plan.json", "0, 1 invalid",
            run: PlanCommands.DispatchAsync),
        C("parity", "Rarely used", "Record the next side of a legacy parity scenario at the clean HEAD.",
            "factory-s2 parity --registry <dir> --item W-1 [--repo <dir>] [--designc <dir>] [--base-url <url>] [--adapter web|fixture:<file>]", ["--item <id>", "--base-url <url>   the new app"],
            "factory-s2 parity --registry ../registry --item W-1", "0 pass, 1 fail, 3 could not run, 2 error",
            run: VerifyCommands.ParityAsync),
        C("parity-decisions", "Rarely used", "Raise one open decision per scenario whose latest parity result failed.",
            "factory-s2 parity-decisions --registry <dir>", [], "factory-s2 parity-decisions --registry ../registry", "0 none raised, 2 raised",
            run: RegistryCommands.ParityDecisionsAsync),
        C("gate-shadow", "Rarely used", "Compare the QA gate's Jira policy with recorded decisions. Enforces nothing.",
            "factory-s2 gate-shadow --cases <cases.json> [--repo <dir>]", ["--cases <file>"], "factory-s2 gate-shadow --cases cases.json", "0, 2 disagreement",
            run: RegistryCommands.GateShadowAsync),
    ];

    public static CliCommand? Find(string name) => All.FirstOrDefault(c => c.Name == name);

    public static string Overview()
    {
        var o = new System.Text.StringBuilder("factory-s2: build a frozen handover with agents.\n\nusage: factory-s2 <command> [flags]      factory-s2 help <command> for flags and an example\n");
        foreach (var g in Groups)
        {
            o.Append('\n').Append(g).Append(":\n");
            foreach (var c in All.Where(c => c.Group == g)) o.Append("  ").Append(c.Name.PadRight(17)).Append(c.Summary).Append('\n');
        }
        o.Append("\nFirst time: factory-s2 setup, then factory-s2 doctor. Guide: docs/cli.md\n");
        return o.ToString();
    }

    public static string Detail(CliCommand c)
    {
        var o = new System.Text.StringBuilder();
        o.Append(c.Summary).Append("\n\nusage: ").Append(c.Usage).Append('\n');
        if (c.Flags.Length > 0) { o.Append("\nflags:\n"); foreach (var f in c.Flags) o.Append("  ").Append(f).Append('\n'); }
        o.Append("\nexample:\n  ").Append(c.Example).Append("\n\nexit codes: ").Append(c.Exit).Append('\n');
        return o.ToString();
    }

    /// The text for `help` / `help <name>` and its exit code (0, or 2 for an unknown name).
    public static (string Text, int ExitCode) Run(string? name)
    {
        if (string.IsNullOrEmpty(name)) return (Overview(), 0);
        if (Find(name) is { } c) return (Detail(c), 0);
        var near = Closest(name);
        return ($"factory-s2: no command '{name}'." + (near is null ? "" : $" Did you mean '{near}'?") + "\nRun `factory-s2 help` for the list.\n", 2);
    }

    public static string? Closest(string name)
    {
        var best = All.Select(c => (c.Name, D: Distance(name, c.Name))).OrderBy(x => x.D).First();
        return best.D <= Math.Max(2, name.Length / 3) || All.Any(c => c.Name.StartsWith(name, StringComparison.Ordinal) || name.StartsWith(c.Name, StringComparison.Ordinal)) && best.D <= 6 ? best.Name : null;
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
