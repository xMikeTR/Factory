using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

using FCore = Factory.Core.Core;

/// A rehearsal of the popup layout, with no model cost (library loans: LoanList hosts RenewDialog and FineDialog). Real parts: the layout is
/// decided from a git base branch by the Factory's own service and kept in the run folder, the handover is loaded the way a step loads it,
/// the plan check runs on the real popup list, and each popup task runs through the real TeamRunner loop with a scripted agent, its verify
/// and page-code step. Direct calls: the page-task check of a popup built inside the page (a page's retry would need the popup file built by an
/// earlier task, which this one-task harness does not run). The agent is scripted and the sandbox is the harness's own; no browser runs.
public sealed class PopupLayoutRehearsalTests
{
    private const string Page = "src/loans/LoanList.tsx";
    private const string Renew = "src/loans/popups/RenewDialog.tsx";
    private const string Fine = "src/loans/popups/FineDialog.tsx";
    private const string OldRenew = "src/loans/old/RenewDialog.tsx";
    private const string PageSpec = """{"screen":"loans","component":"LoanList","slots":{"main":[{"id":"hdr","component":"PageHeader"}]}}""";
    private const string RenewSpec = """{"screen":"renew","component":"RenewDialog","slots":{"main":[{"id":"renew-ok","component":"Button"}]}}""";
    private const string FineSpec = """{"screen":"fine","component":"FineDialog","slots":{"main":[{"id":"fine-ok","component":"Button"}]}}""";
    private const string RenewGood = "import { Button } from \"@acme/ui\";\nexport const RenewDialog = () => <Button data-ui-id=\"renew-ok\" />;\n";
    private const string FineGood = "import { Button } from \"@acme/ui\";\nexport const FineDialog = () => <Button data-ui-id=\"fine-ok\" />;\n";
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();

    private static UiText T(string x) => new("x.json", "00", x);

    private static UiScreen Screen(string name, string component, string file, string spec, string[] overlays, string? planned, bool shared) =>
        new(name, component, file, T(spec), T(""),
            FCore.ToList(new[] { """{"name":"Button","import":"@acme/ui"}""", """{"name":"PageHeader","import":"@acme/ui"}""" }.Select(T)),
            FCore.ToList<Tuple<string, string>>([]), FSharpOption<string>.None, FCore.ToList<UiHoldoutCase>([]), FCore.ToList<string>([]), FSharpOption<string>.None,
            FCore.ToList<UiPath>([]), FCore.ToList(overlays), FCore.ToList<UiText>([]), FSharpOption<string>.None, FSharpOption<UiMachineInfo>.None,
            planned is null ? FSharpOption<UiLayoutPlan>.None : FSharpOption<UiLayoutPlan>.Some(new UiLayoutPlan(planned, shared, FSharpOption<string>.None, FSharpOption<string>.None)));

    private static void Seed(string repo, params (string Path, string Code)[] files)
    {
        foreach (var (p, code) in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, p))!); File.WriteAllText(Path.Combine(repo, p), code); }
    }

    /// The harness with the loans handover, its layout decided by the service from the base branch, and the handover loaded as a step loads it.
    private static async Task<(TeamHarness H, Handover Hv)> StartAsync(ScriptedChatClient model, bool sharedRenew, params (string, string)[] base_)
    {
        var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), seedRepo: r => Seed(r, base_), shapeHandover: b => b.WithCodeAreas("src/loans/**").WithUi(FCore.ToList(new[]
        {
            Screen("loans", "LoanList", Page, PageSpec, ["renew", "fine"], null, false),
            Screen("renew", "RenewDialog", "", RenewSpec, [], Renew, sharedRenew),
            Screen("fine", "FineDialog", "", FineSpec, [], Fine, false),
        })));
        var svc = h.Services;
        Directory.CreateDirectory(svc.Settings.Workspace.RunDir(TeamHarness.RunId));
        await File.WriteAllTextAsync(svc.Settings.Workspace.HandoverCopyPath(TeamHarness.RunId), FCore.HandoverJson(h.Handover));
        await UiPlacements.DecideLayoutsAsync(svc, TeamHarness.RunId, default);
        return (h, RunFiles.Handover(svc.Settings, TeamHarness.RunId));
    }

    private static PlannedTask PopupTask(string id, string file, params string[] extraWrites) =>
        new(TaskId.NewTaskId(id), "title", "instructions", FCore.ToList([ElementId.NewElementId("E-UI")]), FCore.ToList(new[] { file }.Concat(extraWrites).Select(Plans.Pattern)),
            FCore.ToList<PathPattern>([]), FCore.ToList<TaskId>([]), FCore.ToList<DecisionId>([]), FCore.ToList(new[] { Plans.Auto("popup file exists", $"test -f {file}") }), FSharpOption<string>.None);

    private static List<string> PageCodeFailures(TeamHarness h) =>
        h.Rows(LedgerKinds.TaskEvent).Where(e => e.Payload!.Contains("verify_completed") && e.Payload.Contains("ui page code") && e.Payload.Contains("\"exitCode\":1")).Select(e => e.Payload!).ToList();

    /// Runs one popup task through the real loop; the script is the agent's turns (planning, test author, then the implementer's attempts).
    private static async Task<(TeamResult Result, List<string> Failures)> RunAsync(ScriptedChatClient model, Handover hv, TeamHarness h, PlannedTask task)
    {
        var result = await new TeamRunner(h.Services, hv, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);
        return (result, PageCodeFailures(h));
    }

    private static Microsoft.Extensions.AI.ChatResponse[] Attempt(params (string Path, string Code)[] writes) =>
        [.. writes.Select(w => Call("write_file", new { path = w.Path, content = w.Code })), Call("declare_done", new { summary = "done" }), Say("done")];

    private static ScriptedChatClient Script(params Microsoft.Extensions.AI.ChatResponse[][] attempts)
    {
        var model = new ScriptedChatClient(Say("Approach: build the popup"), Call("declare_done", new { summary = "verify block already fails" }), Say("done"));
        for (var i = 0; i < attempts.Length; i++)
        {
            // a retry opens a new session for the task: its planning turn comes again before the implementer's attempt
            if (i > 0) model.Enqueue(Say("Approach: fix what the check named"));
            model.Enqueue(attempts[i]);
        }
        return model;
    }

    /// The failing page-code verify is ledgered (once or twice for one attempt), always for the one rule, and the task ends Passed afterwards.
    private static void AllNamed(List<string> failures, string rule) { Assert.NotEmpty(failures); Assert.All(failures, f => Assert.Contains(rule, f)); }

    [Fact]
    public async Task Layouts_are_decided_kept_and_hydrated_and_the_plan_check_wants_one_task_per_popup_file()
    {
        var (h, hv) = await StartAsync(new ScriptedChatClient(), false);
        using var _ = h;
        Assert.Equal([Renew, Fine], hv.Ui.Where(s => s.Layout is not null).Select(s => s.Layout!.Value.Place!.Value).ToArray());
        Assert.True(File.Exists(Path.Combine(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId), "ui-layout.json")));
        var files = await UiPlacements.PopupFilesToBuildAsync(h.Services, hv, TeamHarness.RunId, default);
        Assert.Equal([Renew, Fine], files.Select(f => f.File).ToArray());

        string Plan(params (string Id, string Write, string[] After)[] tasks) => JsonSerializer.Serialize(new
        {
            handover = new { id = hv.Id, digest = hv.Digest },
            tasks = tasks.Select(t => new
            {
                id = t.Id, title = "t", instructions = "i", elements = new[] { "E-UI" }, writes = new[] { t.Write }, testWrites = Array.Empty<string>(),
                dependsOn = t.After, covers = Array.Empty<string>(),
                verify = new[] { new { name = "exists", kind = "invariant", run = $"test -f {t.Write}", timeoutSeconds = 30 } },
            }),
        });
        PlanValidation Check(string plan) => FCore.ValidatePlan(hv, plan, h.Services.Settings.Workspace.RepoNames, new Dictionary<string, string[]>(), null!, 0, files);

        var good = Check(Plan(("T-001", Renew, []), ("T-002", Fine, []), ("T-003", Page, ["T-001", "T-002"])));
        Assert.DoesNotContain(good.Errors, e => e.Contains("popup") || e.Contains("Popup"));
        var missing = Check(Plan(("T-001", Renew, []), ("T-003", Page, ["T-001"])));
        Assert.Contains(missing.Errors, e => e.Contains(Fine) && e.Contains("no task writes it"));
    }

    [Fact]
    public async Task A_good_popup_build_passes()
    {
        var model = Script(Attempt((Renew, RenewGood)));
        var (h, hv) = await StartAsync(model, false);
        using var _ = h;
        var (result, failures) = await RunAsync(model, hv, h, PopupTask("T-001", Renew));
        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task Popup_missing_stops_the_task_and_passes_once_the_agent_builds_it()
    {
        var model = Script(Attempt((Renew, "export const Other = () => null;\n")), Attempt((Renew, RenewGood)));
        var (h, hv) = await StartAsync(model, false);
        using var _ = h;
        var (result, failures) = await RunAsync(model, hv, h, PopupTask("T-001", Renew));
        AllNamed(failures, "popup-missing");
        Assert.Equal(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task Popup_imports_page_stops_the_task_and_passes_once_fixed()
    {
        var model = Script(
            Attempt((Renew, "import { LoanList } from \"../LoanList\";\n" + RenewGood)), Attempt((Renew, RenewGood)));
        var (h, hv) = await StartAsync(model, false, (Page, "export const LoanList = () => null;\n"));
        using var _ = h;
        var (result, failures) = await RunAsync(model, hv, h, PopupTask("T-001", Renew));
        AllNamed(failures, "popup-imports-page");
        Assert.Equal(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task Popup_imports_popup_stops_the_task_and_passes_once_fixed()
    {
        var model = Script(
            Attempt((Renew, "import { FineDialog } from \"./FineDialog\";\n" + RenewGood)), Attempt((Renew, RenewGood)));
        var (h, hv) = await StartAsync(model, false, (Fine, FineGood));
        using var _ = h;
        var (result, failures) = await RunAsync(model, hv, h, PopupTask("T-001", Renew));
        AllNamed(failures, "popup-imports-popup");
        Assert.Equal(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task A_moved_popup_left_in_its_old_file_stops_the_task_and_passes_once_the_old_file_is_a_re_export()
    {
        var model = Script(Attempt((Renew, RenewGood)), Attempt((OldRenew, "export { RenewDialog } from \"../popups/RenewDialog\";\n")));
        var (h, hv) = await StartAsync(model, true, (OldRenew, RenewGood));
        using var _ = h;
        var moved = hv.Ui.Single(s => s.Screen == "renew").Layout!.Value;
        Assert.Equal((Renew, OldRenew), (moved.Place!.Value, moved.MovedFrom!.Value));
        var (result, failures) = await RunAsync(model, hv, h, PopupTask("T-001", Renew, OldRenew));
        AllNamed(failures, "popup-misplaced");
        Assert.All(failures, f => Assert.Contains(OldRenew, f));
        Assert.Equal(TeamStatus.Passed, result.Status);
    }

    [Fact]
    public async Task Popup_misplaced_in_the_page_is_found_by_the_page_tasks_check_a_direct_call()
    {
        var (h, hv) = await StartAsync(new ScriptedChatClient(), false);
        using var _ = h;
        var tree = Directory.CreateTempSubdirectory("rehearsal-tree").FullName;
        Seed(tree, (Page, "import { PageHeader, Button } from \"@acme/ui\";\nconst RenewDialog = () => <Button data-ui-id=\"renew-ok\" />;\n"
            + "export const LoanList = () => <><PageHeader data-ui-id=\"hdr\" /><RenewDialog /></>;\n"));
        var pageTask = PopupTask("T-003", Page);
        var found = UiPageStatic.TaskFindings(hv, pageTask, FCore.ToList([pageTask]), tree);
        Assert.Contains(found, f => f.Finding.Rule == "popup-misplaced" && f.Finding.File == Page);
    }
}
