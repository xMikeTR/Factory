using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.Integration.Tests.Workflow;
using Factory.S2;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Verify;

/// E2: integration verify runs the generated property tests in the same `dotnet test` call as the API tests, and each result becomes a
/// `property_check` row that projects to designc's element check (`proof: code`), with no dotnet or Docker.
public sealed class PropertyCheckTests
{
    private const string Element = ApiScenarioFixtures.Serving;

    private sealed class Approver : IHumanChannel
    {
        public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(new MergeApprovalResponse(request.RunId, true, "t"));
    }

    private static async Task<(TeamHarness H, FakeApiSandbox Box, RunFinished? Result)> RunAsync(FakeApiSandbox.Mode mode)
    {
        var probe = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), shapeHandover: ApiScenarioFixtures.ShapeWithProperty);
        var plan = S2WorkflowTests.PlanFor(probe.Handover);
        probe.Dispose();
        var model = new ScriptedChatClient();
        model.Enqueue(
            SubmitPlan(plan), Say("submitted"), Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "test already on main" }), Say("done"),
            Call("write_file", new { path = "src/Fares.Data/BookingStatus.cs", content = "public enum BookingStatus { Draft }\n" }),
            Call("declare_done", new { summary = "added BookingStatus" }), Say("done"));
        FakeApiSandbox? box = null;
        var h = await TeamHarness.CreateAsync(model, new Limits(8, 3), codegen: new FakeCodeGenerator(), shapeHandover: ApiScenarioFixtures.ShapeWithProperty,
            wrapSandboxes: inner => box = new FakeApiSandbox(inner) { Answer = mode },
            seedRepo: repo =>
            {
                Directory.CreateDirectory(Path.Combine(repo, "tests", "Orders.Tests"));
                File.WriteAllText(Path.Combine(repo, "tests", "Orders.Tests", "Orders.Tests.csproj"),
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Include=\"../../generated/contracts/api-tests/**/*.cs\" /><Compile Include=\"../../generated/contracts/properties/**/*.cs\" /></ItemGroup></Project>\n");
            });
        var result = await WorkflowHost.RunAsync(S2Workflow.Build(h.Services), new StartRun(TeamHarness.RunId, h.WriteHandoverJson()), new Approver(), default);
        return (h, box!, result);
    }

    private static List<JsonElement> Checks(TeamHarness h) =>
        RegistryLedgerProjector.Project(h.Ledger.Events.ToList(), new HandoverRef("20261007-c4d072ba", [], "W-ui"), new(5, 3))
            .Where(e => e.Stream == "checks.jsonl" && e.Line.Contains("\"property\"")).Select(e => JsonDocument.Parse(e.Line).RootElement.Clone()).ToList();

    [Fact]
    public async Task An_idempotent_pass_is_one_property_check_row_and_one_designc_element_check_with_the_commit()
    {
        var (h, box, result) = await RunAsync(FakeApiSandbox.Mode.Right);
        using var keep = h;
        Assert.Equal("ready_for_review", result?.Status);
        // One dotnet test call, filtered to both folders.
        var command = Assert.Single(box.Commands);
        Assert.Contains("FullyQualifiedName~Contracts.ApiScenarios|FullyQualifiedName~Contracts.Properties", command);

        var row = Assert.Single(h.Rows(LedgerKinds.PropertyCheck));
        Assert.Equal(("passed", Element), (row.Outcome, row.Element));
        Assert.Empty(h.Rows(LedgerKinds.PropertyFailed));

        var check = Assert.Single(Checks(h));
        Assert.Equal("check", check.GetProperty("kind").GetString());
        Assert.Equal(Element, check.GetProperty("element").GetString());
        Assert.Equal("idempotent", check.GetProperty("property").GetString());
        Assert.Equal("code", check.GetProperty("proof").GetString());
        Assert.Equal("pass", check.GetProperty("outcome").GetString());
        Assert.Equal("pipeline", check.GetProperty("source").GetString());
        Assert.Matches("^[0-9a-f]{40}$", check.GetProperty("commit").GetString()!);
        Assert.Equal(command, check.GetProperty("check").GetString());
        Assert.Equal("idempotent: tagOrders of Fares Platform/Bookings DB", check.GetProperty("payload").GetProperty("test").GetString());
        Assert.False(check.TryGetProperty("decision", out _));
    }

    [Fact]
    public async Task A_non_idempotent_answer_fails_the_run_blames_the_tasks_and_projects_a_fail_with_evidence()
    {
        var (h, _, result) = await RunAsync(FakeApiSandbox.Mode.NonIdempotent);
        using var keep = h;
        Assert.Equal("integration_failed", result?.Status);
        Assert.Contains(FakeApiSandbox.NonIdempotentMessage, result!.Detail);

        var failed = Assert.Single(h.Rows(LedgerKinds.PropertyFailed));
        Assert.NotNull(failed.TaskId);
        Assert.Equal("failed", Assert.Single(h.Rows(LedgerKinds.PropertyCheck)).Outcome);

        var check = Assert.Single(Checks(h));
        Assert.Equal("fail", check.GetProperty("outcome").GetString());
        Assert.Equal(1, check.GetProperty("exit_code").GetInt32());

        var repair = await Repair.FromFailedRunAsync(h.Services, TeamHarness.RunId, default);
        Assert.Contains("Property idempotent of " + Element + " failed on integration", repair!.Feedback[failed.TaskId!]);
        Assert.Contains(FakeApiSandbox.NonIdempotentMessage, repair.Feedback[failed.TaskId!]);
    }

    [Fact]
    public async Task A_test_project_that_does_not_compile_the_properties_folder_could_not_run_and_projects_no_check()
    {
        var (h, _, result) = await RunAsync(FakeApiSandbox.Mode.PropertyNotCompiled);
        using var keep = h;
        Assert.Equal("integration_unrunnable", result?.Status);
        Assert.Contains("generated/contracts/properties", result!.Detail);
        var row = Assert.Single(h.Rows(LedgerKinds.PropertyCheck));
        Assert.Equal("could_not_run", row.Outcome);
        Assert.Empty(Checks(h));
    }

    /// Slice 3a: a retry or timeout result carries its arrow (`rel`) and what it does not prove, and projects to the same element check with `rel`.
    [Fact]
    public void An_arrow_property_check_projects_with_its_rel_and_a_could_not_run_writes_nothing()
    {
        var row = (string outcome) => new LedgerEvent("20261007-c4d072ba", "S2", "integration_verify", LedgerKinds.PropertyCheck, Element: Element, Outcome: outcome,
            Payload: JsonSerializer.Serialize(new
            {
                property = "retry", operation = "tagOrders", rel = new { from = Element, to = "Fares Platform/Rates" }, note = "counts attempts only; backoff shape and jitter are not checked",
                test = "retry: tagOrders of X -> Y", command = "dotnet test", commit = new string('a', 40), exitCode = outcome == "passed" ? 0 : 1, reason = "x",
            }));
        var events = RegistryLedgerProjector.Project([row("passed"), row("could_not_run")], new HandoverRef("20261007-c4d072ba", [], "W-ui"), new(5, 3))
            .Where(e => e.Stream == "checks.jsonl").Select(e => JsonDocument.Parse(e.Line).RootElement.Clone()).ToList();
        var check = Assert.Single(events);
        Assert.Equal("retry", check.GetProperty("property").GetString());
        Assert.Equal("code", check.GetProperty("proof").GetString());
        Assert.Equal(Element, check.GetProperty("rel").GetProperty("from").GetString());
        Assert.Equal("Fares Platform/Rates", check.GetProperty("rel").GetProperty("to").GetString());
        Assert.Contains("backoff shape and jitter are not checked", check.GetProperty("payload").GetProperty("note").GetString());
    }
}
