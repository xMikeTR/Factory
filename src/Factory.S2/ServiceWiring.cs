using Factory.Core;
using Factory.Harness;
using Factory.Harness.Routing;
using Factory.Harness.Registry;
using Factory.Harness.Governance;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.Harness.Telemetry;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Factory.S2.Verify;

namespace Factory.S2;

using Core = Factory.Core.Core;

/// Everything a run (or a rerun) needs, wired from the environment.
public static class ServiceWiring
{
    /// S2's own ledger, projecting each attempt start, task state change and end onto the registry as it happens.
    public static Factory.Harness.Registry.RegistryProgressLedger ProgressLedger(FactorySettings settings) => new Factory.Harness.Registry.RegistryProgressLedger(
        new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl")), settings.Workspace.RegistryPath,
        id => Factory.Harness.Registry.HandoverRef.From(Factory.Core.Core.ParseHandover(File.ReadAllText(settings.Workspace.HandoverCopyPath(id)))), settings.Tasks.TaskLimits);

    /// The `change` a stored handover copy names (handover.json), or null: no file, no change, or one that does not read.
    public static string? ChangeNameOf(string handoverCopyPath)
    {
        try
        {
            if (!File.Exists(handoverCopyPath)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(handoverCopyPath));
            return doc.RootElement.TryGetProperty("change", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString() : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException) { return null; }
    }

    /// FACTORY_NPMRC as a feed (null when unset), refused with a plain message when the file is missing, in a place agent code can read, uses ${VAR} or names a registry that is not https.
    public static NpmFeed? NpmFeedFromEnvironment(params (string Label, string? Dir)[] keepOut) =>
        NpmFeed.FromSetting(Environment.GetEnvironmentVariable("FACTORY_NPMRC"), keepOut);

    public static FactoryServices Services(FactorySettings settings, string runId, Dictionary<string, string> env, IPullRequests pullRequests,
        Func<string, string, IPullRequests>? repoPullRequests = null)
    {
        var ledger = ProgressLedger(settings);
        // FACTORY_SANDBOX is docker (default) or local. local runs agent code on the host and is only used when named
        // alone; there is no automatic fallback to it.
        // The private npm feed's login (FACTORY_NPMRC) is checked before anything starts; it may be nowhere an agent's code can read.
        var npmFeed = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")).Contains("docker")
            ? NpmFeedFromEnvironment([("the repo", settings.Workspace.RepoPath), .. (settings.Workspace.Repos ?? new Dictionary<string, string>()).Select(r => ($"the repo {r.Key}", (string?)r.Value)),
                ("the registry", settings.Workspace.RegistryPath), ("the factory's state folder", settings.Workspace.StateDir)])
            : null;
        ISandboxFactory SandboxNamed(string name) => name switch
        {
            "docker" => new DockerSandboxFactory(new DockerSandboxOptions(
                Image: Environment.GetEnvironmentVariable("FACTORY_RUNNER_IMAGE") ?? "factory-s2-runner:latest", NpmRebuild: settings.Verify.Npm?.Rebuild, NpmFeed: npmFeed), ledger, runId),
            _ => new LocalSandboxFactory(),
        };
        ISandboxFactory inner = new FallbackSandboxFactory(
            FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")).Select(n => (n, SandboxNamed(n))).ToList(),
            (name, why) => ledger.AppendAsync(new LedgerEvent(runId, "S2", "sandbox_skipped", LedgerKinds.Verify, Outcome: name,
                Payload: System.Text.Json.JsonSerializer.Serialize(new { sandbox = name, reason = why })), default).AsTask());
        // Heavy commands share the machine's CPU across teams; a timeout is re-run once alone (FACTORY_HEAVY_SLOTS).
        var flaky = settings.Verify.QualityPolicy?.Flaky ?? [];
        ISandboxFactory sandboxes = new GatedSandboxFactory(inner, new HeavyGate(
            int.TryParse(Environment.GetEnvironmentVariable("FACTORY_HEAVY_SLOTS"), out var slots) && slots > 0 ? slots : HeavyGate.DefaultSlots,
            // Across processes too: another Factory on this machine may be running its tests. Say so, in the console and the ledger.
            new MachineSlot(MachineSlot.DefaultPath, async message =>
            {
                await Console.Error.WriteLineAsync(message);
                await ledger.AppendAsync(new LedgerEvent(runId, "S2", "slot_wait", LedgerKinds.Verify, Outcome: message), default);
            })),
            isFlaky: command => flaky.Any(command.Contains),
            onFlakyRetry: command => ledger.AppendAsync(new LedgerEvent(runId, "S2", "flaky_retry", LedgerKinds.Verify, Outcome: "re-run alone", Payload: System.Text.Json.JsonSerializer.Serialize(new { command })), default).AsTask());
        // Tool governance: the AGT policy files per role (policies/s2) by default; the in-code
        // allow-list is the explicit fallback and the contract-test double.
        IToolPolicy toolPolicy = (Environment.GetEnvironmentVariable("FACTORY_TOOL_POLICY") ?? "acs") switch
        {
            "acs" => AcsToolPolicy.Load(Environment.GetEnvironmentVariable("FACTORY_POLICY_DIR") ?? AcsToolPolicy.DefaultDirectory),
            "allowlist" => new RoleAllowListPolicy(),
            var other => throw new ArgumentException($"FACTORY_TOOL_POLICY: '{other}' is not acs|allowlist"),
        };
        // A router decides turns when FACTORY_ROUTER_URL points at tools/router-sidecar and it is confident
        // enough; otherwise (and always when unset) the heuristic decides. The ledger names who did.
        IConfigurator configurator = Environment.GetEnvironmentVariable("FACTORY_ROUTER_URL") is { Length: > 0 } router
            ? new FallbackConfigurator(
                new HttpConfigurator(new HttpClient { BaseAddress = new Uri(router), Timeout = TimeSpan.FromSeconds(5) }),
                new HeuristicConfigurator(),
                double.Parse(Environment.GetEnvironmentVariable("FACTORY_ROUTER_MIN_CONFIDENCE") ?? "0.7", System.Globalization.CultureInfo.InvariantCulture))
            : new HeuristicConfigurator();
        // A change handover builds on `change/<name>`: the static branch name asks the run's stored handover copy for it.
        GitWorkspace.ChangeOf = runId => ChangeNameOf(settings.Workspace.HandoverCopyPath(runId));
        // A named repo gets its own workspace (own worktrees); the primary repo's is `git`, as in a single-repo run.
        var repoGits = (settings.Workspace.Repos ?? new Dictionary<string, string>())
            .ToDictionary(r => r.Key, r => new GitWorkspace(r.Value, settings.Workspace.StateDir, r.Key));
        var git = repoGits.Values.FirstOrDefault(g => g.RepoPath == settings.Workspace.RepoPath) ?? new GitWorkspace(settings.Workspace.RepoPath, settings.Workspace.StateDir);
        var gateways = ModelGateways.FromEnvironment(env, mergesAreDryRun: pullRequests is DryRunPullRequests);
        var agents = new FactoryAgents(gateways, toolPolicy, ledger, FactoryTelemetry.CaptureContent(env));
        // FACTORY_ROUTING=catalog routes each task through the model catalog; unset or `env`: the FACTORY_MODEL_* variables, as before.
        var routing = RoutingSetup.FromEnvironment(env, settings.Workspace.RepoPath, gateways);
        // QA runs only for a repo that describes a QA environment (.factory/qa-env.yaml); its requirements are the plan's tasks
        // (default source, until the handover carries requirements of its own).
        FactoryServices? built = null;
        var qaEnv = QaEnvFile.Load(settings.Workspace.RepoPath);
        var dockerOptions = new DockerSandboxOptions(
            Image: Environment.GetEnvironmentVariable("FACTORY_RUNNER_IMAGE") ?? "factory-s2-runner:latest", NpmRebuild: settings.Verify.Npm?.Rebuild, NpmFeed: npmFeed);
        // The qa-env.yaml services run on their own docker network for the length of one QA run; the QA sandboxes join it (docker only).
        IQaRunner? qa = qaEnv is null ? null
            : new AgentQaRunner(agents, git, sandboxes, settings.Workspace.BaseBranch,
                id => RunFiles.ValidatedPlan(built!.Settings, id).Plan.Tasks.Select(t => $"{t.Id.Value}: {t.Title}").ToList(), settings.Tasks.CommandAllowList,
                environment: inner is DockerSandboxFactory ? ct => QaEnvironment.StartAsync(qaEnv, dockerOptions, ct) : null);
        built = new FactoryServices(
            settings,
            ledger,
            agents,
            configurator,
            git,
            new VerifyRunner(ledger, sandboxes, git),
            sandboxes,
            pullRequests,
            new AgentReviewer(agents, gateways.ReviewerIndependence, settings.Tasks.CommandAllowList),
            mutation: new StrykerRunner(sandboxes, fullTimeout: Factory.S2.Quality.MutationFull.Timeout(Environment.GetEnvironmentVariable("FACTORY_MUTATION_FULL_TIMEOUT_MIN"))),
            qa: qa,
            context: ContextRecording.Source(Environment.GetEnvironmentVariable("FACTORY_CONTEXT_SOURCE"),
                Environment.GetEnvironmentVariable("FACTORY_CONTEXT_DIR"), Environment.GetEnvironmentVariable("FACTORY_DESIGNC_CORE"), settings.Workspace.RegistryPath),
            injectContext: ContextRecording.Inject(Environment.GetEnvironmentVariable("FACTORY_CONTEXT_INJECT")),
            routing: routing,
            repoGits: repoGits,
            repoPullRequests: repoPullRequests is null ? null
                : (settings.Workspace.Repos ?? new Dictionary<string, string>()).ToDictionary(r => r.Key, r => repoPullRequests(r.Key, r.Value)));
        return built;
    }
}
