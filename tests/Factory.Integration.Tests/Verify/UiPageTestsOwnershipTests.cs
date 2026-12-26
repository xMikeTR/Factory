using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// Which generated page tests a task answers for: the p2p check leaves out the ones of a page the task writes, and the sole last writer
/// of a page runs its paths test in its own verify (docker only, since pages need the runner image).
public sealed class UiPageTestsOwnershipTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-own-state").FullName;
    private readonly string _tree = Directory.CreateTempSubdirectory("ui-own-tree").FullName;
    private readonly MemoryLedger _ledger = new();

    private const string Machine = """{"id":"m","initial":"idle","states":{"idle":{}}}""";

    private static UiText Text(string path, string text) => new(path, "00", text);

    private static UiScreen Screen(string name, string file) =>
        new(name, "Page", file, Text(name + ".json", "{}"), Text("t.tsx", ""), Core.ToList<UiText>([]), Core.ToList<Tuple<string, string>>([]),
            Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]),
            Microsoft.FSharp.Core.FSharpOption<string>.Some(Machine), Core.ToList([new UiPath(Core.ToList<UiPathStep>([]), "idle")]), Core.ToList<string>([]), Core.ToList<UiText>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);

    private async Task<Handover> HandoverAsync()
    {
        var h = UiHandoverDir.Create(null);
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        return Core.ParseHandover(await File.ReadAllTextAsync(json)).WithUi(Core.ToList([Screen("orders", "src/OrdersPage.tsx"), Screen("invoices", "src/InvoicesPage.tsx")]));
    }

    private static PlannedTask Plan(string id, string path, params string[] after) =>
        new(TaskId.NewTaskId(id), "title", "instructions", Core.ToList<ElementId>([]), Core.ToList([Plans.Pattern(path)]), Core.ToList<PathPattern>([]),
            Core.ToList(after.Select(TaskId.NewTaskId)), Core.ToList<DecisionId>([]), Core.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    public UiPageTestsOwnershipTests()
    {
        foreach (var args in new[] { new[] { "init", "-q" }, ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "init"] })
            ProcessRunner.RunAsync("git", args, _tree, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Directory.Delete(_state, true);
        Directory.Delete(_tree, true);
    }

    private void Seed(params string[] screens)
    {
        Directory.CreateDirectory(Path.Combine(_tree, "ui-contract", "tests"));
        foreach (var s in screens) File.WriteAllText(Path.Combine(_tree, "ui-contract", "tests", $"{s}.paths.page.test.tsx"), "");
    }

    [Fact]
    public async Task The_page_tests_of_a_page_the_task_writes_are_left_out_of_the_p2p_check_and_no_others()
    {
        var h = await HandoverAsync();
        Assert.Equal(["**/ui-contract/tests/orders.*page.test.tsx"], UiPageTests.Excludes(h, Plan("T-1", "src/OrdersPage.tsx")));
        Assert.Empty(UiPageTests.Excludes(h, Plan("T-2", "src/util/**")));
    }

    private async Task<(VerifyOutcome? Outcome, List<string> Commands)> RunAsync(string kind, int exit, string taskId, params PlannedTask[] plan)
    {
        var sandboxes = new Sandboxes(kind, exit);
        var runner = new VerifyRunner(_ledger, sandboxes, new GitWorkspace(_tree, Path.Combine(_state, "git")));
        var h = await HandoverAsync();
        var task = plan.Single(t => t.Id.Value == taskId);
        return (await runner.PagePathsAsync("run-1", "team-" + taskId, h, task, Core.ToList(plan), 1, _tree, default), sandboxes.Commands);
    }

    [Fact]
    public async Task The_sole_last_writer_of_a_page_runs_its_paths_test_in_its_own_verify_and_a_failure_is_an_outcome()
    {
        Seed("orders", "invoices");
        var (outcome, commands) = await RunAsync("docker", 1, "T-1", Plan("T-1", "src/OrdersPage.tsx"));

        Assert.Equal("ui page paths", outcome!.Name);
        Assert.Equal(1, outcome.ExitCode);
        var command = Assert.Single(commands);
        Assert.Contains("'ui-contract/tests/orders.paths.page.test.tsx'", command);
        Assert.DoesNotContain("invoices", command);
        Assert.Contains(_ledger.Events, e => e.Stage == "ui_page_paths" && e.TaskId == "T-1" && e.Outcome == "failed");
    }

    [Fact]
    public async Task A_green_paths_test_is_no_outcome()
    {
        Seed("orders");
        Assert.Null((await RunAsync("docker", 0, "T-1", Plan("T-1", "src/OrdersPage.tsx"))).Outcome);
    }

    [Fact]
    public async Task An_earlier_writer_of_the_page_does_not_run_the_paths_test()
    {
        Seed("orders");
        var (outcome, commands) = await RunAsync("docker", 1, "T-1", Plan("T-1", "src/OrdersPage.tsx"), Plan("T-2", "src/OrdersPage.tsx", "T-1"));
        Assert.Null(outcome);
        Assert.Empty(commands);
    }

    [Fact]
    public async Task Two_independent_last_writers_run_nothing_here()
    {
        Seed("orders");
        var (outcome, commands) = await RunAsync("docker", 1, "T-1", Plan("T-1", "src/OrdersPage.tsx"), Plan("T-2", "src/OrdersPage.tsx"));
        Assert.Null(outcome);
        Assert.Empty(commands);
    }

    [Fact]
    public async Task Outside_the_runner_image_or_without_the_generated_file_nothing_runs()
    {
        Seed("orders");
        Assert.Empty((await RunAsync("local", 1, "T-1", Plan("T-1", "src/OrdersPage.tsx"))).Commands);
        Assert.Empty((await RunAsync("docker", 1, "T-1", Plan("T-1", "src/InvoicesPage.tsx"))).Commands);
    }

    private sealed class Sandboxes(string kind, int exit) : ISandboxFactory
    {
        public List<string> Commands { get; } = [];

        public System.Threading.Tasks.Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) => System.Threading.Tasks.Task.FromResult<ICommandSandbox>(new Fake(this));

        private sealed class Fake(Sandboxes owner) : ICommandSandbox
        {
            public string Kind => owner_kind(owner);
            public System.Threading.Tasks.Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout, IReadOnlyDictionary<string, string> env, CancellationToken ct)
            {
                owner.Commands.Add(command);
                return System.Threading.Tasks.Task.FromResult(new ProcessResult(owner.Exit, "output", TimeSpan.Zero, false));
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            private static string owner_kind(Sandboxes o) => o.KindName;
        }

        public string KindName => kind;
        public int Exit => exit;
    }
}
