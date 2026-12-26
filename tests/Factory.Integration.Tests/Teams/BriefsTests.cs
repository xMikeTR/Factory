using FactoryCore = global::Factory.Core.Core;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;
using Factory.Integration.Tests.Support;
using Factory.S2.Teams;
using Xunit;

namespace Factory.Integration.Tests.Teams;

public class BriefsTests
{
    /// live2: the planner chose Testcontainers and `pobserve`, neither of which the sandbox has.
    [Theory]
    [InlineData("planner")]
    [InlineData("task-planner")]
    [InlineData("test-author")]
    [InlineData("implementer")]
    public void Every_role_is_told_what_the_sandbox_can_run(string role)
    {
        var prompt = Briefs.Prompt(role);

        Assert.Contains("no network", prompt);
        Assert.Contains("no Docker daemon", prompt);
        Assert.Contains("pobserve-check <specs-dir> <SpecName> <log file|dir>", prompt);
        Assert.Contains("--expect-violation", prompt);
    }

    /// pilot P1: sandbox.md said "Nothing else is installed", so the planner built a C# Jint harness to run a
    /// JavaScript repo's tests. The runner image carries Node and npm (docker/runner/Dockerfile).
    [Theory]
    [InlineData("planner")]
    [InlineData("task-planner")]
    [InlineData("test-author")]
    [InlineData("implementer")]
    public void Every_role_is_told_the_sandbox_runs_Node_so_a_JavaScript_repo_is_tested_with_its_own_runner(string role)
    {
        var prompt = Briefs.Prompt(role);

        Assert.Contains("Node 22", prompt);
        Assert.Contains("node --test", prompt);
        Assert.Contains("not through a .NET harness", prompt);
    }

    /// live3: the planner told the code to log JSON lines, which the PObserve parser cannot read.
    [Fact]
    public void The_planner_is_told_the_line_format_PObserve_parses()
    {
        var prompt = Briefs.Prompt("planner");

        Assert.Contains("`pobserve <event> <payload> key=<id>`", prompt);
        Assert.Contains("pobserve-check db/pmodel/PSpec NoLostUpdate \"$LOGS\"", prompt);
    }

    [Fact]
    public async Task The_logging_contract_names_the_events_and_the_line_format_PObserve_parses()
    {
        var handover = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"),
            new S2Config([]), CancellationToken.None);

        var brief = Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null).Text;

        Assert.Contains("`eCommitted`", brief);
        Assert.Contains("`pobserve <event> <payload> key=<id>`", brief);
        Assert.Contains("`pobserve eCommitted 3 key=Q-42`", brief);
    }

    [Fact]
    public async Task The_tests_section_names_the_tests_and_commands_of_the_tasks_elements_and_the_prompt_points_to_it()
    {
        var plain = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"),
            new S2Config([]), CancellationToken.None);
        Assert.DoesNotContain("## Tests for this task", Briefs.Task(plain, Plans.Task("T-004"), [], null, null, null).Text);

        var handover = plain.WithTests(TestMaps.Map(
            [TestMaps.Element("Fares Platform/Bookings DB",
                [TestMaps.Named("acceptance", "tests/acceptance/db/AC-1.spec.ts", "npx playwright test tests/acceptance/db/AC-1.spec.ts")],
                [TestMaps.Named("dotnet", "tests/Fares.Data.Tests/Fares.Data.Tests.csproj", "dotnet test tests/Fares.Data.Tests/Fares.Data.Tests.csproj", "project-ref")])],
            ("Fares Platform/Bookings DB", "no existing test references its code")));
        var brief = Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null).Text;

        Assert.Contains("## Tests for this task", brief);
        Assert.Contains("Must pass at integration (frozen; do not edit):\n- `tests/acceptance/db/AC-1.spec.ts`".Replace("\n", Environment.NewLine), brief);
        Assert.Contains("- `tests/Fares.Data.Tests/Fares.Data.Tests.csproj`", brief);
        Assert.Contains("dotnet test tests/Fares.Data.Tests/Fares.Data.Tests.csproj", brief);
        Assert.Contains("No existing test covers Fares Platform/Bookings DB; the tests you write are its only cover.", brief);

        var prompt = Briefs.Prompt("implementer");
        Assert.Contains("Tests for this task", prompt);
        Assert.DoesNotContain("build and run the relevant tests as you go", prompt);
    }

    [Fact]
    public async Task The_context_section_inlines_each_file_with_why_it_is_there_and_marks_truncation()
    {
        var handover = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"),
            new S2Config([]), CancellationToken.None);
        PackFile[] context =
        [
            new("src/Booking.cs", ContextSource.TaskWritten, "class Booking {}", false),
            new("src/Repo.cs", ContextSource.NewNominated("Booking is loaded here"), "class Repo {}", false),
            new("src/Big.cs", ContextSource.Default, "class Big {", true),
        ];

        var brief = Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null, context).Text;

        Assert.Contains("## Context", brief);
        Assert.Contains("### `src/Booking.cs` (written by this task)\n```\nclass Booking {}\n```", brief);
        Assert.Contains("### `src/Repo.cs` (Booking is loaded here)", brief);
        Assert.Contains("### `src/Big.cs` (truncated to fit the context budget)", brief);
        Assert.DoesNotContain("## Context", Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null).Text);
    }

    /// What every turn of a role on a task repeats comes first, apart from what this turn adds, so the cache
    /// breakpoint on the brief's first message is read back by the next turn.
    [Fact]
    public async Task The_brief_holds_still_up_to_the_context_pack_and_this_turns_notes_follow()
    {
        var handover = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"),
            new S2Config([]), CancellationToken.None);
        PackFile[] context = [new("src/Booking.cs", ContextSource.TaskWritten, "class Booking {}", false)];

        var brief = Briefs.Task(handover, Plans.Task("T-004"), [], "note", "Booking.exists failed", "chose B", context);

        Assert.Contains("## How this task is verified", brief.Stable);
        Assert.DoesNotContain("## Context", brief.Stable);
        Assert.StartsWith("\n## Context", brief.Turn);
        foreach (var turn in new[] { "note", "Booking.exists failed", "chose B" }) Assert.Contains(turn, brief.Turn);
        Assert.Equal(brief.Stable + brief.Turn, brief.Text);
        Assert.Equal([brief.Stable, brief.Turn], brief.Messages.Select(m => m.Text));
        Assert.Equal([brief.Stable], Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null).Messages.Select(m => m.Text));
    }

    [Fact]
    public async Task Read_only_references_are_named_with_their_tools_and_a_handover_without_any_has_no_such_section()
    {
        var handover = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"),
            new S2Config([]), CancellationToken.None);
        var node = System.Text.Json.Nodes.JsonNode.Parse(FactoryCore.HandoverJson(handover))!.AsObject();
        node["references"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["key"] = "wpf", ["kind"] = "legacy" });
        var withRefs = FactoryCore.ParseHandover(node.ToJsonString());

        var brief = Briefs.Task(withRefs, Plans.Task("T-004"), [], null, null, null).Text;

        Assert.Contains("## Read-only references", brief);
        Assert.Contains("`wpf` (legacy)", brief);
        Assert.Contains("`read_reference`", brief);
        Assert.Contains("`list_reference`", brief);
        Assert.Contains("never write", brief);
        Assert.DoesNotContain("## Read-only references", Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null).Text);
    }

    private static ContextBundle Bundle()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "designc", "context-bundle.example.json"));
        return ((BundleFetch.Fetched)ContextBundle.Parse(json, new BundleRequest(null, null, null, "builder", []), "file")).Bundle;
    }

    [Fact]
    public async Task A_bundle_adds_its_procedures_and_parity_facts_to_the_stable_part_and_none_leaves_the_brief_as_it_was()
    {
        var handover = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"),
            new S2Config([]), CancellationToken.None);
        var plain = Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null);

        var withBundle = Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null, bundle: Bundle());

        Assert.Equal(plain.Turn, withBundle.Turn);
        Assert.StartsWith(plain.Stable, withBundle.Stable);
        Assert.Contains("## Procedures to follow (designc)", withBundle.Stable);
        Assert.Contains("### Change a list screen in the Tags UI (`change-ui-list`, version 2)", withBundle.Stable);
        Assert.Contains("1. Read the parity report for the screen before changing it.", withBundle.Stable);
        Assert.Contains("`ui:tags/list`: matched", withBundle.Stable);
        Assert.Contains("v-tags-date-format-diverged: diverged", withBundle.Stable);
        Assert.DoesNotContain("`el:Tags/Tags API`:", withBundle.Stable); // no verdict, no conflict: nothing to say
    }

    private static async Task<Handover> UiHandoverAsync(Func<string, string>? template = null)
    {
        var h = UiHandoverDir.Create();
        var state = Directory.CreateTempSubdirectory("brief-ui-state").FullName;
        var json = await HandoverInput.ResolveAsync(h.Dir, state, default);
        var handover = FactoryCore.ParseHandover(await File.ReadAllTextAsync(json));
        if (template is null) return handover;
        var s = handover.Ui.Single();
        var t = template(s.Template.Text);
        return handover.WithUi(FactoryCore.ToList([new UiScreen(s.Screen, s.Component, s.File, s.Spec, new UiText(s.Template.Path, s.Template.Sha256, t), s.Components, s.Previews, s.Holdout, s.HoldoutCases, s.Planned, s.Machine, s.Paths, s.Overlays, s.ModalComponents, s.MachineFile, s.MachineInfo, s.Layout)]));
    }

    private static PlannedTask Writer(string path) =>
        new(TaskId.NewTaskId("T-ui"), "title", "instructions", FactoryCore.ToList<ElementId>([]), FactoryCore.ToList([Plans.Pattern(path)]), FactoryCore.ToList<PathPattern>([]),
            FactoryCore.ToList<TaskId>([]), FactoryCore.ToList<DecisionId>([]), FactoryCore.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public async Task A_placed_popup_is_named_in_the_page_task_and_the_popup_task()
    {
        var h = await UiHandoverAsync();
        var s = h.Ui.Single();
        var place = "src/popups/ConfirmDialog.tsx";
        var page = new UiScreen(s.Screen, s.Component, s.File, s.Spec, s.Template, s.Components, s.Previews, s.Holdout, s.HoldoutCases, s.Planned, s.Machine, s.Paths,
            FactoryCore.ToList(["confirm"]), s.ModalComponents, s.MachineFile, s.MachineInfo, s.Layout);
        var layout = Microsoft.FSharp.Core.FSharpOption<UiLayoutPlan>.Some(new UiLayoutPlan(place, false, Microsoft.FSharp.Core.FSharpOption<string>.Some(place), Microsoft.FSharp.Core.FSharpOption<string>.None));
        var popup = new UiScreen("confirm", "ConfirmDialog", "", s.Spec, s.Template, s.Components, s.Previews, s.Holdout, s.HoldoutCases, s.Planned, s.Machine, s.Paths,
            FactoryCore.ToList<string>([]), s.ModalComponents, s.MachineFile, s.MachineInfo, layout);
        var handover = h.WithUi(FactoryCore.ToList([page, popup]));

        var pageBrief = Briefs.Task(handover, Writer(s.File), [], null, null, null).Text;
        Assert.Contains($"Import `ConfirmDialog` from `{place}`", pageBrief);
        var popupBrief = Briefs.Task(handover, Writer("src/popups/*.tsx"), [], null, null, null).Text;
        Assert.Contains($"Component `ConfirmDialog` of popup `confirm` belongs in `{place}`", popupBrief);
    }

    [Fact]
    public async Task A_task_that_owns_a_screen_is_told_the_files_and_the_layout_rule_and_any_other_task_is_not()
    {
        var handover = await UiHandoverAsync();
        var plain = Briefs.Task(handover, Writer("src/BordereauxList.tsx"), [], null, null, null).Text;
        Assert.Contains("## UI contract for the screens you own", plain);
        Assert.Contains("`src/BordereauxList.tsx`, component `BordereauxList`", plain);
        Assert.Contains("`ui-contract/templates/list-detail.json`", plain);
        Assert.Contains("`ui-contract/specs/bordereaux.json`", plain);
        Assert.Contains("the template has no `layout`", plain);
        Assert.Contains("do not add a theme, router or other wrapper", plain);

        var other = Briefs.Task(handover, Plans.Task("T-004"), [], null, null, null).Text;
        Assert.DoesNotContain("UI contract", other);
        Assert.Equal(other, Briefs.Task(handover.WithUi(FactoryCore.ToList<UiScreen>([])), Plans.Task("T-004"), [], null, null, null).Text);
    }

    [Fact]
    public async Task An_earlier_page_writer_is_told_a_later_task_delivers_the_placements_and_the_last_writer_is_not()
    {
        var handover = await UiHandoverAsync();
        var first = Writer("src/BordereauxList.tsx");
        var last = new PlannedTask(TaskId.NewTaskId("T-last"), "t", "i", first.Elements, first.Writes, first.TestWrites, FactoryCore.ToList([first.Id]), first.Covers, first.Verify, first.Unit);
        var plan = new[] { first, last };

        var early = Briefs.Task(handover, first, [], null, null, null, planTasks: plan).Text;
        var late = Briefs.Task(handover, last, [], null, null, null, planTasks: plan).Text;

        Assert.Contains("You need not deliver every placement", early);
        Assert.Contains("## UI contract for the screens you own", late);
        Assert.DoesNotContain("You need not deliver every placement", late);
    }

    [Fact]
    public async Task A_template_with_a_layout_tells_the_owner_to_use_that_module()
    {
        var handover = await UiHandoverAsync(t => t.Replace("\"slots\"", "\"layout\": { \"import\": \"@your-org/ui\", \"export\": \"ListDetailLayout\" },\n  \"slots\""));
        var brief = Briefs.Task(handover, Writer("src/BordereauxList.tsx"), [], null, null, null).Text;
        Assert.Contains("imports `@your-org/ui` and uses its export `ListDetailLayout`", brief);
        Assert.DoesNotContain("no `layout`", brief);
    }
}
