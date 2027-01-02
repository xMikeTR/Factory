using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Teams;
using Microsoft.Extensions.AI;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

using Core = Factory.Core.Core;

/// A fault the page task finds in a popup file an earlier task wrote goes back to that task (scripted model, local git, no browser).
public sealed class OwnerFixTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string PopupFile = "src/Fares.Portal/components/dialogs/TagDialog.tsx";
    private const string PageFile = "src/Fares.Portal/OrdersGrid.tsx";
    private const string PageSpec = """{"screen":"orders","component":"OrdersGrid","slots":{"main":[{"id":"hdr","component":"PageHeader"}]}}""";
    private const string PopupSpec = """{"screen":"tag-delete","component":"DeleteTagConfirm","slots":{"main":[{"id":"confirm","component":"Button"}]}}""";
    private const string Header = """{"name":"PageHeader","import":"@acme/ui"}""";
    private const string Button = """{"name":"Button","import":"@acme/ui"}""";

    private const string Backdrop = "import { PageHeader } from \"@acme/ui\";\nexport const TagDialog = () => <div style={{ position: \"fixed\" }}><PageHeader data-ui-id=\"hdr\" /></div>;\n";
    private const string Fixed = "import { PageHeader } from \"@acme/ui\";\nexport const TagDialog = () => <PageHeader data-ui-id=\"hdr\" />;\n";
    private const string Page = "import { Button } from \"@acme/ui\";\nimport { TagDialog } from \"./components/dialogs/TagDialog\";\nexport const OrdersGrid = () => <><TagDialog /><Button data-ui-id=\"confirm\" /></>;\n";

    private static UiText T(string x) => new("x.json", "00", x);

    private static UiScreen Screen(string name, string component, string file, string spec, string[] overlays, params string[] manifests) =>
        new(name, component, file, T(spec), T(""), Core.ToList(manifests.Select(T)), Core.ToList<Tuple<string, string>>([]), Microsoft.FSharp.Core.FSharpOption<string>.None,
            Core.ToList<UiHoldoutCase>([]), Core.ToList<string>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Core.ToList<UiPath>([]), Core.ToList(overlays), Core.ToList<UiText>([]), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<UiMachineInfo>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiLayoutPlan>.None);

    private static PlannedTask Task(string id, string write, string[] after, string verifyFile) =>
        new(TaskId.NewTaskId(id), "title " + id, "instructions", Core.ToList([ElementId.NewElementId("Fares Platform/Bookings DB")]), Core.ToList([Plans.Pattern(write)]),
            Core.ToList([Plans.Pattern("src/Fares.Portal/tests/**")]), Core.ToList(after.Select(TaskId.NewTaskId)), Core.ToList<DecisionId>([]),
            Core.ToList([Plans.Auto("file exists", $"sh src/Fares.Portal/tests/exists.sh {verifyFile}")]), Microsoft.FSharp.Core.FSharpOption<string>.None);

    private static Task<TeamHarness> HarnessAsync(ScriptedChatClient model) =>
        TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: repo => { foreach (var d in new[] { "", "popup", "page" }) { Directory.CreateDirectory(Path.Combine(repo, "src", "Fares.Portal", "tests", d)); File.WriteAllText(Path.Combine(repo, "src", "Fares.Portal", "tests", d, "exists.sh"), "test -f \"$1\"\n"); } }, shapeHandover: b => b.WithUi(Core.ToList(new[]
        {
            Screen("orders", "OrdersGrid", PageFile, PageSpec, ["tag-delete"], Header, Button),
            Screen("tag-delete", "DeleteTagConfirm", "", PopupSpec, [], Button),
        })));

    [Fact]
    public async Task A_popup_fault_found_while_checking_the_page_goes_back_to_the_task_that_wrote_it_and_the_page_task_loses_no_attempt()
    {
        var popup = Task("T-002", "src/Fares.Portal/components/**", [], PopupFile);
        var page = Task("T-004", "src/Fares.Portal/OrdersGrid*", ["T-002"], PageFile);
        var model = new ScriptedChatClient(
            // T-002: plan, test author, implementer (the popup with the hand-written backdrop passes its own checks)
            Say("Approach: popup"), Call("declare_done", new { summary = "red" }), Say("done"),
            Call("write_file", new { path = PopupFile, content = Backdrop }), Call("declare_done", new { summary = "popup" }), Say("done"),
            // T-004: plan, test author, implementer writes the page; its static check finds the backdrop in a file it may not write
            Say("Approach: page"), Call("declare_done", new { summary = "red" }), Say("done"),
            Call("write_file", new { path = PageFile, content = Page }), Call("declare_done", new { summary = "page" }), Say("done"),
            // T-002 reopened: the implementer fixes its popup
            Call("write_file", new { path = PopupFile, content = Fixed }), Call("declare_done", new { summary = "fixed" }), Say("done"));
        using var h = await HarnessAsync(model);
        var team = new Team(TeamId.NewTeamId("team-1"), Core.ToList([popup, page]), Core.ToList([Plans.Pattern("src/**")]), popup.Elements);

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(team, NoAnswers, default);

        Assert.True(result.Status == TeamStatus.Passed, result.Status + ": " + result.Failure + result.Blocked?.Question);
        var reopened = Assert.Single(h.Rows(LedgerKinds.TaskReopened));
        Assert.Equal("T-002", reopened.TaskId);
        var payload = JsonDocument.Parse(reopened.Payload!).RootElement;
        Assert.Equal(PopupFile, payload.GetProperty("file").GetString());
        Assert.Equal("inline-style", payload.GetProperty("rule").GetString());
        Assert.Equal("T-004", payload.GetProperty("page").GetString());
        Assert.Contains(PopupFile, payload.GetProperty("feedback").GetString());

        // the owner is Passed again and the page task never failed a verify for the fault
        string Last(string task) => h.Rows(LedgerKinds.TaskEvent).Last(e => e.TaskId == task).Outcome!;
        Assert.Equal("Passed", Last("T-002"));
        Assert.Equal("Passed", Last("T-004"));
        var pageVerifies = h.Rows(LedgerKinds.TaskEvent).Where(e => e.TaskId == "T-004" && e.Payload!.Contains("\"verify_completed\"")).ToList();
        Assert.Single(pageVerifies); // the fault was not the page task's: it spent no verify attempt on it, and its one verify is the green one
        Assert.DoesNotContain("\"exitCode\":1", pageVerifies[0].Payload!.Split("stashedImpl")[0]);
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.Equal(Fixed, await File.ReadAllTextAsync(Path.Combine(integration, PopupFile)));
        Assert.Equal(Page, await File.ReadAllTextAsync(Path.Combine(integration, PageFile)));
        Assert.Equal(0, model.Remaining);

        // explain says it in words, and the ledger replays (an old ledger has no such row and the same events)
        var line = Assert.Single(RunExplainer.Explain(h.Ledger.Events.ToList()).Timeline.Select(t => t.Text), l => l.Contains("sent back"));
        Assert.Contains(PopupFile, line);
        Assert.Contains("inline-style", line);
    }

    private static IEnumerable<ChatResponse> PopupTurns(string content) =>
        [Say("Approach: popup"), Call("declare_done", new { summary = "red" }), Say("done"),
         Call("write_file", new { path = PopupFile, content }), Call("declare_done", new { summary = "popup" }), Say("done")];
    private static IEnumerable<ChatResponse> PageTurns() =>
        [Say("Approach: page"), Call("declare_done", new { summary = "red" }), Say("done"),
         Call("write_file", new { path = PageFile, content = Page }), Call("declare_done", new { summary = "page" }), Say("done")];
    private static IEnumerable<ChatResponse> FixTurn(string content) =>
        [Call("write_file", new { path = PopupFile, content }), Call("declare_done", new { summary = "fixed" }), Say("done")];

    /// The run's plan and handover on disk, as a resumed run finds them, and the dispatch the plan gives (disjoint writes: one team each).
    private static (Team Popup, Team Page) StoreRun(TeamHarness h)
    {
        Directory.CreateDirectory(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId));
        File.WriteAllText(h.Services.Settings.Workspace.HandoverCopyPath(TeamHarness.RunId), Core.HandoverJson(h.Handover));
        object Task(string id, string write, string[] after, string file) => new
        {
            id, title = "Build " + id, instructions = "Build " + file, elements = id == "T-002" ? new[] { "Fares Platform/Fares Portal", "Fares Platform/Bookings DB" } : new[] { "Fares Platform/Fares Portal" }, writes = new[] { write },
            testWrites = new[] { $"src/Fares.Portal/tests/{(id == "T-002" ? "popup" : "page")}/**" }, dependsOn = after, covers = id == "T-002" ? new[] { "D-0001" } : Array.Empty<string>(),
            verify = new[] { new { name = "built " + id, kind = "invariant", run = $"sh src/Fares.Portal/tests/{(id == "T-002" ? "popup" : "page")}/exists.sh {file}", timeoutSeconds = 30 } },
        };
        var plan = JsonSerializer.Serialize(new
        {
            handover = new { id = h.Handover.Id, digest = h.Handover.Digest },
            tasks = new[] { Task("T-002", "src/Fares.Portal/components/**", [], PopupFile), Task("T-004", "src/Fares.Portal/OrdersGrid*", ["T-002"], PageFile) },
        });
        File.WriteAllText(h.Services.Settings.Workspace.PlanPath(TeamHarness.RunId), plan);
        var teams = RunFiles.Dispatch(h.Services.Settings, TeamHarness.RunId).Waves.SelectMany(w => w.Teams).ToList();
        Assert.Equal(2, teams.Count);
        return (teams.Single(t => t.Tasks.Any(x => x.Id.Value == "T-002")), teams.Single(t => t.Tasks.Any(x => x.Id.Value == "T-004")));
    }

    [Fact]
    public async Task An_owner_in_an_earlier_team_that_is_already_merged_is_reopened_and_its_fix_reaches_the_page_task_and_the_integration_branch()
    {
        var model = new ScriptedChatClient(PopupTurns(Backdrop).Concat(PageTurns()).Concat(FixTurn(Fixed)).ToArray());
        using var h = await HarnessAsync(model);
        var (popupTeam, pageTeam) = StoreRun(h);
        var runner = new TeamRunner(h.Services, h.Handover, TeamHarness.RunId);

        var first = await runner.RunAsync(popupTeam, NoAnswers, default);
        Assert.Equal(TeamStatus.Passed, first.Status);
        var integration = h.Services.Git.IntegrationPath(TeamHarness.RunId);
        Assert.Equal(Backdrop, await File.ReadAllTextAsync(Path.Combine(integration, PopupFile))); // T-002 passed and merged with the backdrop

        var second = await runner.RunAsync(pageTeam, NoAnswers, default);

        Assert.True(second.Status == TeamStatus.Passed, second.Status + ": " + second.Failure + second.Blocked?.Question);
        Assert.Single(h.Rows(LedgerKinds.TaskReopened), e => e.TaskId == "T-002" && e.TeamId == popupTeam.Id.Value);
        Assert.Equal("Passed", h.Rows(LedgerKinds.TaskEvent).Last(e => e.TaskId == "T-002").Outcome);
        Assert.Equal(Fixed, await File.ReadAllTextAsync(Path.Combine(integration, PopupFile)));
        Assert.Equal(Page, await File.ReadAllTextAsync(Path.Combine(integration, PageFile)));
        Assert.Single(h.Rows(LedgerKinds.TaskEvent), e => e.TaskId == "T-004" && e.Payload!.Contains("\"verify_requested\""));
        Assert.Equal(0, model.Remaining);
    }

    [Fact]
    public async Task A_run_killed_after_the_owner_was_reopened_continues_the_owner_without_a_second_reopening()
    {
        var model = new ScriptedChatClient(PopupTurns(Backdrop).Concat(PageTurns()).Concat(FixTurn(Fixed)).ToArray());
        using var h = await HarnessAsync(model);
        var (popupTeam, pageTeam) = StoreRun(h);
        var runner = new TeamRunner(h.Services, h.Handover, TeamHarness.RunId);
        await runner.RunAsync(popupTeam, NoAnswers, default);

        // the previous process wrote the reason row and the event, then died
        var limits = h.Services.Settings.Tasks.TaskLimits;
        var payloads = h.Rows(LedgerKinds.TaskEvent).Where(e => e.TaskId == "T-002").Select(e => e.Payload!).ToList();
        var ev = TaskEvent.NewReopened("fix the popup: inline-style in " + PopupFile);
        var next = Core.Transition(limits, Core.Replay(limits, payloads), ev);
        await h.Ledger.AppendAsync(new LedgerEvent(TeamHarness.RunId, "S2", "owner_fix", LedgerKinds.TaskReopened, TeamId: popupTeam.Id.Value, TaskId: "T-002", Outcome: "reopened",
            Payload: JsonSerializer.Serialize(new { owner = "T-002", page = "T-004", file = PopupFile, rule = "inline-style", feedback = "x" })), default);
        await h.Ledger.AppendAsync(new LedgerEvent(TeamHarness.RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-002", TeamId: popupTeam.Id.Value,
            Outcome: next.GetType().Name, Payload: Core.EncodeEvent(ev)), default);

        var result = await runner.RunAsync(pageTeam, NoAnswers, default);

        Assert.True(result.Status == TeamStatus.Passed, result.Status + ": " + result.Failure + result.Blocked?.Question);
        Assert.Single(h.Rows(LedgerKinds.TaskReopened)); // the one the dead process wrote, no second one
        Assert.Equal("Passed", h.Rows(LedgerKinds.TaskEvent).Last(e => e.TaskId == "T-002").Outcome);
        Assert.Equal(Fixed, await File.ReadAllTextAsync(Path.Combine(h.Services.Git.IntegrationPath(TeamHarness.RunId), PopupFile)));
    }

    [Fact]
    public async Task An_owner_that_was_sent_back_once_and_still_breaks_the_rule_parks_the_page_task_with_a_question_naming_file_owner_and_rule()
    {
        var model = new ScriptedChatClient(PopupTurns(Backdrop).Concat(PageTurns()).Concat(FixTurn(Backdrop)).ToArray());
        using var h = await HarnessAsync(model);
        var (popupTeam, pageTeam) = StoreRun(h);
        var runner = new TeamRunner(h.Services, h.Handover, TeamHarness.RunId);
        await runner.RunAsync(popupTeam, NoAnswers, default);

        var result = await runner.RunAsync(pageTeam, NoAnswers, default);

        Assert.Equal(TeamStatus.Blocked, result.Status);
        Assert.Single(h.Rows(LedgerKinds.TaskReopened)); // once, and no more
        var question = result.Blocked!.Question;
        Assert.Contains(PopupFile, question);
        Assert.Contains("T-002", question);
        Assert.Contains("inline-style", question);
    }

    [Fact]
    public async Task A_fault_in_a_file_whose_owner_never_passed_keeps_the_old_failure_with_a_message_that_says_why()
    {
        // The popup file is on the base branch but its task never ran: there is no owner that passed to send it back to.
        var model = new ScriptedChatClient(PageTurns().Concat([Say("cannot fix"), Say("cannot fix"), Say("cannot fix")]).ToArray());
        using var h = await HarnessAsync(model);
        var (_, pageTeam) = StoreRun(h);
        Directory.CreateDirectory(Path.Combine(h.Services.Git.IntegrationPath(TeamHarness.RunId), "src/Fares.Portal/components/dialogs"));
        var inIntegration = Path.Combine(h.Services.Git.IntegrationPath(TeamHarness.RunId), PopupFile);
        await File.WriteAllTextAsync(inIntegration, Backdrop);
        await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "add", "-A");
        await h.GitIn(h.Services.Git.IntegrationPath(TeamHarness.RunId), "commit", "-q", "-m", "popup file already on base");

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(pageTeam, NoAnswers, default);

        Assert.Empty(h.Rows(LedgerKinds.TaskReopened));
        Assert.Contains(h.Rows(LedgerKinds.TaskEvent), e => e.TaskId == "T-004" && e.Payload!.Contains(PopupFile) && e.Payload.Contains("T-002, which writes"));
        Assert.NotEqual(TeamStatus.Passed, result.Status);
    }

    /// The page team's own branch also changed the popup file (a write outside its scope), so the owner's fix cannot merge into it.
    private static async Task<string> ClashInPageTeamAsync(TeamHarness h, Team pageTeam)
    {
        var wt = await h.Services.Git.EnsureTeamAsync(TeamHarness.RunId, pageTeam.Id.Value, default);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, PopupFile))!);
        await File.WriteAllTextAsync(Path.Combine(wt, PopupFile), Backdrop.Replace("fixed", "absolute"));
        await h.GitIn(wt, "add", PopupFile);
        await h.GitIn(wt, "commit", "-q", "-m", "local change to the popup file");
        return wt;
    }

    [Fact]
    public async Task An_owner_fix_that_conflicts_with_the_page_teams_branch_parks_the_team_keeps_the_page_work_and_the_person_resolves_it_by_the_message()
    {
        var model = new ScriptedChatClient(PopupTurns(Backdrop).Concat(PageTurns()).Concat(FixTurn(Fixed)).ToArray());
        using var h = await HarnessAsync(model);
        var (popupTeam, pageTeam) = StoreRun(h);
        var runner = new TeamRunner(h.Services, h.Handover, TeamHarness.RunId);
        await runner.RunAsync(popupTeam, NoAnswers, default);
        var pageWt = await ClashInPageTeamAsync(h, pageTeam);

        // the team runner throws it (the wave turns it into the park, see MergeConflictWaveTests)
        var clash = (await Assert.ThrowsAsync<MergeConflictException>(() => runner.RunAsync(pageTeam, NoAnswers, default))).Conflict;

        Assert.Contains(PopupFile, clash.Files);
        Assert.Equal(pageWt, clash.Worktree);
        Assert.Equal(GitWorkspace.TeamBranch(TeamHarness.RunId, popupTeam.Id.Value), clash.Branch);
        // no merge state left, and the page task's own uncommitted work is back
        var gitDir = (await h.GitIn(pageWt, "rev-parse", "--absolute-git-dir")).Output.Trim();
        Assert.False(File.Exists(Path.Combine(gitDir, "MERGE_HEAD")));
        Assert.Equal("", (await h.GitIn(pageWt, "diff", "--name-only", "--diff-filter=U")).Output.Trim());
        Assert.Equal(Page, await File.ReadAllTextAsync(Path.Combine(pageWt, PageFile)));
        var calls = model.Remaining;

        // not resolved: the same park again, nothing is asked of the model
        var again = (await Assert.ThrowsAsync<MergeConflictException>(() => runner.RunAsync(pageTeam, NoAnswers, default))).Conflict;
        Assert.Equal((clash.Branch, clash.Into, clash.Worktree), (again.Branch, again.Into, again.Worktree));
        Assert.Equal(clash.Files, again.Files);
        Assert.Equal(calls, model.Remaining);
        Assert.Equal(Page, await File.ReadAllTextAsync(Path.Combine(pageWt, PageFile)));

        // the person does what the message says: merge the branch in that folder, keep the owner's fix, add only the file, commit
        var message = MergeConflictStop.Message([clash], "factory-s2 run --run-id x");
        Assert.Contains($"git merge --no-edit {clash.Branch}", message);
        var merge = await ProcessRunner.RunAsync("git", ["merge", "--no-edit", clash.Branch], pageWt, TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, merge.ExitCode);
        await File.WriteAllTextAsync(Path.Combine(pageWt, PopupFile), Fixed);
        await h.GitIn(pageWt, "add", PopupFile);
        await h.GitIn(pageWt, "commit", "-q", "--no-edit");

        var done = await runner.RunAsync(pageTeam, NoAnswers, default);

        Assert.True(done.Status == TeamStatus.Passed, done.Status + ": " + done.Failure + done.Blocked?.Question);
        Assert.Equal(0, model.Remaining);                                            // the owner was not asked a second time
        Assert.Single(h.Rows(LedgerKinds.TaskReopened));
        Assert.Equal(Page, await File.ReadAllTextAsync(Path.Combine(h.Services.Git.IntegrationPath(TeamHarness.RunId), PageFile)));
        Assert.Equal(Fixed, await File.ReadAllTextAsync(Path.Combine(h.Services.Git.IntegrationPath(TeamHarness.RunId), PopupFile)));
    }
}
