using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Microsoft.FSharp.Collections;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Xunit;

namespace Factory.Integration.Tests.Registry;

public class RegistryLedgerProjectorTests
{
    private const string RunId = "run-1";
    private static readonly Limits Limits = new(5, 3);
    private static BoundDecision Decision(string id, string check) => new(DecisionId.NewDecisionId(id), "statement",
        ListModule.Empty<ElementId>(), ListModule.OfSeq([DecisionCheckModule.create("p", check, Microsoft.FSharp.Core.FSharpOption<string>.None)]));

    private static readonly HandoverRef Handover = new("20261007-c4d072ba",
        [Decision("D-0001", "p check -tc tcOptimistic"), Decision("D-0002", "p check -tc tcDedupe")]);
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_791_400_000_000);

    private static LedgerEvent At(int second, LedgerEvent e) => e with { Ts = T0.AddSeconds(second), TraceId = null };

    /// A finished run: T-001 passed, T-002 blocked on a needs-decision, one decision check per outcome.
    private static List<LedgerEvent> Run() =>
    [
        At(1, new(RunId, "S2", "plan", LedgerKinds.Plan, Outcome: "drafted")),
        At(2, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", TeamId: "team-1", Outcome: "Running")),
        At(3, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Standard", TokensIn: 100, TokensOut: 20, Payload: """{"model_id":"mid-model"}""")),
        At(4, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Frontier", TokensIn: 300, TokensOut: 40, Payload: """{"model_id":"big-model","cache_read":200,"cache_write":50}""")),
        At(5, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", TeamId: "team-1", Element: "Fares Platform/Escalation Worker", Outcome: "Passed")),
        At(6, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-002", TeamId: "team-2", Outcome: "Running")),
        At(7, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-002", TeamId: "team-2", Model: "Small", TokensIn: 50, TokensOut: 5)),
        At(8, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-002", TeamId: "team-2", Outcome: "Blocked")),
        At(9, new(RunId, "S2", "wave", LedgerKinds.NeedsDecision, TaskId: "T-002", TeamId: "team-2", Outcome: "raised",
            Payload: """{"id":"ND-0004","Question":"Dedupe on message id?","Elements":["Fares Platform/Escalation Worker"]}""")),
        At(10, new(RunId, "S2", "integration_verify", LedgerKinds.Verify, Decision: "D-0001", Outcome: "passed",
            Payload: """{"name":"D-0001 [p]","command":"p check -tc tcOptimistic","ExitCode":0,"ms":4300}""")),
        At(11, new(RunId, "S2", "integration_verify", LedgerKinds.Verify, Decision: "D-0002", Outcome: "failed",
            Payload: """{"name":"D-0002 [p]","command":"p check -tc tcDedupe","ExitCode":1,"ms":900}""")),
        At(12, new(RunId, "S2", "integration_verify", LedgerKinds.Verify, Outcome: "passed",
            Payload: """{"name":"integration tests","command":"dotnet test","ExitCode":0}""")),
        At(13, new(RunId, "S2", "quality", LedgerKinds.AsBuiltEdge, TaskId: "T-001", TeamId: "team-1", Outcome: "debt",
            Payload: """{"from":"api","to":"db"}""")),
        At(14, new(RunId, "S2", "quality", LedgerKinds.AsBuiltEdge, TaskId: "T-001", TeamId: "team-1", Outcome: "debt",
            Payload: """{"from":"api","to":"db"}""")),
        At(15, new(RunId, "S2", "quality", LedgerKinds.AsBuiltEdge, TaskId: "T-001", TeamId: "team-1", Outcome: "debt",
            Payload: """{"from":"web","to":"db"}""")),
    ];

    private static Dictionary<string, JsonElement> Row(RegistryEvent e) =>
        JsonDocument.Parse(e.Line).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    [Fact]
    public void Two_projections_of_the_same_run_are_byte_identical()
    {
        var first = RegistryLedgerProjector.Project(Run(), Handover, Limits);
        var second = RegistryLedgerProjector.Project(Run(), Handover, Limits);

        Assert.NotEmpty(first);
        Assert.Equal(first.Select(e => e.Stream + "\n" + e.Line), second.Select(e => e.Stream + "\n" + e.Line));
    }

    [Fact]
    public void A_ui_result_projects_to_a_pipeline_row_keyed_on_the_work_item_and_the_latest_per_screen_and_commit_wins()
    {
        var withItem = Handover with { WorkItem = "W-ui" };
        var sha = new string('a', 40);
        var run = Run();
        run.Add(At(50, new(RunId, "S2", "integration_verify", LedgerKinds.UiResult, Outcome: "fail", Payload: $$"""{"screen":"bordereaux","commit":"{{sha}}","outcome":"fail"}""")));
        run.Add(At(51, new(RunId, "S2", "integration_verify", LedgerKinds.UiResult, Outcome: "pass", Payload: $$"""{"screen":"bordereaux","commit":"{{sha}}","outcome":"pass"}""")));
        run.Add(At(52, new(RunId, "S2", "integration_verify", LedgerKinds.UiResult, Outcome: "pass", Payload: """{"screen":"x","outcome":"pass"}""")));

        var rows = RegistryLedgerProjector.Project(run, withItem, Limits).Where(r => Row(r)["kind"].GetString() == "ui_result").ToList();

        var row = Assert.Single(rows);
        Assert.Equal("pipeline.jsonl", row.Stream);
        Assert.Empty(DesigncSchema.Validate(row.Line));
        Assert.Equal("pass", Row(row)["outcome"].GetString());
        Assert.Equal("W-ui", Row(row)["item"].GetString());
        Assert.Equal("bordereaux", Row(row)["screen"].GetString());
        Assert.DoesNotContain(RegistryLedgerProjector.Project(run, Handover, Limits).Select(Row), r => r["kind"].GetString() == "ui_result" && r.ContainsKey("item"));
    }

    [Fact]
    public void A_payload_that_is_not_json_projects_nothing_instead_of_failing_the_run()
    {
        var run = Run();
        run.Add(At(40, new(RunId, "S2", "verify", LedgerKinds.NeedsDecision, Payload: "not json")));
        run.Add(At(41, new(RunId, "S2", "verify", LedgerKinds.Verify, Decision: "D-0009", Outcome: "passed", Payload: "{broken")));
        run.Add(At(42, new(RunId, "S2", "verify", LedgerKinds.AsBuiltEdge, Payload: "<<")));

        var rows = RegistryLedgerProjector.Project(run, Handover, Limits);

        Assert.DoesNotContain(rows, r => r.Line.Contains("D-0009"));
        Assert.Equal(RegistryLedgerProjector.Project(Run(), Handover, Limits).Count, rows.Count);
    }

    [Fact]
    public void Every_row_validates_against_the_designc_schema_is_kept_by_its_gate_and_lands_in_its_kinds_stream()
    {
        foreach (var e in RegistryLedgerProjector.Project(Run(), Handover, Limits))
        {
            Assert.Empty(DesigncSchema.Validate(e.Line));
            Assert.True(DesigncSchema.KeptByGate(e.Line), e.Line);
            Assert.Equal(DesigncSchema.StreamOf(Row(e)["kind"].GetString()!), e.Stream);
        }
    }

    /// pilot P1: the planner's tokens sat on a run-level row no task row counted, so designc showed a task as cheaper
    /// than the budget report said. The run's plan tokens are split over its tasks, the first taking the remainder.
    [Fact]
    public void The_planners_tokens_are_shared_over_the_task_rows()
    {
        var run = Run();
        run.Add(At(0, new(RunId, "S2", "plan", LedgerKinds.Plan, Outcome: "drafted", Model: "frontier", TokensIn: 1000, TokensOut: 100)));
        run.Add(At(1, new(RunId, "S2", "plan", LedgerKinds.Plan, Outcome: "drafted", Model: "frontier", TokensIn: 501, TokensOut: 50)));

        var rows = RegistryLedgerProjector.Project(run, Handover, Limits).Select(Row).Where(r => r["kind"].GetString() == "task").ToList();

        Assert.Equal(400 + 751, rows.Single(r => r["task"].GetString() == "T-001")["tokens_in"].GetInt64());
        Assert.Equal(50 + 750, rows.Single(r => r["task"].GetString() == "T-002")["tokens_in"].GetInt64());
        Assert.Equal(60 + 75, rows.Single(r => r["task"].GetString() == "T-001")["tokens_out"].GetInt64());
        Assert.Equal(5 + 75, rows.Single(r => r["task"].GetString() == "T-002")["tokens_out"].GetInt64());
    }

    /// designc's Build view shows spend by role: the task-planner turns by their stage, acting turns by the role in their payload,
    /// and the planner's shared tokens as their own entry (its turns counted once, on the first task).
    [Fact]
    public void Each_task_row_splits_its_tokens_by_role()
    {
        var run = new List<LedgerEvent>
        {
            At(0, new(RunId, "S2", "plan", LedgerKinds.Plan, Outcome: "drafted", Model: "frontier", TokensIn: 1001, TokensOut: 100)),
            At(1, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", TeamId: "team-1", Outcome: "Running")),
            At(2, new(RunId, "S2", "task_plan", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Frontier", TokensIn: 200, TokensOut: 20)),
            At(3, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Standard", TokensIn: 300, TokensOut: 30, Payload: """{"role":"s2-test-author"}""")),
            At(4, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Standard", TokensIn: 100, TokensOut: 10, Payload: """{"role":"s2-test-author"}""")),
            At(5, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", TeamId: "team-1", Outcome: "Passed")),
            At(6, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-002", TeamId: "team-2", Outcome: "Running")),
            At(7, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-002", TeamId: "team-2", Outcome: "Passed")),
        };

        var rows = RegistryLedgerProjector.Project(run, Handover, Limits).Select(Row).Where(r => r["kind"].GetString() == "task").ToList();

        Assert.Equal("""[{"role":"s2-planner","turns":1,"tokens_in":501,"tokens_out":50},{"role":"s2-task-planner","turns":1,"tokens_in":200,"tokens_out":20},{"role":"s2-test-author","turns":2,"tokens_in":400,"tokens_out":40}]""",
            rows.Single(r => r["task"].GetString() == "T-001")["by_role"].GetRawText());
        Assert.Equal("""[{"role":"s2-planner","turns":0,"tokens_in":500,"tokens_out":50}]""",
            rows.Single(r => r["task"].GetString() == "T-002")["by_role"].GetRawText());
    }

    [Fact]
    public void A_role_reports_how_many_of_its_turns_missed_a_cache_they_should_have_hit()
    {
        var run = new List<LedgerEvent>
        {
            At(1, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", TeamId: "team-1", Outcome: "Running")),
            At(2, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Standard", TokensIn: 300, TokensOut: 30, Payload: """{"role":"s2-implementer","cache_write":200}""")),
            At(3, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Standard", TokensIn: 300, TokensOut: 30, Payload: """{"role":"s2-implementer","cold":true}""")),
            At(4, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", TeamId: "team-1", Model: "Standard", TokensIn: 100, TokensOut: 10, Payload: """{"role":"s2-test-author"}""")),
        };

        var task = RegistryLedgerProjector.Project(run, Handover, Limits).Select(Row).Single(r => r["kind"].GetString() == "task");

        Assert.Equal("""[{"role":"s2-implementer","turns":2,"tokens_in":600,"tokens_out":60,"cold":1},{"role":"s2-test-author","turns":1,"tokens_in":100,"tokens_out":10}]""",
            task["by_role"].GetRawText());
    }

    [Fact]
    public void Each_element_pair_the_code_crosses_without_a_relationship_is_one_asbuilt_edge_row_per_run()
    {
        var edges = RegistryLedgerProjector.Project(Run(), Handover, Limits).Where(e => Row(e)["kind"].GetString() == "asbuilt_edge").ToList();

        Assert.Equal(["api->db", "web->db"], edges.Select(e => Row(e)["from"].GetString() + "->" + Row(e)["to"].GetString()));
        Assert.All(edges, e => Assert.Equal("pipeline.jsonl", e.Stream));
        Assert.Equal(T0.AddSeconds(13).ToUnixTimeMilliseconds(), Row(edges[0])["ts"].GetInt64());
    }

    /// designc's live Build view: each task row says where the task is (state, phase while in flight, counts against the run's
    /// limits, when it started), and designc's own schema accepts the row.
    [Fact]
    public void Task_rows_carry_progress_for_the_live_build_view()
    {
        var run = Run();
        string Enc(TaskEvent e) => Factory.Core.Core.EncodeEvent(e);
        run.Add(At(20, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-003", TeamId: "team-3", Outcome: "Running", Payload: Enc(TaskEvent.NewTurnStarted(ModelTier.Standard)))));
        run.Add(At(21, new(RunId, "S2", "act", LedgerKinds.Turn, TaskId: "T-003", TeamId: "team-3", Model: "Standard", TokensIn: 10, TokensOut: 1)));
        run.Add(At(22, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-003", TeamId: "team-3", Outcome: "Ready", Payload: Enc(TaskEvent.TurnEnded))));

        var projected = RegistryLedgerProjector.Project(run, Handover, Limits);
        var rows = projected.Select(Row).ToList();
        JsonElement Progress(string task) => Assert.Single(rows, r => r["kind"].GetString() == "task" && r["task"].GetString() == task)["progress"];

        var live = Progress("T-003");
        Assert.Equal("ready", live.GetProperty("state").GetString());
        Assert.Equal("tests", live.GetProperty("phase").GetString());             // a new task writes its tests first
        Assert.True(live.GetProperty("turns").GetInt32() >= 1);
        Assert.Equal(0, live.GetProperty("open_findings").GetInt32());
        Assert.Equal(Limits.MaxTurns, live.GetProperty("max_turns").GetInt32());
        Assert.Equal(Limits.MaxVerifyAttempts, live.GetProperty("max_verify_attempts").GetInt32());
        Assert.Equal(Factory.Core.Core.MaxReviewRounds, live.GetProperty("max_review_rounds").GetInt32());
        Assert.Equal(T0.AddSeconds(20).ToUnixTimeMilliseconds(), live.GetProperty("started").GetInt64());

        var passed = Progress("T-001");
        Assert.Equal("passed", passed.GetProperty("state").GetString());
        Assert.False(passed.TryGetProperty("phase", out _));                       // no phase once a task has ended
        Assert.Equal(T0.AddSeconds(2).ToUnixTimeMilliseconds(), passed.GetProperty("started").GetInt64());
        Assert.Equal("blocked", Progress("T-002").GetProperty("state").GetString());

        foreach (var e in projected.Where(e => Row(e)["kind"].GetString() == "task")) Assert.Empty(DesigncSchema.Validate(e.Line));
    }

    [Fact]
    public void Tasks_needs_decisions_and_decision_checks_are_projected()
    {
        var rows = RegistryLedgerProjector.Project(Run(), Handover, Limits).Select(Row).ToList();

        var t1 = Assert.Single(rows, r => r["kind"].GetString() == "task" && r["task"].GetString() == "T-001");
        Assert.Equal("passed", t1["status"].GetString());
        Assert.Equal(2, t1["turns"].GetInt32());
        Assert.Equal(400, t1["tokens_in"].GetInt64());
        Assert.Equal(60, t1["tokens_out"].GetInt64());
        Assert.Equal("Frontier", t1["tier"].GetString());
        // usage: per tier and model, in the order first used, so designc shows the split; cache counts only where a turn had any.
        Assert.Equal("""[{"model":"mid-model","tier":"Standard","turns":1,"tokens_in":100,"tokens_out":20},{"model":"big-model","tier":"Frontier","turns":1,"tokens_in":300,"tokens_out":40,"cache_read":200,"cache_write":50}]""",
            t1["usage"].GetRawText());
        Assert.Equal(Handover.Id, t1["handover"].GetString());
        Assert.Equal("Fares Platform/Escalation Worker", t1["element"].GetString());
        Assert.Equal(T0.AddSeconds(5).ToUnixTimeMilliseconds(), t1["ts"].GetInt64());

        var t2 = Assert.Single(rows, r => r["kind"].GetString() == "task" && r["task"].GetString() == "T-002");
        Assert.Equal("blocked", t2["status"].GetString());
        Assert.False(t2.ContainsKey("element"));
        Assert.Equal("""[{"model":"Small","tier":"Small","turns":1,"tokens_in":50,"tokens_out":5}]""", t2["usage"].GetRawText()); // a turn row from before model_id names its tier

        var nd = Assert.Single(rows, r => r["kind"].GetString() == "needs_decision");
        Assert.Equal("ND-0004", nd["id"].GetString());
        Assert.Equal("open", nd["status"].GetString());
        Assert.Equal("Dedupe on message id?", nd["question"].GetString());
        Assert.Equal("T-002", nd["task"].GetString());
        Assert.Equal("Fares Platform/Escalation Worker", nd["element"].GetString());

        var checks = rows.Where(r => r["kind"].GetString() == "check").ToList();
        Assert.Equal(["D-0001", "D-0002"], checks.Select(c => c["decision"].GetString()));
        Assert.Equal(["pass", "fail"], checks.Select(c => c["outcome"].GetString()));
        Assert.Equal(["p check -tc tcOptimistic", "p check -tc tcDedupe"], checks.Select(c => c["check"].GetString()));
        Assert.All(checks, c => Assert.Equal("pipeline", c["source"].GetString()));
        Assert.Equal(1, checks[1]["exit_code"].GetInt32());
    }

    [Fact]
    public void A_rows_event_id_depends_only_on_its_content()
    {
        var before = RegistryLedgerProjector.Project(Run(), Handover, Limits);
        var later = Run();
        later.Add(At(20, new(RunId, "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-002", TeamId: "team-2", Outcome: "Passed")));
        var after = RegistryLedgerProjector.Project(later, Handover, Limits);

        Assert.Equal(before.Count, before.Select(e => e.EventId).Distinct().Count());
        var unchanged = before.Where(e => !e.Line.Contains("\"T-002\"") || e.Line.Contains("needs_decision")).ToList();
        Assert.All(unchanged, e => Assert.Contains(after, a => a.EventId == e.EventId && a.Line == e.Line));
        Assert.DoesNotContain(after, a => a.Line.Contains("\"task\":\"T-002\"") && a.Line.Contains("\"blocked\""));
    }

    [Fact]
    public async Task Writing_twice_appends_each_row_once()
    {
        var registry = Path.Combine(Path.GetTempPath(), "s2-registry-" + Guid.NewGuid().ToString("N"));
        var events = RegistryLedgerProjector.Project(Run(), Handover, Limits);

        await RegistryLedgerWriter.AppendAsync(registry, events, CancellationToken.None);
        await RegistryLedgerWriter.AppendAsync(registry, events, CancellationToken.None);

        var pipeline = await File.ReadAllLinesAsync(Path.Combine(registry, "ledger", "pipeline.jsonl"));
        var checks = await File.ReadAllLinesAsync(Path.Combine(registry, "ledger", "checks.jsonl"));
        Assert.Equal(events.Where(e => e.Stream == "pipeline.jsonl").Select(e => e.Line), pipeline);
        Assert.Equal(events.Where(e => e.Stream == "checks.jsonl").Select(e => e.Line), checks);
    }

    private static LedgerEvent Finished(int second, string status) => At(second, new(RunId, "S2", "finalize", LedgerKinds.Run, Outcome: status));

    private static LedgerEvent D2Passes(int second) => At(second, new(RunId, "S2", "integration_verify", LedgerKinds.Verify, Decision: "D-0002",
        Outcome: "passed", Payload: """{"command":"p check -tc tcDedupe","ExitCode":0}"""));

    private static string? Closed(List<LedgerEvent> run)
    {
        var rows = RegistryLedgerProjector.Project(run, Handover, Limits).Where(e => e.Line.Contains("\"kind\":\"handover_closed\"")).ToList();
        Assert.All(rows, r => { Assert.Equal("designc.jsonl", r.Stream); Assert.True(DesigncSchema.KeptByGate(r.Line), r.Line); });
        return rows.Count == 0 ? null : JsonDocument.Parse(Assert.Single(rows).Line).RootElement.GetProperty("outcome").GetString();
    }

    [Fact]
    public void A_merged_run_whose_every_decision_check_passed_closes_the_handover_delivered()
    {
        Assert.Equal("delivered", Closed([.. Run(), D2Passes(13), Finished(14, "merged")]));
    }

    [Fact]
    public void A_merged_run_with_a_decision_check_not_passing_closes_the_handover_abandoned()
    {
        Assert.Equal("abandoned", Closed([.. Run(), Finished(14, "merged")]));                    // D-0002 failed
    }

    /// A run that did not merge can be resumed with --run-id, so only a person abandons its handover (designc Build).
    [Fact]
    public void A_run_that_did_not_merge_leaves_the_handover_open()
    {
        Assert.Null(Closed(Run()));
        foreach (var status in new[] { "parked", "error", "failed", "merge_blocked", "integration_failed", "refused" })
            Assert.Null(Closed([.. Run(), D2Passes(13), Finished(14, status)]));
    }

    /// Review mode: the run ends at the PR and the handover stays open until `factory-s2 close` records the person's merge.
    [Fact]
    public void A_run_ready_for_review_closes_its_handover_only_once_the_merge_is_recorded()
    {
        var closed = At(20, new(RunId, "S2", "close", LedgerKinds.Merge, Outcome: "merged", Payload: """{"how":"pr https://x/pull/1","by":null}"""));
        var failing = At(19, new(RunId, "S2", "close", LedgerKinds.Merge, Outcome: "merged_failing", Payload: """{"how":"pr https://x/pull/1"}"""));
        Assert.Null(Closed([.. Run(), D2Passes(13), Finished(14, "ready_for_review")]));
        Assert.Null(Closed([.. Run(), D2Passes(13), Finished(14, "ready_for_review"), failing]));     // merged code red: stays open
        Assert.Equal("delivered", Closed([.. Run(), D2Passes(13), Finished(14, "ready_for_review"), closed]));
        Assert.Equal("abandoned", Closed([.. Run(), Finished(14, "ready_for_review"), closed]));            // D-0002 failed
    }

    [Fact]
    public void A_run_parked_on_a_checkpoint_carries_the_kind_and_failed_unit_from_the_checkpoint_row_not_the_text()
    {
        LedgerEvent Cp(int second, string kind, object payload) => At(second, new(RunId, "S2", "checkpoint", LedgerKinds.Checkpoint, Outcome: kind, Payload: JsonSerializer.Serialize(payload)));
        var unit = Cp(5, "unit", new { change = "orders", unit = "W-2", findings = "unit W-2 failed its gates (red)", next = "n" });
        var drift = Cp(15, "drift", new { change = "orders", commits = new[] { "abc x" }, findings = "registry main has moved", next = "n" });

        var ends = Rows([Started(0), unit, Ended(6, "checkpoint", "unit W-2 failed its gates (red)"), Started(10), drift, Ended(16, "checkpoint_drift", "registry main has moved"),
            Started(20), Ended(30, "parked", "waiting on ND-0004")], "run_ended");

        Assert.Equal("unit", ends[0]["checkpoint"].GetProperty("kind").GetString());
        Assert.Equal("W-2", ends[0]["checkpoint"].GetProperty("unit").GetString());
        Assert.Equal("unit W-2 failed its gates (red)", ends[0]["checkpoint"].GetProperty("findings").GetString());
        Assert.Equal("drift", ends[1]["checkpoint"].GetProperty("kind").GetString());
        Assert.False(ends[1]["checkpoint"].TryGetProperty("unit", out _));
        Assert.False(ends[2].ContainsKey("checkpoint")); // an ordinary park (a decision) has none
    }

    [Fact]
    public void The_code_merged_row_is_projected_with_the_code_PR_the_registry_PR_and_the_approved_commit()
    {
        var approved = At(1, new(RunId, "S2", "registry_approved", LedgerKinds.RegistryApproved, Outcome: "approved", Payload: """{"change":"orders","pr":"https://x/pr/3","commit":"abc"}"""));
        var merged = At(20, new(RunId, "S2", "merge", LedgerKinds.Merge, Outcome: "code_merged", Payload: """{"code":{"pr":"https://x/pr/9","head":"h1"},"by":["me"],"single_operator":false,"registry_commit":"abc"}"""));
        var rows = Rows([Started(0), approved, merged, Ended(30, "merged", "ok")], "code_merged");
        var row = Assert.Single(rows);
        Assert.Equal(RunId, row["run"].GetString());
        Assert.Equal(Handover.Id, row["handover"].GetString());
        Assert.Equal("https://x/pr/9", row["code_pr"].GetString());
        Assert.Equal("https://x/pr/3", row["registry_pr"].GetString());
        Assert.Equal("abc", row["registry_commit"].GetString());
        Assert.Empty(Rows([Started(0), Ended(30, "merged", "ok")], "code_merged"));
    }

    [Fact]
    public void The_run_start_row_carries_the_recorded_command_as_resume_args_and_an_old_one_has_none()
    {
        string[] args = ["run", "--repo", "/work/my repo", "--handover", "h", "--run-id", RunId];
        var started = At(0, new(RunId, "S2", "start", LedgerKinds.RunStarted, Payload: Procedures.RunStartedPayload([], args)));
        var row = Assert.Single(Rows([started, Ended(5, "merged", "ok")], "run_started"));
        Assert.Equal(args, row["resume"].GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.False(Assert.Single(Rows([Started(0), Ended(5, "merged", "ok")], "run_started")).ContainsKey("resume"));
        Assert.False(Assert.Single(Rows([At(0, new(RunId, "S2", "start", LedgerKinds.RunStarted, Payload: Procedures.RunStartedPayload([]))), Ended(5, "merged", "ok")], "run_started")).ContainsKey("resume"));
    }

    private static LedgerEvent Started(int second) => At(second, new(RunId, "S2", "start", LedgerKinds.RunStarted));

    private static LedgerEvent Ended(int second, string status, string detail) => At(second, new(RunId, "S2", "finalize", LedgerKinds.Run,
        Outcome: status, Payload: JsonSerializer.Serialize(new { RunId, Status = status, Detail = detail })));

    private static List<Dictionary<string, JsonElement>> Rows(List<LedgerEvent> run, string kind)
    {
        var rows = RegistryLedgerProjector.Project(run, Handover, Limits);
        foreach (var e in rows) Assert.Empty(DesigncSchema.Validate(e.Line));
        // The fold drops a kind it has no stream for, so every projected row must have one.
        Assert.All(rows, e => Assert.Equal(e.Stream, RegistryStreams.Of(JsonDocument.Parse(e.Line).RootElement.GetProperty("kind").GetString()!)));
        Assert.All(rows.Where(e => e.Line.Contains($"\"kind\":\"{kind}\"")), e => Assert.Equal(DesigncSchema.StreamOf(kind), e.Stream));
        return rows.Select(Row).Where(r => r["kind"].GetString() == kind).ToList();
    }

    [Fact]
    public void Every_attempt_start_is_a_run_started_row_and_every_finalize_a_run_ended_row()
    {
        var run = new List<LedgerEvent> { Started(0) };
        run.AddRange(Run());
        run.Add(Ended(16, "parked", "waiting on ND-0004"));
        run.Add(Started(20));
        run.Add(Ended(30, "merged", "PR #12 merged"));

        var starts = Rows(run, "run_started");
        Assert.Equal([T0.ToUnixTimeMilliseconds(), T0.AddSeconds(20).ToUnixTimeMilliseconds()], starts.Select(r => r["ts"].GetInt64()));
        Assert.All(starts, r => { Assert.Equal(RunId, r["run"].GetString()); Assert.Equal(Handover.Id, r["handover"].GetString()); });

        var ends = Rows(run, "run_ended");
        Assert.Equal(["parked", "succeeded"], ends.Select(r => r["status"].GetString()));
        Assert.Equal("waiting on ND-0004", ends[0]["reason"].GetString());
        Assert.False(ends[1].ContainsKey("reason"));
        Assert.All(ends, r => Assert.Equal(RunId, r["run"].GetString()));
    }

    [Fact]
    public void A_run_that_ends_any_other_way_is_failed_with_its_own_status_in_the_reason_and_an_aborted_attempt_ends_it_too()
    {
        var rerun = At(17, new(RunId, "S2", "rerun", LedgerKinds.Run, TaskId: "T-001", Outcome: "rerun"));
        var aborted = At(25, new(RunId, "S2", "host", LedgerKinds.RunAborted, Outcome: "cancelled",
            Payload: JsonSerializer.Serialize(new { status = "cancelled", detail = "The operation was canceled." })));
        var crashed = At(35, new(RunId, "S2", "host", LedgerKinds.RunAborted, Outcome: "failed",
            Payload: JsonSerializer.Serialize(new { status = "failed", detail = "HttpRequestException: 400" })));

        var ends = Rows([Started(0), Ended(16, "plan_rejected", "planner did not produce a valid plan"), rerun, Started(20), aborted, Started(30), crashed], "run_ended");

        Assert.Equal(["failed", "cancelled", "failed"], ends.Select(r => r["status"].GetString()));
        Assert.Equal("plan_rejected: planner did not produce a valid plan", ends[0]["reason"].GetString());
        Assert.Equal("The operation was canceled.", ends[1]["reason"].GetString());
        Assert.Equal("failed: HttpRequestException: 400", ends[2]["reason"].GetString());
    }

    [Fact]
    public void A_task_row_names_its_run_so_designc_counts_only_the_latest_as_spend()
    {
        Assert.All(Rows(Run(), "task"), r => Assert.Equal(RunId, r["run"].GetString()));
    }

    private static LedgerEvent CiFailed(int second, string task, string check, string? commit) => At(second, new(RunId, "S2", "ci", LedgerKinds.CiFailed,
        TaskId: task, Outcome: "failed", Payload: JsonSerializer.Serialize(new { check, log = "boom", files = new[] { "src/a.cs" }, commit })));

    [Fact]
    public void A_ci_failure_reported_after_the_run_is_an_outcome_on_the_task_it_names_with_the_check_as_ref()
    {
        var run = Run();
        run.Add(Ended(16, "merged", "PR #12 merged"));
        run.Add(CiFailed(40, "T-001", "e2e", "abc123"));
        run.Add(CiFailed(41, "T-002", "lint", null));

        var outcomes = Rows(run, "outcome");

        Assert.Equal(2, outcomes.Count);
        Assert.Equal(RunId, outcomes[0]["run"].GetString());
        Assert.Equal("T-001", outcomes[0]["task"].GetString());
        Assert.Equal("ci_failed", outcomes[0]["cause"].GetString());
        Assert.Equal("ci", outcomes[0]["ref"].GetProperty("kind").GetString());
        Assert.Equal("e2e", outcomes[0]["ref"].GetProperty("id").GetString());
        Assert.Equal("abc123", outcomes[0]["commit"].GetString());
        Assert.Equal(T0.AddSeconds(40).ToUnixTimeMilliseconds(), outcomes[0]["ts"].GetInt64());
        Assert.False(outcomes[1].ContainsKey("commit"));
    }

    [Fact]
    public void An_integration_or_qa_verdict_ends_the_run_as_a_run_level_outcome_after_every_trace()
    {
        foreach (var (status, kind) in new[] { ("integration_failed", "integration"), ("integration_unrunnable", "integration"), ("qa_failed", "qa") })
        {
            var run = Run();
            run.Add(Ended(16, status, "detail"));

            var rows = RegistryLedgerProjector.Project(run, Handover, Limits).Select(Row).ToList();
            var outcome = Assert.Single(rows, r => r["kind"].GetString() == "outcome");

            Assert.Equal(status, outcome["cause"].GetString());
            Assert.Equal(kind, outcome["ref"].GetProperty("kind").GetString());
            Assert.Equal(RunId, outcome["ref"].GetProperty("id").GetString());
            Assert.False(outcome.ContainsKey("task"));
            // designc reads a task's final cause as the latest outcome after its trace row.
            Assert.All(rows.Where(r => r["kind"].GetString() == "trace"), t => Assert.True(t["ts"].GetInt64() <= outcome["ts"].GetInt64()));
        }
    }

    [Fact]
    public void Run_ends_that_are_not_a_verdict_on_the_work_are_no_outcome()
    {
        foreach (var status in new[] { "merged", "parked", "qa_unrunnable", "plan_rejected", "cancelled" })
        {
            var run = Run();
            run.Add(Ended(16, status, "detail"));
            Assert.Empty(Rows(run, "outcome"));
        }
        // A task's own Run row is a rerun marker, not a verdict.
        Assert.Empty(Rows([.. Run(), At(17, new(RunId, "S2", "rerun", LedgerKinds.Run, TaskId: "T-001", Outcome: "integration_failed"))], "outcome"));
    }
}
