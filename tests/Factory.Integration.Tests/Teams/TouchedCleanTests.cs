using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

/// IC7, touched files leave clean, through the task loop's gate path: debt the baseline already had is excused in a file the task
/// leaves alone and blocks in a file it changes. Made-up fixture repo only (the fares fixture handover), no model beyond the script.
public class TouchedCleanTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";
    private const string DataCsproj = "src/Fares.Data/Fares.Data.csproj";
    private static readonly QualityPolicy Block = new(QualityMode.Block, new QualityThresholds(50, 100.0, 500));

    private static string Refs(int count) =>
        "<Project><ItemGroup>" + string.Concat(Enumerable.Range(0, count).Select(i => $"<ProjectReference Include=\"..\\Surcharge.Engine\\Engine{i}.csproj\" />")) + "</ItemGroup></Project>\n";

    private static PlannedTask T001() => Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));

    private static void SeedDebt(string repo, int refs) => File.WriteAllText(Path.Combine(repo, DataCsproj), Refs(refs));

    [Fact]
    public async Task Adding_a_source_file_in_the_project_folder_does_not_make_project_reference_debt_block()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block, seedRepo: r => SeedDebt(r, 1));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome is "blocked" or "reported");
    }

    [Fact]
    public async Task Debt_in_a_csproj_the_task_edits_blocks_until_it_is_cleared_and_says_it_is_existing_debt()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("write_file", new { path = DataCsproj, content = Refs(1).Replace("<ItemGroup>", "<!-- touched --><ItemGroup>") }), Call("declare_done", new { summary = "touched the project" }), Say("done"),
            Call("write_file", new { path = DataCsproj, content = "<Project />\n" }), Call("declare_done", new { summary = "cleared it" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block, seedRepo: r => SeedDebt(r, 1));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "blocked" && e.Payload!.Contains("existing_debt_in_touched_file"));
        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains("Existing debt in a touched file") && m.Text.Contains($"this task changed {DataCsproj}") && m.Text.Contains("[EDGE Fares Platform/Bookings DB->Fares Platform/Surcharge Engine]"));
    }

    [Fact]
    public async Task A_new_violation_still_blocks_with_the_ordinary_origin()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("write_file", new { path = DataCsproj, content = Refs(1) }), Call("declare_done", new { summary = "referenced surcharge" }), Say("done"),
            Call("write_file", new { path = DataCsproj, content = "<Project />\n" }), Call("declare_done", new { summary = "dropped it" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block);

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        var row = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "blocked");
        Assert.Contains("translation_error", row.Payload);
        Assert.DoesNotContain("existing_debt_in_touched_file", row.Payload);
    }

    [Fact]
    public async Task The_brief_says_up_front_which_planned_file_carries_debt()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block, seedRepo: r => SeedDebt(r, 2));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains($"file {DataCsproj} has 2 existing violations of EDGE Fares Platform/Bookings DB->Fares Platform/Surcharge Engine; this task must clear them"));
    }

    [Fact]
    public async Task The_brief_also_names_a_planned_file_carrying_hard_invariant_debt()
    {
        const string Ship = "src/Fares.Data/Ship.cs";
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block,
            seedRepo: r => File.WriteAllText(Path.Combine(r, Ship), "class Ship { void Run(string id) { _log.Info(\"Shipped \" + id); } }\n"),
            shapeHandover: b => b.WithInvariants(("INV-9", "hard", [])));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains($"file {Ship} has 1 existing violation of INV INV-9; this task must clear it"));
    }

    [Fact]
    public async Task In_report_mode_invariant_debt_in_a_planned_file_is_advisory_not_a_must()
    {
        const string Ship = "src/Fares.Data/Ship.cs";
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block with { Mode = QualityMode.Report },
            seedRepo: r => File.WriteAllText(Path.Combine(r, Ship), "class Ship { void Run(string id) { _log.Info(\"Shipped \" + id); } }\n"),
            shapeHandover: b => b.WithInvariants(("INV-9", "hard", [])));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Contains(model.Requests.SelectMany(r => r), m => m.Text.Contains($"advisory: file {Ship} has 1 existing violation of INV INV-9 (not required in report mode)"));
        Assert.DoesNotContain(model.Requests.SelectMany(r => r), m => m.Text.Contains("this task must clear it"));
    }

    [Fact]
    public async Task Debt_over_the_per_file_limit_stops_the_task_before_any_model_turn_and_asks_for_a_cleanup_change()
    {
        var model = new ScriptedChatClient();
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block, seedRepo: r => SeedDebt(r, TouchedClean.MaxDebtPerFile + 1));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Failed, result.Status);
        Assert.Contains("split a cleanup change out first", result.Failure);
        Assert.Contains(DataCsproj, result.Failure);
        Assert.Empty(model.Requests);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "split_required");
    }

    [Fact]
    public async Task Debt_in_an_fsproj_the_task_edits_blocks_like_a_csproj()
    {
        const string fsproj = "src/Fares.Data/Fares.Data.fsproj";
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }),
            Call("write_file", new { path = fsproj, content = Refs(1).Replace("<ItemGroup>", "<!-- touched --><ItemGroup>") }), Call("declare_done", new { summary = "touched" }), Say("done"),
            Call("write_file", new { path = fsproj, content = "<Project />\n" }), Call("declare_done", new { summary = "cleared" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: Block, seedRepo: r => File.WriteAllText(Path.Combine(r, fsproj), Refs(1)));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "allow_list" && e.Outcome == "blocked" && e.Payload!.Contains("existing_debt_in_touched_file"));
    }

    [Fact]
    public async Task The_brief_does_not_ask_to_clear_debt_when_the_repos_allow_list_mode_is_off()
    {
        var policy = Block with { AllowList = new AllowListPolicy(QualityMode.Off, new Dictionary<string, QualityMode>()) };
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: policy, seedRepo: r => SeedDebt(r, 2));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.DoesNotContain(model.Requests.SelectMany(r => r), m => m.Text.Contains("this task must clear them"));
    }

    [Fact]
    public async Task The_brief_does_not_ask_to_clear_debt_when_quality_is_off_even_if_the_allow_list_blocks()
    {
        var policy = Block with { Mode = QualityMode.Off, AllowList = new AllowListPolicy(QualityMode.Block, new Dictionary<string, QualityMode>()) };
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"), Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = "public enum BookingStatus { Draft }\n" }), Call("declare_done", new { summary = "added" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), qualityPolicy: policy, seedRepo: r => SeedDebt(r, 2));

        await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(T001()), NoAnswers, default);

        Assert.DoesNotContain(model.Requests.SelectMany(r => r), m => m.Text.Contains("this task must clear them"));
    }
}
