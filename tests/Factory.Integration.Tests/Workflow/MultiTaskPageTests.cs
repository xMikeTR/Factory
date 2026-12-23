using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.Integration.Tests.Verify;
using Microsoft.Extensions.AI;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Workflow;

using Core = Factory.Core.Core;

/// Several tasks build one page, all linked to the page's element, through the whole run (plan, dispatch, task checks, integration) with a
/// scripted model per task and no Docker. The placement gate holds a task to the page's placements only when it writes the page and no later
/// page writer builds on it: a task that writes data or components cannot deliver them.
public sealed class MultiTaskPageTests
{
    private const string Page = "src/Orders/Page.tsx";
    private static readonly string[] Ids = ["hdr", "export", "premium", "filters", "table", "detail"];
    /// The fixture app's page, which carries every placement of the spec with the components it names; `without` drops one placement's line.
    private static string FullPage(bool withExport = true)
    {
        var page = File.ReadAllText(Path.Combine(UiPreviewFixture.FixtureRoot, "app", "src", "BordereauxList.tsx"));
        const string export = "\n          actions={<Button data-ui-id=\"export\" label=\"Export\" variant=\"secondary\" icon={<DownloadIcon />} onClick={exportBordereaux} />} />";
        Assert.Contains(export, page);
        return withExport ? page : page.Replace(export, " />");
    }
    private static string PageWith(IEnumerable<string> ids) => "export const P = () => <>" + string.Concat(ids.Select(i => $"<Slot data-ui-id=\"{i}\" />")) + "</>;\n";

    private sealed class ApprovingHuman : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(new MergeApprovalResponse(request.RunId, true, "test-approver"));
    }

    /// Answers each task from its own script (found by the "# Task T-n" its brief opens with) and anything else, the planner, from the default one.
    private sealed class PerTaskChatClient(ScriptedChatClient planner, Dictionary<string, ScriptedChatClient> tasks) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            var text = string.Join("\n", list.Select(m => m.Text));
            var own = System.Text.RegularExpressions.Regex.Match(text, @"# Task (T-\d+):");
            return (own.Success && tasks.TryGetValue(own.Groups[1].Value, out var c) ? c : planner).GetResponseAsync(list, options, ct);
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var u in (await GetResponseAsync(messages, options, ct)).ToChatResponseUpdates()) yield return u;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed record Spec(string Id, string[] Writes, string[] DependsOn, string File, string Content, string Marker);

    /// One task's turns: approach, a test author that declares done (the check is already red), an implementer that writes its file.
    private static ScriptedChatClient Turns(Spec t) => new(
        Say("Approach: " + t.Id), Call("declare_done", new { summary = "the check is already red" }), Say("done"),
        Call("write_file", new { path = t.File, content = t.Content }),
        Call("declare_done", new { summary = "added" }), Say("done"));

    private static string PlanOf(Handover h, params Spec[] tasks) => JsonSerializer.Serialize(new
    {
        handover = new { id = h.Id, digest = h.Digest },
        tasks = tasks.Select(t => new
        {
            id = t.Id, title = "Build " + t.Id, instructions = "Build " + t.File,
            elements = new[] { UiWorkflowSetup.PageElement }, writes = t.Writes, testWrites = new[] { "tests/Fares.Data.Tests/**" },
            dependsOn = t.DependsOn, covers = Array.Empty<string>(),
            verify = new[] { new { name = "built " + t.Id, kind = "invariant", run = $"sh tests/Fares.Data.Tests/built.sh {t.File} {t.Marker}", timeoutSeconds = 30 } },
        }),
    });

    private static async Task<(TeamHarness H, RunFinished? Result, ScriptedChatClient Planner)> RunAsync(Func<Handover, Spec[]> tasks, Func<Handover, Spec[]>? firstPlan = null)
    {
        var planner = new ScriptedChatClient();
        var perTask = new Dictionary<string, ScriptedChatClient>();
        var model = new PerTaskChatClient(planner, perTask);
        var s = await UiWorkflowSetup.CreateAsync(model, UiHandoverDir.Create(spec: t => t.Replace("src/BordereauxList.tsx", Page)),
            extraAreas: ["src/data/**", "src/components/**", "src/Orders/**"],
            seed: repo =>
            {
                File.Delete(Path.Combine(repo, "src", "BordereauxList.tsx")); // the page does not exist yet: no placement is in the repo
                File.WriteAllText(Path.Combine(repo, "tests", "Fares.Data.Tests", "built.sh"), "grep -q \"$2\" \"$1\"\n");
            });
        var specs = tasks(s.Handover);
        foreach (var t in specs) perTask[t.Id] = Turns(t);
        var plan = PlanOf(s.Handover, specs);
        var check = Core.ValidatePlan(s.Handover, plan, []);
        if (check.Errors.Length > 0) throw new InvalidOperationException(string.Join(" | ", check.Errors));
        // A first plan the planner gets wrong: the validator's error comes back through submit_plan and the next submit is the good plan.
        if (firstPlan is not null) planner.Enqueue(SubmitPlan(PlanOf(s.Handover, firstPlan(s.Handover))));
        planner.Enqueue(SubmitPlan(plan), Say("submitted"));
        var result = await WorkflowHost.RunAsync(S2Workflow.Build(s.Harness.Services), new StartRun(TeamHarness.RunId, s.HandoverJson), new ApprovingHuman(), default);
        return (s.Harness, result, planner);
    }

    private static readonly Spec Data = new("T-001", ["src/data/**"], [], "src/data/orders.ts", "export const orders = [];\n", "orders");
    private static readonly Spec Components = new("T-002", ["src/components/**"], [], "src/components/Grid.tsx", "export const Grid = () => null;\n", "Grid");
    private static Spec PageTask(string content) => new("T-003", [Page], ["T-001", "T-002"], Page, content, "DetailPanel");

    [Fact]
    public async Task Tasks_that_build_data_and_components_for_a_page_pass_and_the_page_writer_delivers_the_placements()
    {
        var (h, result, _) = await RunAsync(_ => [Data, Components, PageTask(FullPage())]);

        Assert.True(result?.Status == "ready_for_review", result?.Status + ": " + result?.Detail);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Stage == "ui" && e.Outcome == "parked");
    }

    [Fact]
    public async Task A_page_writer_that_leaves_out_a_placement_is_the_only_task_blocked_for_it()
    {
        var (h, result, _) = await RunAsync(_ => [Data, Components, PageTask(FullPage(withExport: false))]);

        Assert.NotEqual("ready_for_review", result?.Status);
        var parked = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "ui" && e.Outcome == "parked");
        Assert.Equal("T-003", parked.TaskId);
        Assert.Contains("export", parked.Payload!);
        Assert.Contains(h.Rows(LedgerKinds.NeedsDecision), e => e.TaskId == "T-003" && e.Payload!.Contains("not there yet"));
        Assert.DoesNotContain(h.Rows(LedgerKinds.NeedsDecision), e => e.TaskId is "T-001" or "T-002");
    }

    [Fact]
    public async Task When_two_tasks_write_the_page_in_turn_only_the_last_answers_for_the_placements()
    {
        var first = new Spec("T-001", [Page], [], Page, PageWith(Ids.Take(2)), "Slot");
        var last = new Spec("T-002", [Page], ["T-001"], Page, FullPage(), "DetailPanel");

        var (h, result, _) = await RunAsync(_ => [first, last]);

        Assert.True(result?.Status == "ready_for_review", result?.Status + ": " + result?.Detail);
        Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), e => e.Stage == "ui" && e.Outcome == "parked");
    }

    [Fact]
    public async Task A_first_plan_that_nobody_writes_the_page_in_is_sent_back_and_the_run_goes_on_with_the_good_one()
    {
        var (h, result, planner) = await RunAsync(_ => [Data, Components, PageTask(FullPage())], firstPlan: _ => [Data, Components]);

        Assert.True(result?.Status == "ready_for_review", result?.Status + ": " + result?.Detail);
        var errors = string.Join("\n", planner.Requests.SelectMany(r => r).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(c => c.Result?.ToString()));
        Assert.Contains(Page, errors);
        Assert.Contains("writes", errors);
        Assert.Contains(h.Rows(LedgerKinds.Plan), e => e.Outcome == "accepted");
    }
}
