using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Registry;
using Factory.Harness.Routing;
using Factory.Harness.Sandbox;
using Factory.S2;
using Factory.S2.Quality;
using Factory.S2.Git;
using Factory.S2.Teams;
using Factory.S2.Verify;

namespace Factory.Integration.Tests.Support;

using Core = Factory.Core.Core;

/// A throwaway git repo (branch main, one commit), an integration worktree, and FactoryServices
/// wired to a scripted model, an in-memory ledger and the local sandbox.
public sealed class TeamHarness : IDisposable
{
    public const string RunId = "run-test";
    /// A test already on main that passes once src/Fares.Data/BookingStatus.cs exists.
    public const string BookingStatusTest = "tests/Fares.Data.Tests/quote_status.sh";
    /// A suite on main that writes JUnit XML to $FACTORY_TEST_RESULTS: one test, "Booking.exists",
    /// which passes while src/Fares.Data/Booking.cs exists.
    public const string SuiteCommand = "sh scripts/suite.sh";
    private const string Suite = """
        mkdir -p "$(dirname "$FACTORY_TEST_RESULTS")"
        if test -f src/Fares.Data/Booking.cs; then r=''; else r='<failure message="Booking.cs is gone"/>'; fi
        printf '<testsuites><testsuite name="s"><testcase classname="Booking" name="exists">%s</testcase></testsuite></testsuites>\n' "$r" > "$FACTORY_TEST_RESULTS"

        """;
    private readonly string _root;

    public string Repo { get; }
    public MemoryLedger Ledger { get; } = new();
    public FactoryServices Services { get; }
    public Handover Handover { get; }
    /// Approves everything unless a test queues verdicts.
    public ScriptedReviewer Reviewer { get; } = new();
    /// Finds nothing unless a test queues mutants; consulted only when the quality policy turns mutation on.
    public ScriptedMutationRunner Mutation { get; } = new();

    private TeamHarness(string root, Handover handover, Func<ModelTier, Microsoft.Extensions.AI.IChatClient> models, Limits limits, string? suiteCommand, MergePolicy? mergePolicy, IPullRequests? pullRequests, QualityPolicy? qualityPolicy, IQaRunner? qa, IReadOnlyList<string>? commands = null, IContextSource? context = null, RoutingSetup? routing = null, Func<ISandboxFactory, ISandboxFactory>? wrapSandboxes = null, string? designcDir = null, ICodeGenerator? codegen = null, Func<FactorySettings, FactorySettings>? shapeSettings = null)
    {
        _root = root;
        Repo = Path.Combine(root, "repo");
        Handover = handover;
        var state = Path.Combine(root, "state");
        var settings = new FactorySettings(
            new WorkspaceSettings(Repo, Path.Combine(root, "registry"), "main", state, DesigncDir: designcDir),
            new TaskSettings(limits, commands ?? ["dotnet build", "dotnet test", "ls"]),
            new VerifySettings(IntegrationTestCommand: suiteCommand, QualityPolicy: qualityPolicy),
            new UiSettings(), new CodegenSettings(), new MergeSettings(mergePolicy));
        if (shapeSettings is not null) settings = shapeSettings(settings);
        ISandboxFactory sandboxes = new GatedSandboxFactory(new LocalSandboxFactory(), new HeavyGate(2));
        if (wrapSandboxes is not null) sandboxes = wrapSandboxes(sandboxes);
        // A named repo gets its own workspace, as ServiceWiring does for `--repo Name=path`.
        var repoGits = settings.Workspace.Repos?.ToDictionary(r => r.Key, r => new GitWorkspace(r.Value, state, r.Key));
        var git = repoGits?.Values.FirstOrDefault(g => g.RepoPath == Repo) ?? new GitWorkspace(Repo, state);
        Services = new FactoryServices(settings, Ledger,
            new FactoryAgents(models, new RoleAllowListPolicy(), Ledger),
            new HeuristicConfigurator(),
            git,
            new VerifyRunner(Ledger, sandboxes, git),
            sandboxes,
            pullRequests ?? new DryRunPullRequests(Path.Combine(state, "runs", RunId)),
            Reviewer,
            Mutation, qa, context, routing: routing, repoGits: repoGits, codegen: codegen);
    }

    /// `suiteCommand` is the integration test command (null: discovered from the repo); "true" writes no results, so there is no
    /// regression baseline and the P2P check is skipped.
    public static async Task<TeamHarness> CreateAsync(Microsoft.Extensions.AI.IChatClient model, Limits limits, string? suiteCommand = "true",
        MergePolicy? mergePolicy = null, IPullRequests? pullRequests = null, QualityPolicy? qualityPolicy = null, IQaRunner? qa = null, IReadOnlyList<string>? commands = null, IContextSource? context = null, RoutingSetup? routing = null,
        Action<string>? seedRepo = null, Func<ISandboxFactory, ISandboxFactory>? wrapSandboxes = null, string? designcDir = null,
        ICodeGenerator? codegen = null, Func<Handover, Handover>? shapeHandover = null, Func<FactorySettings, FactorySettings>? shapeSettings = null)
    {
        var root = Directory.CreateTempSubdirectory("team-").FullName;
        var repo = Path.Combine(root, "repo");
        await InitRepoAsync(repo, seedRepo);
        return await WireAsync(root, _ => model, limits, suiteCommand, mergePolicy, pullRequests, qualityPolicy, qa, commands, context, routing, wrapSandboxes, designcDir, codegen, shapeHandover, shapeSettings);
    }

    /// A real model per tier (opt-in live tests), dry-run merge.
    public static async Task<TeamHarness> CreateAsync(Func<ModelTier, Microsoft.Extensions.AI.IChatClient> models, Limits limits)
    {
        var root = Directory.CreateTempSubdirectory("team-live-").FullName;
        await InitRepoAsync(Path.Combine(root, "repo"));
        return await WireAsync(root, models, limits, "true", null, null, null, null);
    }

    /// A clone of a real remote (opt-in live tests). The run's PR goes to that remote.
    public static async Task<TeamHarness> CloneAsync(string remoteUrl, Microsoft.Extensions.AI.IChatClient model, Limits limits,
        MergePolicy mergePolicy)
    {
        var root = Directory.CreateTempSubdirectory("team-live-").FullName;
        var repo = Path.Combine(root, "repo");
        await Git(root, "clone", "-q", remoteUrl, repo);
        await Git(repo, "config", "user.name", "factory-test");
        await Git(repo, "config", "user.email", "factory-test@localhost");
        return await WireAsync(root, _ => model, limits, "true", mergePolicy, new GhCliPullRequests(repo), null, null);
    }

    private static async Task<TeamHarness> WireAsync(string root, Func<ModelTier, Microsoft.Extensions.AI.IChatClient> models, Limits limits, string? suiteCommand,
        MergePolicy? mergePolicy, IPullRequests? pullRequests, QualityPolicy? qualityPolicy, IQaRunner? qa, IReadOnlyList<string>? commands = null, IContextSource? context = null, RoutingSetup? routing = null, Func<ISandboxFactory, ISandboxFactory>? wrapSandboxes = null, string? designcDir = null, ICodeGenerator? codegen = null, Func<Handover, Handover>? shapeHandover = null, Func<FactorySettings, FactorySettings>? shapeSettings = null)
    {
        var handover = await new DesigncHandoverReader().LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None);
        if (shapeHandover is not null) handover = shapeHandover(handover);
        var h = new TeamHarness(root, handover, models, limits, suiteCommand, mergePolicy, pullRequests, qualityPolicy, qa, commands, context, routing, wrapSandboxes, designcDir, codegen, shapeSettings);
        await h.Services.Git.EnsureIntegrationAsync(RunId, "main", CancellationToken.None);
        return h;
    }

    private static async Task InitRepoAsync(string repo, Action<string>? seedRepo = null)
    {
        Directory.CreateDirectory(Path.Combine(repo, "src", "Fares.Data"));
        await File.WriteAllTextAsync(Path.Combine(repo, "src", "Fares.Data", "Booking.cs"), "// booking\n");
        Directory.CreateDirectory(Path.Combine(repo, "tests", "Fares.Data.Tests"));
        await File.WriteAllTextAsync(Path.Combine(repo, BookingStatusTest), "test -f src/Fares.Data/BookingStatus.cs\n");
        await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), "bin/\n");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        await File.WriteAllTextAsync(Path.Combine(repo, "scripts", "suite.sh"), Suite);
        seedRepo?.Invoke(repo);
        await Git(repo, "init", "-q", "-b", "main");
        await Git(repo, "config", "user.name", "factory-test");
        await Git(repo, "config", "user.email", "factory-test@localhost");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "base");
    }

    public static Team TeamOf(PlannedTask task) =>
        new(TeamId.NewTeamId("team-" + task.Id.Value), Core.ToList([task]), task.Writes, task.Elements);

    public Task<ProcessResult> GitIn(string dir, params string[] args) => Git(dir, args);

    private static async Task<ProcessResult> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", args, dir, TimeSpan.FromSeconds(30));
        return r.ExitCode == 0 ? r : throw new InvalidOperationException($"git {string.Join(' ', args)}: {r.Tail()}");
    }

    /// The handover frozen as the JSON a run starts from.
    public string WriteHandoverJson()
    {
        var path = Path.Combine(_root, "handover.json");
        File.WriteAllText(path, Core.HandoverJson(Handover));
        return path;
    }

    public string StateDir => Services.Settings.Workspace.StateDir;

    public IEnumerable<LedgerEvent> Rows(string kind) => Ledger.Events.Where(e => e.Kind == kind);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
