using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Microsoft.Extensions.AI;
using Factory.S2;
using Factory.S2.Teams;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

public class TeamRunnerTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";
    private const string TestFile = "tests/Fares.Data.Tests/status.sh";

    private static PlannedTask T001() => Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));

    [Fact]
    public async Task Plan_then_act_then_verify_passes_and_merges()
    {
        var model = new ScriptedChatClient(
            // planning turn (task-planner)
            Call("list_files", new { directory = "src/Fares.Data" }),
            Say("Approach: add BookingStatus.cs"),
            // test-author turn: the verify block needs no new test file
            Call("declare_done", new { summary = "verify block already fails" }),
            Say("done"),
            // implementer turn
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }),
            Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);

        // The task loop reports the stage it is in, once per change: building, then review where the harness reviews.
        var stage = Assert.Single(h.Rows(LedgerKinds.RunStage), e => e.Outcome == "building");
        Assert.Equal("building task 1 of 1", System.Text.Json.JsonDocument.Parse(stage.Payload!).RootElement.GetProperty("detail").GetString());

        Assert.Equal(4, h.Rows(LedgerKinds.ToolCall).Count(e => e.Outcome == "allowed"));
        Assert.Single(h.Rows(LedgerKinds.Configurator), e => e.Outcome == "Plan");
        Assert.All(h.Rows(LedgerKinds.Configurator), e =>
            Assert.Equal("heuristic", System.Text.Json.JsonDocument.Parse(e.Payload!).RootElement.GetProperty("decider").GetString()));

        var turns = h.Rows(LedgerKinds.Turn).ToList();
        Assert.Equal(3, turns.Count);
        Assert.All(turns, t => Assert.True(t.TokensIn > 0 && t.TokensOut > 0));

        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "verify");
        Assert.Equal("Passed", h.Rows(LedgerKinds.TaskEvent).Last().Outcome);

        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.True(File.Exists(Path.Combine(integration, NewFile)));
        var log = await h.GitIn(integration, "log", "--format=%s");
        Assert.Contains("T-001: title", log.Output);
    }

    private const string PageSpec = """{"screen":"orders","component":"OrdersPage","slots":{"main":[{"id":"hdr","component":"PageHeader"}]}}""";
    private const string PopupSpec = """{"screen":"orders-edit","component":"EditDialog","slots":{"main":[{"id":"cancel","component":"Button"}]}}""";
    private const string PageManifest = """{"name":"PageHeader","import":"@acme/ui"}""";
    private const string ButtonManifest = """{"name":"Button","import":"@acme/ui"}""";
    private static string PageCode(string from) =>
        $"import {{ PageHeader, Button }} from \"{from}\";\nexport const OrdersPage = () => <PageHeader data-ui-id=\"hdr\" />;\nconst EditDialog = () => <Button data-ui-id=\"cancel\" />;\n";

    /// The page task's own verify runs the static page check: a wrong import comes back as ordinary retry feedback, not at the final step.
    [Fact]
    public async Task A_page_task_with_a_wrong_import_fails_its_own_verify_and_is_told_what_to_fix()
    {
        var model = new ScriptedChatClient(
            Say("Approach: write the page"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = PageCode("./mock-ui") }),
            Call("declare_done", new { summary = "wrote the page" }), Say("done"),
            Call("write_file", new { path = NewFile, content = PageCode("@acme/ui") }),
            Call("declare_done", new { summary = "fixed the import" }), Say("done"));
        UiText T(string x) => new("x.json", "00", x);
        UiScreen Screen(string name, string component, string spec, string[] overlays, params string[] manifests) =>
            new(name, component, NewFile, T(spec), T(""), Microsoft.FSharp.Collections.ListModule.OfSeq(manifests.Select(T)), Microsoft.FSharp.Collections.FSharpList<Tuple<string, string>>.Empty,
                Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<UiHoldoutCase>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty,
                Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<UiPath>.Empty, Microsoft.FSharp.Collections.ListModule.OfSeq(overlays), Microsoft.FSharp.Collections.FSharpList<UiText>.Empty, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), shapeHandover: b => b.WithUi(Microsoft.FSharp.Collections.ListModule.OfSeq(new[]
        {
            Screen("orders", "OrdersPage", PageSpec, ["orders-edit"], PageManifest, ButtonManifest),
            Screen("orders-edit", "EditDialog", PopupSpec, [], ButtonManifest),
        })));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        // The fixed page is then judged by the existing UI guard (its own gate, not under test here), so the end state is not asserted.
        var own = Assert.Single(h.Rows(LedgerKinds.TaskEvent), e => e.Payload!.Contains("verify_completed") && e.Payload.Contains("ui page code") && e.Payload.Contains("\"exitCode\":1"));
        Assert.Contains("mock-ui", own.Payload);
    }

    private sealed class StubContext(Func<BundleRequest, BundleFetch> answer) : IContextSource
    {
        public List<BundleRequest> Asked { get; } = [];
        public Task<BundleFetch> FetchAsync(BundleRequest request, CancellationToken ct) { Asked.Add(request); return Task.FromResult(answer(request)); }
    }

    [Fact]
    public async Task Each_phase_asks_for_its_roles_bundle_and_the_answer_or_the_miss_is_ledgered_without_stopping_the_run()
    {
        var model = new ScriptedChatClient(
            Call("list_files", new { directory = "src/Fares.Data" }), Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }), Say("done"));
        var context = new StubContext(r => new BundleFetch.Missed("designc", "timed out"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), context: context);

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(["test-author", "implementer"], context.Asked.Select(r => r.Role).Distinct());
        Assert.All(context.Asked, r => { Assert.Equal("T-001", r.Task); Assert.Equal(h.Handover.Id, r.Handover); });
        var rows = h.Rows(LedgerKinds.Context).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => { Assert.Equal("missed", r.Outcome); Assert.Equal("T-001", r.TaskId); Assert.Contains("timed out", r.Payload); });
    }

    [Fact]
    public async Task With_no_context_source_the_run_asks_for_nothing_and_writes_no_context_rows()
    {
        var model = new ScriptedChatClient(
            Call("list_files", new { directory = "src/Fares.Data" }), Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "x" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "y" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Empty(h.Rows(LedgerKinds.Context)); // a run with no source set up has no per-phase "missed" rows to read past
    }

    /// A check that generates files (p compile, test logs) under testWrites: they are output,
    /// not tests, and must reach neither the tests commit nor the task's commit.
    [Fact]
    public async Task Files_a_check_generates_are_never_committed()
    {
        const string generated = "tests/Fares.Data.Tests/P/PGenerated/Gen.cs";
        var task = Plans.Task("T-001", Plans.Auto("generates then checks",
            $"mkdir -p tests/Fares.Data.Tests/P/PGenerated && echo gen > {generated} && test -f {NewFile}"));
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.True(File.Exists(Path.Combine(integration, NewFile)));
        var everCommitted = await h.GitIn(integration, "log", "--all", "--name-only", "--format=");
        Assert.DoesNotContain(generated, everCommitted.Output);
    }

    /// live2: the P check's `p compile` left generated C# inside the test project, and every later
    /// dotnet check in the same run compiled it and failed. Each check starts from the tree as found.
    /// live run 20261015-161547: obj/ was committed (the new repo had no .gitignore), the Implementer's build
    /// changed it, scope enforcement reverted it as outside its writes and that cancelled done every turn until the
    /// stall rule parked the task. A build touching tracked build output is not a scope violation.
    [Fact]
    public async Task A_build_that_changes_tracked_build_output_outside_the_writes_still_lets_done_count()
    {
        const string obj = "tests/Fares.Data.Tests/obj/project.assets.json";
        TeamHarness? harness = null;
        void Build() => File.WriteAllText(Path.Combine(harness!.Services.Git.TeamPath(TeamHarness.RunId, "team-T-001"), obj), "{\"restored\": 2}\n");
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            After(Call("declare_done", new { summary = "added BookingStatus" }), Build), Say("done"));
        using var h = harness = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Directory.CreateDirectory(Path.Combine(integration, "tests/Fares.Data.Tests/obj"));
        await File.WriteAllTextAsync(Path.Combine(integration, obj), "{}\n");
        await h.GitIn(integration, "add", "-f", obj);
        await h.GitIn(integration, "commit", "-q", "-m", "obj committed by mistake");

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Empty(h.Rows(LedgerKinds.ScopeViolation));
        Assert.Equal(0, model.Remaining);
    }

    /// A stall is pipeline trouble, not a design question: the task fails with a reason that says what the
    /// harness saw (here: the same out-of-scope change reverted every turn, so done never counted), and no
    /// needs-decision reaches the registry's gate.
    [Fact]
    public async Task A_stalled_task_fails_with_the_cause_and_raises_no_needs_decision()
    {
        const string stray = "Stray.cs";
        TeamHarness? harness = null;
        void Touch() => File.WriteAllText(Path.Combine(harness!.Services.Git.TeamPath(TeamHarness.RunId, "team-T-001"), stray), "// stray\n");
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            After(Call("declare_done", new { summary = "added BookingStatus" }), Touch), Say("done"),
            After(Call("declare_done", new { summary = "done again" }), Touch), Say("done"),
            After(Call("declare_done", new { summary = "done again" }), Touch), Say("done"));
        using var h = harness = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Null(result.Blocked);
        Assert.Contains("not making progress", result.Failure);
        Assert.Contains($"reverted changes outside its writes every turn ({stray})", result.Failure);
        Assert.Equal(0, model.Remaining);
    }

    [Fact]
    public async Task A_check_never_sees_the_files_an_earlier_check_generated()
    {
        const string generated = "tests/Fares.Data.Tests/P/PGenerated/Gen.cs";
        var task = Plans.Task("T-001",
            Plans.Auto("generates", $"mkdir -p tests/Fares.Data.Tests/P/PGenerated && echo gen > {generated}"),
            Plans.Auto("needs a clean tree", $"test ! -e {generated} && test -f {NewFile}"));
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task Files_the_baseline_suite_generates_are_never_committed()
    {
        const string generated = "tests/Fares.Data.Tests/baseline.log";
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), suiteCommand: $"echo log > {generated}");

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var everCommitted = await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "log", "--all", "--name-only", "--format=");
        Assert.DoesNotContain(generated, everCommitted.Output);
    }

    /// live1: the red run's P check failed on NU1301 (no network), was taken as red, and the
    /// Implementer then had no way to make it pass. It is an infrastructure fault: park.
    [Fact]
    public async Task A_red_run_the_sandbox_could_not_run_parks_instead_of_reaching_the_Implementer()
    {
        var task = Plans.Task("T-001",
            Plans.Auto("file exists", $"test -f {NewFile}"),
            Plans.Auto("P model check", "echo 'P.csproj : error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.'; exit 1"));
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);

        Assert.Equal(TeamStatus.Blocked, result.Status);
        Assert.Equal(0, model.Remaining); // no Implementer turn
        Assert.Equal("environment", result.Blocked!.Source);
        Assert.Contains("P model check", result.Blocked.Question);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Payload?.Contains("tests_authored") == true);
    }

    /// A check that times out (twice: the gate re-runs it alone once) says nothing about the code:
    /// not red, not green. The task parks as an environment problem.
    [Fact]
    public async Task A_red_run_that_times_out_is_not_red_evidence_and_parks()
    {
        var task = Plans.Task("T-001", Plans.Auto("slow check", "sleep 5", timeoutSeconds: 1));
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);

        Assert.Equal(TeamStatus.Blocked, result.Status);
        Assert.Equal("environment", result.Blocked!.Source);
        Assert.Contains("slow check", result.Blocked.Question);
        Assert.Equal(0, model.Remaining);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Payload?.Contains("tests_authored") == true);
    }

    [Fact]
    public async Task A_green_verify_that_times_out_parks_instead_of_counting_an_attempt_as_failed_code()
    {
        var task = Plans.Task("T-001", Plans.Auto("slow once built", $"test -f {NewFile} && sleep 5", timeoutSeconds: 1));
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);

        Assert.Equal(TeamStatus.Blocked, result.Status);
        Assert.Equal("environment", result.Blocked!.Source);
        Assert.Contains("slow once built", result.Blocked.Question);
        Assert.Equal(0, model.Remaining); // no second Implementer turn to "fix" a timeout
    }

    private const string Branchy = "class BookingStatus { int F(int x) { if (x > 1) x++; if (x > 2) x++; if (x > 3) x++; return x; } }\n";
    private static readonly QualityThresholds Tight = new(2, 30.0, 80);

    [Fact]
    public async Task In_block_mode_new_code_over_a_quality_threshold_fails_the_verify_and_the_Implementer_fixes_it()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = Branchy }), Call("declare_done", new { summary = "too branchy" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "simpler" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: new QualityPolicy(QualityMode.Block, Tight));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "quality" && e.Outcome == "blocked" && e.Payload!.Contains("BookingStatus.F"));
    }

    [Fact]
    public async Task In_block_mode_a_project_reference_the_model_does_not_allow_fails_the_verify()
    {
        const string csproj = "src/Fares.Data/Fares.Data.csproj";
        const string refsRating = "<Project><ItemGroup><ProjectReference Include=\"..\\Surcharge.Engine\\Surcharge.Engine.csproj\" /></ItemGroup></Project>\n";
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("write_file", new { path = csproj, content = refsRating }), Call("declare_done", new { summary = "referenced surcharge" }), Say("done"),
            Call("write_file", new { path = csproj, content = "<Project />\n" }), Call("declare_done", new { summary = "dropped the reference" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: new QualityPolicy(QualityMode.Block, new QualityThresholds(50, 100.0, 500)));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "blocked" && e.Payload!.Contains("Bookings DB") && e.Payload.Contains("Surcharge Engine") && e.Payload.Contains("translation_error"));
    }

    private const string DataCsproj = "src/Fares.Data/Fares.Data.csproj";
    private const string RefsSurcharge = "<Project><ItemGroup><ProjectReference Include=\"..\\Surcharge.Engine\\Surcharge.Engine.csproj\" /></ItemGroup></Project>\n";
    private static readonly QualityThresholds Loose = new(50, 100.0, 500);

    private static ScriptedChatClient AddsReference(bool fixIt = false)
    {
        return fixIt
            ? new ScriptedChatClient(
                Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
                Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
                Call("write_file", new { path = DataCsproj, content = RefsSurcharge }), Call("declare_done", new { summary = "referenced surcharge" }), Say("done"),
                Call("write_file", new { path = DataCsproj, content = "<Project />\n" }), Call("declare_done", new { summary = "dropped the reference" }), Say("done"))
            : new ScriptedChatClient(
                Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
                Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
                Call("write_file", new { path = DataCsproj, content = RefsSurcharge }), Call("declare_done", new { summary = "referenced surcharge" }), Say("done"));
    }

    [Fact]
    public async Task In_report_mode_a_disallowed_reference_passes_and_logs_the_edge_and_an_asbuilt_row()
    {
        using var h = await TeamHarness.CreateAsync(AddsReference(), new Limits(8, 3), qualityPolicy: new QualityPolicy(QualityMode.Report, Loose));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "reported");
        Assert.Contains("Bookings DB", row.Payload);
        Assert.Contains("Surcharge Engine", row.Payload);
        Assert.Contains("\"origin\":\"translation_error\"", row.Payload);
        Assert.Contains("\"kind\":\"project\"", row.Payload);
        var edge = Assert.Single(h.Rows(LedgerKinds.AsBuiltEdge));
        Assert.Equal("reported", edge.Outcome);
        Assert.Equal("""{"from":"Fares Platform/Bookings DB","to":"Fares Platform/Surcharge Engine"}""", edge.Payload);
    }

    [Fact]
    public async Task Global_block_with_allowList_report_passes_and_logs_reported()
    {
        var policy = new QualityPolicy(QualityMode.Block, Loose, AllowList: new AllowListPolicy(QualityMode.Report, new Dictionary<string, QualityMode>()));
        using var h = await TeamHarness.CreateAsync(AddsReference(), new Limits(8, 3), qualityPolicy: policy);

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "reported");
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Outcome == "blocked");
    }

    [Fact]
    public async Task Global_report_with_allowList_block_blocks_and_the_next_brief_names_the_missing_relationship()
    {
        var policy = new QualityPolicy(QualityMode.Report, Loose, AllowList: new AllowListPolicy(QualityMode.Block, new Dictionary<string, QualityMode>()));
        var model = AddsReference(fixIt: true);
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: policy);

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "blocked");
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("[EDGE Fares Platform/Bookings DB->Fares Platform/Surcharge Engine]") && m.Text.Contains("Why: The design has no relationship Fares Platform/Bookings DB → Fares Platform/Surcharge Engine") && m.Text.Contains("Fix: ") && m.Text.Contains("Model: "));
    }

    [Fact]
    public async Task A_dependencies_file_that_lifts_a_container_rel_allows_what_the_plain_relationships_would_flag()
    {
        using var h = await TeamHarness.CreateAsync(AddsReference(), new Limits(8, 3), qualityPolicy: new QualityPolicy(QualityMode.Block, Loose),
            shapeHandover: b => b.WithDependencies(b.Elements.Select(e => (e.Id.Value, e.Name.Contains("Bookings DB") ? new[] { "Fares Platform/Surcharge Engine" } : [])).ToArray()));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome is "blocked" or "reported");
    }

    [Theory]
    [InlineData("Api", "blocked")]
    [InlineData("Ui", "reported")]
    public async Task The_mode_is_decided_by_the_tasks_repo(string repo, string outcome)
    {
        var policy = new QualityPolicy(QualityMode.Report, Loose, AllowList: new AllowListPolicy(QualityMode.Report,
            new Dictionary<string, QualityMode> { ["Api"] = QualityMode.Block, ["Ui"] = QualityMode.Report }));
        using var h = await TeamHarness.CreateAsync(AddsReference(), new Limits(4, 1), qualityPolicy: policy,
            shapeHandover: b => { var all = Microsoft.FSharp.Collections.ListModule.OfSeq(b.Elements.Select(e => new ElementSpec(e.Id, e.Name, e.CodeAreas, e.Risk, e.InScope, Microsoft.FSharp.Core.FSharpOption<string>.Some(repo), e.Why, e.Gaps, e.Kind))); return new Handover(b.Id, b.Digest, all, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs, b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts, b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, b.AcceptanceChecks, b.Invariants, b.RelationshipDesigns, b.EventContracts); });

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == outcome && e.Payload!.Contains($"\"repo\":\"{repo}\""));
    }

    [Fact]
    public async Task A_disallowed_reference_the_baseline_already_had_is_ledgered_as_an_asbuilt_edge_and_must_be_cleared_when_the_file_is_touched()
    {
        const string csproj = "src/Fares.Data/Fares.Data.csproj";
        const string refsRating = "<Project><ItemGroup><ProjectReference Include=\"..\\Surcharge.Engine\\Surcharge.Engine.csproj\" /></ItemGroup></Project>\n";
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("write_file", new { path = csproj, content = refsRating + "<!-- touched -->\n" }), Call("declare_done", new { summary = "kept the reference" }), Say("done"),
            Call("write_file", new { path = csproj, content = "<Project />\n" }), Call("declare_done", new { summary = "cleared the reference" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: new QualityPolicy(QualityMode.Block, new QualityThresholds(50, 100.0, 500)));
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        await File.WriteAllTextAsync(Path.Combine(integration, csproj), refsRating);
        await h.GitIn(integration, "add", "-A");
        await h.GitIn(integration, "commit", "-qm", "old reference");

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var edge = Assert.Single(h.Rows(LedgerKinds.AsBuiltEdge));
        Assert.Equal(("quality", "debt", "T-001"), (edge.Stage, edge.Outcome, edge.TaskId));
        Assert.Equal("""{"from":"Fares Platform/Bookings DB","to":"Fares Platform/Surcharge Engine"}""", edge.Payload);
    }

    [Fact]
    public async Task In_report_mode_the_same_code_passes_and_the_finding_is_in_the_ledger()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = Branchy }), Call("declare_done", new { summary = "branchy" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: new QualityPolicy(QualityMode.Report, Tight));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "quality" && e.Outcome == "reported");
    }

    private static Mutant Mut(string id, string file, int line, string mutator, MutantStatus status, params string[] ran) =>
        new(id, file, line, mutator, status, Factory.Core.Core.ToList(ran), Factory.Core.Core.ToList<string>([]));
    private static Mutant Survivor(string id = "m1") => Mut(id, NewFile, 1, "Equality", MutantStatus.Survived, "BookingTests.Draft");
    private static Mutant Killed(string id = "m2") => Mut(id, NewFile, 1, "Arithmetic", MutantStatus.Killed);
    private static QualityPolicy MutationOn(QualityMode mode) =>
        new(QualityMode.Off, Tight, new MutationPolicy(mode, new MutationThresholds(0.8)));

    private static ScriptedChatClient TestsThenImpl(params Microsoft.Extensions.AI.ChatResponse[] more) => new([
        Say("Approach: test first"),
        Call("write_file", new { path = TestFile, content = $"test -f {NewFile}\n" }),
        Call("declare_done", new { summary = "tests" }), Say("done"),
        Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
        Call("declare_done", new { summary = "impl" }), Say("done"),
        .. more]);

    [Fact]
    public async Task In_block_mode_surviving_mutants_send_the_task_back_to_the_TestAuthor_with_the_survivors()
    {
        var model = TestsThenImpl(Say("I cannot strengthen these"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(Survivor(), Killed());

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.NotEqual(TeamStatus.Passed, result.Status);
        Assert.Equal([NewFile], h.Mutation.Asked.Single());
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "mutation" && e.Outcome == "blocked" && e.Payload!.Contains("BookingStatus.cs:1") && e.Payload!.Contains("tests that ran it: BookingTests.Draft"));
        Assert.Contains(h.Rows(LedgerKinds.TaskEvent), e => e.Payload!.Contains("returned_to_test_author"));
        Assert.Contains(model.Requests.Last(), m => m.Text.Contains("mutants of the code this task changed survived"));
    }

    private static Microsoft.Extensions.AI.ChatResponse[] ClaimEquivalent(string id) =>
    [
        Call("declare_equivalent", new { mutantId = id, reason = "the comparison is on an unreachable branch" }),
        Call("declare_done", new { summary = "claimed" }), Say("done"),
        // no implementer turn: its code is still there, so verify runs first
    ];

    [Fact]
    public async Task A_survivor_the_TestAuthor_declared_equivalent_and_the_reviewer_confirmed_is_left_out_of_the_score()
    {
        var model = TestsThenImpl(ClaimEquivalent("m1"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(6, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(Survivor(), Killed()).Then(Survivor(), Killed());
        h.Reviewer.ThenConfirmEquivalent("m1");

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal("m1", h.Reviewer.EquivalenceRequests.Single().Claims.Single().Mutant.Id);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "mutation" && e.Outcome == "equivalent_confirmed");
    }

    [Fact]
    public async Task A_declared_equivalent_the_reviewer_does_not_confirm_still_counts_as_a_survivor_and_goes_back_with_that_said()
    {
        var model = TestsThenImpl([.. ClaimEquivalent("m1"), Say("I cannot strengthen these")]);
        using var h = await TeamHarness.CreateAsync(model, new Limits(5, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(Survivor(), Killed()).Then(Survivor(), Killed());

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.NotEqual(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "mutation" && e.Outcome == "equivalent_rejected");
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "mutation" && e.Outcome == "blocked" && e.Payload!.Contains("reviewer did not accept it"));
    }

    [Fact]
    public void Only_the_TestAuthor_may_declare_a_mutant_equivalent()
    {
        var policy = new Factory.Harness.RoleAllowListPolicy();
        var none = new Dictionary<string, object?>();
        Assert.True(policy.Evaluate(Factory.Harness.Roles.TestAuthor, "declare_equivalent", none).Allowed);
        Assert.False(policy.Evaluate(Factory.Harness.Roles.Implementer, "declare_equivalent", none).Allowed);
        Assert.False(policy.Evaluate(Factory.Harness.Roles.Reviewer, "declare_equivalent", none).Allowed);
        Assert.True(policy.Evaluate(Factory.Harness.Roles.Reviewer, "confirm_equivalents", none).Allowed);
        Assert.False(policy.Evaluate(Factory.Harness.Roles.TestAuthor, "confirm_equivalents", none).Allowed);
    }

    private const string Existing = "src/Fares.Data/Booking.cs";
    private static Mutant OnExisting(string id, MutantStatus status) => Mut(id, Existing, 2, "Equality", status);

    /// The implementation edits a file the baseline already has, so the baseline can be measured.
    private static ScriptedChatClient EditsExisting(params Microsoft.Extensions.AI.ChatResponse[] more) => new([
        Say("Approach: test first"),
        Call("write_file", new { path = TestFile, content = $"grep -q more {Existing}\n" }),
        Call("declare_done", new { summary = "tests" }), Say("done"),
        Call("write_file", new { path = Existing, content = "// booking\n// more\n" }),
        Call("declare_done", new { summary = "impl" }), Say("done"),
        .. more]);

    [Fact]
    public async Task A_file_that_already_scored_lower_on_the_baseline_is_held_to_that_score_not_the_threshold()
    {
        using var h = await TeamHarness.CreateAsync(EditsExisting(), new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(OnExisting("s", MutantStatus.Survived), OnExisting("k", MutantStatus.Killed)) // the task: 50% < 80%
            .Then(OnExisting("b1", MutantStatus.Survived), OnExisting("b2", MutantStatus.Survived), OnExisting("b3", MutantStatus.Killed)); // baseline 33%: 50% is no worse

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(2, h.Mutation.Asked.Count);
        Assert.NotEqual(h.Mutation.Worktrees[0], h.Mutation.Worktrees[1]);
        Assert.Equal([Existing], h.Mutation.Asked[1]);
    }

    [Fact]
    public async Task A_file_that_scored_higher_on_the_baseline_still_needs_only_the_threshold()
    {
        using var h = await TeamHarness.CreateAsync(EditsExisting(Say("I cannot strengthen these")), new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(OnExisting("s", MutantStatus.Survived), OnExisting("k", MutantStatus.Killed))
            .Then(OnExisting("b1", MutantStatus.Killed), OnExisting("b2", MutantStatus.Killed)); // baseline 100%; required is min(80%, 100%)

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.NotEqual(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task A_mutation_score_on_the_gate_passes()
    {
        var model = TestsThenImpl();
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(Killed("a"), Killed("b"), Killed("c"), Killed("d"), Survivor()); // 80%

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task In_report_mode_survivors_are_in_the_ledger_and_the_task_passes()
    {
        var model = TestsThenImpl();
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Report));
        h.Mutation.Then(Survivor());

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "mutation" && e.Outcome == "reported");
    }

    private static System.Text.Json.JsonElement PayloadOf(TeamHarness h, string outcome) =>
        System.Text.Json.JsonDocument.Parse(h.Rows(LedgerKinds.Verify).First(e => e.Stage == "mutation" && e.Outcome == outcome).Payload!).RootElement;

    [Theory]
    [InlineData(QualityMode.Report)]
    [InlineData(QualityMode.Block)]
    public async Task A_skipped_mutation_run_logs_a_skipped_row_naming_the_empty_glob_and_never_blocks(QualityMode mode)
    {
        var model = TestsThenImpl();
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(mode));
        h.Mutation.ThenSkipped("--mutate glob '**/x/Gone.cs' matches no file, so no mutant run for it");

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains("**/x/Gone.cs", PayloadOf(h, "skipped").GetProperty("reason").GetString());
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Stage == "mutation" && e.Outcome == "clean");
    }

    [Fact]
    public async Task In_report_mode_a_clean_mutation_row_carries_the_score_and_the_files()
    {
        var model = TestsThenImpl();
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Report));
        h.Mutation.Then(Killed("a"), Killed("b"), Killed("c"), Killed("d"), Survivor()); // 80%, passes

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        var p = PayloadOf(h, "clean");
        Assert.Equal(0.8, p.GetProperty("score").GetDouble(), 3);
        var file = Assert.Single(p.GetProperty("files").EnumerateArray());
        Assert.Equal(NewFile, file.GetProperty("file").GetString());
        Assert.Equal(0.8, file.GetProperty("required").GetDouble(), 3);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, file.GetProperty("baseline").ValueKind);
        Assert.Equal((4, 1, 0, 0), (file.GetProperty("killed").GetInt32(), file.GetProperty("survived").GetInt32(), file.GetProperty("no_coverage").GetInt32(), file.GetProperty("timeout").GetInt32()));
        Assert.Equal(1, p.GetProperty("attempt").GetInt32());
    }

    [Fact]
    public async Task Reported_and_blocked_mutation_rows_carry_the_score_too()
    {
        foreach (var (mode, outcome) in new[] { (QualityMode.Report, "reported"), (QualityMode.Block, "blocked") })
        {
            var model = TestsThenImpl(Say("I cannot strengthen these"));
            using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(mode));
            h.Mutation.Then(Survivor(), Killed());

            await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

            var p = PayloadOf(h, outcome);
            Assert.Equal(0.5, p.GetProperty("score").GetDouble(), 3);
            Assert.Equal(NewFile, p.GetProperty("files")[0].GetProperty("file").GetString());
            Assert.True(p.TryGetProperty("survivors", out _));
        }
    }

    [Fact]
    public async Task A_mutation_run_that_times_out_parks_the_task_as_an_environment_problem()
    {
        var model = TestsThenImpl();
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.ThenTimeout();

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Blocked, result.Status);
        Assert.Equal("environment", result.Blocked!.Source);
    }

    [Fact]
    public async Task Tests_that_pass_on_the_existing_code_are_red_evidence_when_they_kill_a_mutant()
    {
        const string existing = "src/Fares.Data/Booking.cs";
        var model = new ScriptedChatClient(
            Say("Approach: pin the existing behaviour"),
            Call("write_file", new { path = TestFile, content = $"test -f {existing}\n" }),
            Call("declare_done", new { summary = "pins Booking" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "impl" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(Mut("k1", existing, 1, "Block", MutantStatus.Killed)); // red run: the test killed a mutant of Booking.cs

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.TaskEvent), e => e.Payload!.Contains("against_mutant"));
    }

    [Fact]
    public async Task Tests_that_pass_on_the_existing_code_and_kill_nothing_stay_with_the_TestAuthor()
    {
        var model = new ScriptedChatClient(
            Say("Approach: pin"),
            Call("write_file", new { path = TestFile, content = "test -f src/Fares.Data/Booking.cs\n" }),
            Call("declare_done", new { summary = "pins Booking" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(2, 3), qualityPolicy: MutationOn(QualityMode.Block));
        h.Mutation.Then(Mut("s1", "src/Fares.Data/Booking.cs", 1, "Block", MutantStatus.Survived));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.NotEqual(TeamStatus.Passed, result.Status);
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Payload!.Contains("against_mutant"));
    }

    [Fact]
    public async Task Failing_verify_gets_one_verify_row_per_attempt_then_fails_the_team()
    {
        var never = Plans.Task("T-001", Plans.Auto("never passes", "test -f does-not-exist"));
        var model = new ScriptedChatClient(
            Say("Approach: try"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "// 1\n" }), Call("declare_done", new { summary = "1" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "// 2\n" }), Call("declare_done", new { summary = "2" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 2));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(never), NoAnswers, default);

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Equal(2, h.Rows(LedgerKinds.Verify).Count(e => e.Stage == "verify"));
        Assert.Equal("Failed", h.Rows(LedgerKinds.TaskEvent).Last().Outcome);
        // the second acting turn saw the first attempt's failure
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("What failed last time"));
    }

    [Fact]
    public async Task Exhausted_turn_budget_fails_without_calling_the_model_again()
    {
        var model = new ScriptedChatClient(
            Say("Approach: try"),
            Call("write_file", new { path = TestFile, content = "test -f src/Fares.Data/BookingStatus.cs\n" }), Say("still working"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(2, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Contains("TurnBudgetExhausted", result.Failure);
        Assert.Equal(0, model.Remaining);
    }

    [Fact]
    public async Task Needs_decision_blocks_and_an_answer_resumes_from_the_ledger()
    {
        var model = new ScriptedChatClient(
            Say("Approach: need a status list"),
            Call("raise_needs_decision", new { question = "Which booking statuses exist?", options = new[] { new { id = "A", summary = "Draft only", consequence = "one initial status" }, new { id = "B", summary = "Draft and Bound", consequence = "two initial statuses" } }, recommended = "A" }), Say("asked"),
            // after the answer
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft, Bound }\n" }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var team = TeamHarness.TeamOf(T001());

        var first = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(team, NoAnswers, default);

        Assert.Equal(TeamStatus.Blocked, first.Status);
        Assert.Equal("Which booking statuses exist?", first.Blocked!.Question);
        Assert.Equal("agent", first.Blocked.Source);

        // a fresh runner (as after a restart) replays the ledger and continues with the answer
        var answers = new Dictionary<string, DecisionAnswer> { ["T-001"] = new("T-001", "D-0002", "Draft and Bound only") };
        var second = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(team, answers, default);

        Assert.Equal(TeamStatus.Passed, second.Status);
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("Draft and Bound only"));

        // the designer's note is ledgered, so a loop restarted after the answer can put it back in the brief (finding 12)
        var bound = new List<LedgerEvent>();
        await foreach (var e in h.Services.Ledger.ReadAsync(TeamHarness.RunId)) if (e.Kind == LedgerKinds.DecisionBound) bound.Add(e);
        Assert.Contains("Draft and Bound only", Assert.Single(bound).Payload);
    }

    /// live2: the Implementer found the fault was in the test project, outside its writes, and
    /// could only park. Broken tests go back to the TestAuthor instead; no human is needed.
    [Fact]
    public async Task The_Implementer_hands_broken_tests_back_to_the_TestAuthor_instead_of_parking()
    {
        const string fixture = "tests/Fares.Data.Tests/fixture.txt";
        const string problem = "status.sh needs tests/Fares.Data.Tests/fixture.txt, which is outside my writes";
        var model = new ScriptedChatClient(
            Say("Approach: test first"),
            Call("write_file", new { path = TestFile, content = $"test -f {NewFile} && test -f {fixture}\n" }),
            Call("declare_done", new { summary = "status test" }), Say("done"),
            // implementer: writes the code, finds the test can never pass
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("return_to_test_author", new { problem }), Say("handed back"),
            // test author again
            Call("write_file", new { path = fixture, content = "x\n" }),
            Call("declare_done", new { summary = "added the fixture" }), Say("done"));
            // no implementer turn: its code is still there, so verify runs first
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        Assert.Empty(h.Rows(LedgerKinds.NeedsDecision));
        Assert.Contains(h.Rows(LedgerKinds.TaskEvent), e => e.Payload!.Contains("returned_to_test_author"));
        Assert.Equal(2, h.Rows(LedgerKinds.Verify).Count(e => e.Stage == "red_run"));
        Assert.Single(h.Rows(LedgerKinds.Turn), e => e.Payload!.Contains($"\"role\":\"{Roles.Implementer}\""));
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains(problem));
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.True(File.Exists(Path.Combine(integration, fixture)));
    }

    private static IEnumerable<string> ToolResults(ScriptedChatClient model) =>
        model.Requests.SelectMany(r => r).SelectMany(m => m.Contents)
            .OfType<Microsoft.Extensions.AI.FunctionResultContent>()
            .DistinctBy(f => f.CallId) // each request re-sends the turn so far
            .Select(f => f.Result?.ToString() ?? "");

    private static PlannedTask WithTest() => Plans.Task("T-001", Plans.Auto("status test", $"sh {TestFile}"));

    [Fact]
    public async Task TestAuthor_writes_only_tests_and_Implementer_writes_only_code()
    {
        const string realTest = "test -f src/Fares.Data/BookingStatus.cs\n";
        var model = new ScriptedChatClient(
            Say("Approach: test first"),
            // test author: code is refused, the test is not
            Call("write_file", new { path = NewFile, content = "// sneaky\n" }),
            Call("write_file", new { path = TestFile, content = realTest }),
            Call("declare_done", new { summary = "status test" }), Say("done"),
            // implementer: the test is refused, the code is not
            Call("write_file", new { path = TestFile, content = "exit 0\n" }),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var denied = ToolResults(model).Where(r => r.StartsWith("DENIED")).ToList();
        Assert.Equal(2, denied.Count);
        Assert.Contains(NewFile, denied[0]);
        Assert.Contains(TestFile, denied[1]);
        Assert.Equal([Roles.TestAuthor, Roles.Implementer],
            h.Rows(LedgerKinds.ToolCall).Where(e => e.Outcome == "denied").Select(e => e.Stage));

        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "red_run" && e.Outcome == "failed");
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.Equal(realTest, await File.ReadAllTextAsync(Path.Combine(integration, TestFile)));
        Assert.Equal("public enum BookingStatus { Draft }\n", await File.ReadAllTextAsync(Path.Combine(integration, NewFile)));
    }

    [Fact]
    public async Task A_test_that_passes_against_the_stub_never_leaves_TestAuthor()
    {
        var model = new ScriptedChatClient(
            Say("Approach: test first"),
            Call("write_file", new { path = TestFile, content = "exit 0\n" }),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = TestFile, content = "true\n" }),
            Call("declare_done", new { summary = "tests again" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(3, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Contains("TurnBudgetExhausted", result.Failure);
        Assert.Equal(0, model.Remaining);
        Assert.Equal(2, h.Rows(LedgerKinds.Verify).Count(e => e.Stage == "red_run"));
        Assert.DoesNotContain(h.Rows(LedgerKinds.TaskEvent), e => e.Payload!.Contains("tests_authored"));
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("pass without the implementation"));
    }

    [Fact]
    public async Task A_vacuous_test_fails_the_stash_check_and_goes_back_to_TestAuthor()
    {
        // The test checks an ignored build artefact, which stashing the implementation leaves behind.
        const string artefact = "src/Fares.Data/bin/Fares.Data.dll";
        var model = new ScriptedChatClient(
            Say("Approach: test first"),
            Call("write_file", new { path = TestFile, content = $"test -f {artefact}\n" }),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = artefact, content = "binary\n" }),
            Call("declare_done", new { summary = "built" }), Say("done"),
            Say("I cannot make this test meaningful"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(4, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(WithTest()), NoAnswers, default);

        Assert.NotEqual(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "stash_check");
        var events = h.Rows(LedgerKinds.TaskEvent).ToList();
        var verified = events.FindIndex(e => e.Payload!.Contains("verify_completed"));
        Assert.Equal("Ready", events[verified].Outcome);
        Assert.DoesNotContain(events, e => e.Outcome == "Passed");
        Assert.Contains(model.Requests.Last(), m => m.Text.Contains("do not exercise the change"));
    }

    [Fact]
    public async Task Breaking_a_test_that_passed_before_blocks_Passed_until_it_passes_again()
        => await BreakAndRestoreAsync();

    /// The implementer's second turn on the task sends the same first brief message as its first, so it reads the
    /// first turn's cache breakpoint there; what failed last time comes after it.
    [Fact]
    public async Task A_roles_next_turn_on_a_task_repeats_the_first_message_of_its_brief()
    {
        var model = await BreakAndRestoreAsync();

        var briefs = model.Requests.Where(r => r[^1].Role == ChatRole.User)
            .Select(r => r.Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList()).ToList();
        var (first, second) = (briefs[^2], briefs[^1]);
        Assert.Equal(first[0], second[0]);
        Assert.DoesNotContain("What failed last time", second[0]);
        Assert.Contains("What failed last time", second[^1]);
    }

    private const string P2pCommand = "sh tests/p2p.sh";

    private static Handover WithP2p(Handover h, string command) => h.WithTests(TestMaps.Map(
        [TestMaps.Element("Fares Platform/Bookings DB", [], [TestMaps.Named("shell", "tests/p2p.sh", command)])]));

    private static void SeedP2p(string repo) =>
        File.WriteAllText(Path.Combine(repo, "tests", "p2p.sh"), "! grep -q BREAK src/Fares.Data/BookingStatus.cs 2>/dev/null\n");

    /// A test the handover names as pass-to-pass shows in the brief, and a change that breaks it comes back with a `p2p failed` row
    /// carrying the task id, even though the task has no JUnit suite (so no regression check).
    [Fact]
    public async Task A_named_pass_to_pass_test_is_in_the_brief_and_a_change_that_breaks_it_is_not_green_until_fixed()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "BREAK\n" }),
            Call("declare_done", new { summary = "added" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "fixed" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: SeedP2p);

        var result = await new TeamRunner(h.Services, WithP2p(h.Handover, P2pCommand), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("## Tests for this task") && m.Text.Contains(P2pCommand));
        var rows = h.Rows(LedgerKinds.Verify).Where(e => e.Stage == "p2p").ToList();
        Assert.Equal(["failed", "passed"], rows.Select(e => e.Outcome));
        Assert.All(rows, e => Assert.Equal("T-001", e.TaskId));
        Assert.All(rows, e => Assert.NotNull(e.TeamId));
        Assert.Contains("\"baseline_exit\":0", rows[0].Payload);
        Assert.Contains("tests/p2p.sh", rows[0].Payload);
        var baselines = h.Rows(LedgerKinds.Verify).Where(e => e.Stage == "p2p_baseline").ToList();
        Assert.Single(baselines);
        Assert.Contains("\"exit\":0", baselines[0].Payload);
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("These tests passed before this task and fail now"));
    }

    /// A command that already fails on the integration branch cannot say anything about this task: it is logged and never blocks.
    [Fact]
    public async Task A_pass_to_pass_command_that_is_red_on_the_baseline_is_logged_and_never_blocks()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "BREAK\n" }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: SeedP2p);

        var result = await new TeamRunner(h.Services, WithP2p(h.Handover, "false"), TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(["baseline_red"], h.Rows(LedgerKinds.Verify).Where(e => e.Stage == "p2p").Select(e => e.Outcome));
        Assert.Contains("\"exit\":1", h.Rows(LedgerKinds.Verify).Single(e => e.Stage == "p2p_baseline").Payload);
    }

    /// A task whose element has no named pass-to-pass tests logs `none` and runs as before.
    [Fact]
    public async Task A_task_with_no_named_tests_logs_none()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(["none"], h.Rows(LedgerKinds.Verify).Where(e => e.Stage == "p2p").Select(e => e.Outcome));
    }

    private static async Task<ScriptedChatClient> BreakAndRestoreAsync()
    {
        const string booking = "src/Fares.Data/Booking.cs";
        var model = new ScriptedChatClient(
            Say("Approach: replace Booking.cs with BookingStatus.cs"),
            Call("declare_done", new { summary = "verify block already fails" }), Say("done"),
            // implementer breaks Booking.exists on the way
            Call("delete_file", new { path = booking }),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "moved" }), Say("done"),
            // ... and puts it back after seeing the regression
            Call("write_file", new { path = booking, content = "// booking\n" }),
            Call("declare_done", new { summary = "restored Booking.cs" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), TeamHarness.SuiteCommand);

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "baseline");
        Assert.Equal(["failed", "passed"], h.Rows(LedgerKinds.Verify).Where(e => e.Stage == "regression").Select(e => e.Outcome));
        Assert.Equal(2, h.Rows(LedgerKinds.Verify).Count(e => e.Stage == "verify"));
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("What failed last time") && m.Text.Contains("Booking.exists"));
        Assert.Single(h.Rows(LedgerKinds.TaskEvent), e => e.Outcome == "Passed");
        return model;
    }
}
