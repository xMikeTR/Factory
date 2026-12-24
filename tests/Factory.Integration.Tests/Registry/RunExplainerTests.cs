using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// Why a run ended: the rules over ledger rows shaped like a real stalled run (a task whose replies were XML tool calls), the registry row they ride on, and the CLI.
public class RunExplainerTests
{
    private const string Run = "tags2";
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_797_948_454_000);
    private static readonly HandoverRef Handover = new("20261221-4afdc40d", []);

    private static LedgerEvent At(int s, LedgerEvent e) => e with { Ts = T0.AddSeconds(s), TraceId = null };
    private static LedgerEvent Started(int s) => At(s, new(Run, "S2", "start", LedgerKinds.RunStarted));
    private static LedgerEvent Stage(int s, string name, string detail) => At(s, new(Run, "S2", "stage", LedgerKinds.RunStage, Outcome: name, Payload: JsonSerializer.Serialize(new { detail })));
    private static LedgerEvent Reply(int s, string outcome, string reply, string task = "T-001") =>
        At(s, new(Run, "S2", "s2-implementer", LedgerKinds.ModelText, TaskId: task, TeamId: "team-" + task, Outcome: outcome, Payload: JsonSerializer.Serialize(new { chars = reply.Length, reply, truncated = outcome == "truncated" })));
    private static LedgerEvent Turn(int s, int calls, string[] files, string task = "T-001") =>
        At(s, new(Run, "S2", "act", LedgerKinds.Turn, TaskId: task, TeamId: "team-" + task, Payload: JsonSerializer.Serialize(new { role = "s2-implementer", tool_calls = calls, files })));
    private static LedgerEvent Tool(int s, string outcome = "allowed", string task = "T-001") =>
        At(s, new(Run, "S2", "tool", LedgerKinds.ToolCall, TaskId: task, Outcome: outcome));
    private static LedgerEvent Abandon(int s, string reason = "not making progress (2 turns with no change to the worktree)", string task = "T-001") =>
        At(s, new(Run, "S2", "task", LedgerKinds.TaskEvent, TaskId: task, TeamId: "team-" + task, Outcome: "Failed", Payload: JsonSerializer.Serialize(new { type = "abandon", reason })));
    private static LedgerEvent Gate(int s, string failure) =>
        At(s, new(Run, "S2", "unit", LedgerKinds.UnitGate, Outcome: "failed", Payload: JsonSerializer.Serialize(new { unit = "ORD-1", failure })));
    private static LedgerEvent Checkpoint(int s) =>
        At(s, new(Run, "S2", "checkpoint", LedgerKinds.Checkpoint, Outcome: "unit",
            Payload: JsonSerializer.Serialize(new { change = "tags-flow", unit = "ORD-1", findings = "unit ORD-1 failed its gates (x). Earlier units stay on change/tags-flow. Next: fix the design" })));
    private static LedgerEvent Ended(int s, string status, string detail) =>
        At(s, new(Run, "S2", "finalize", LedgerKinds.Run, Outcome: status, Payload: JsonSerializer.Serialize(new { RunId = Run, Status = status, Detail = detail })));

    private const string Invoke = """<invoke name="check_quality"></invoke> <invoke name="declare_done"><parameter name="summary">staging.ts is done</parameter></invoke>""";

    /// The shape of the tags2 ledger: three implementer replies that are XML, then a stall, a unit failure and a checkpoint.
    private static List<LedgerEvent> Tags2(string outcome = "no_tool_calls") =>
    [
        Started(0), Stage(1, "planning", "planning the tasks"), Tool(2, task: "T-000"), Stage(3, "building", "building task 1 of 2"),
        Tool(4), Turn(5, 2, ["src/staging.ts"]), Reply(6, outcome, Invoke), Tool(7), Reply(8, outcome, Invoke), Turn(9, 1, []), Reply(10, outcome, Invoke), Turn(11, 1, []),
        At(12, new(Run, "S2", "configurator", LedgerKinds.Configurator, TaskId: "T-001", Outcome: "Escalate", Payload: """{"decider":"heuristic","reason":"2 turns with no change to the worktree"}""")),
        Abandon(13), Gate(14, "team-T-001: T-001: Abandoned \"not making progress (2 turns with no change to the worktree)\""), Checkpoint(15),
        Ended(16, "checkpoint", "unit ORD-1 failed its gates (x). Earlier units stay on change/tags-flow. Next: fix the design on change/tags-flow, re-send, approve the new head on the PR, then re-run with --run-id tags2"),
    ];

    // ---- the rules ----

    [Theory]
    [InlineData("no_tool_calls")] // old logs: the reply is XML under the generic outcome
    [InlineData("unreadable")]
    public void An_unreadable_tool_call_stall_names_the_tool_format_as_the_cause(string outcome)
    {
        var e = RunExplainer.Explain(Tags2(outcome));
        Assert.Equal("tool_format", e.Cause);
        Assert.Equal("factory", e.FixIn);
        Assert.Equal("T-001", e.Task);
        Assert.Equal("checkpoint", e.Status);
        Assert.Equal("ORD-1", e.Unit);
        Assert.Contains("could not read", e.Summary);
        Assert.Contains(e.Evidence, x => x.StartsWith("3 model replies on task T-001"));
        Assert.Contains(e.Evidence, x => x.Contains("<invoke name=\"check_quality\">"));
        Assert.Contains("start again with a new run id", e.Next.Single());
        Assert.Contains(".factory/ledger.runs/tags2.jsonl", e.Files);
        Assert.StartsWith("<invoke", e.LastReply);
    }

    [Fact]
    public void A_turn_ended_by_repeated_checks_says_so_in_the_timeline()
    {
        var rows = Tags2();
        rows.Insert(5, At(5, new(Run, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", Payload: "{\"role\":\"implementer\",\"tool_calls\":2,\"files\":[\"A.cs\"],\"repeat_capped\":true}")));
        rows.Insert(6, At(6, new(Run, "S2", "act", LedgerKinds.Turn, TaskId: "T-001", Payload: "{\"role\":\"implementer\",\"tool_calls\":2,\"files\":[],\"exempt_capped\":true}")));

        var e = RunExplainer.Explain(rows);

        Assert.Contains(e.Timeline, t => t.Text.Contains("kept checking code that had not changed"));
        Assert.Contains(e.Timeline, t => t.Text.Contains("too many free checks"));
    }

    [Fact]
    public void An_unproven_p2p_row_is_shown_as_unproven_and_is_not_a_gate()
    {
        var rows = Tags2();
        rows.Insert(5, At(5, new(Run, "S2", "p2p", LedgerKinds.Verify, TaskId: "T-001", Outcome: "unproven")));

        var e = RunExplainer.Explain(rows);

        Assert.Contains(e.Timeline, t => t.Text == "p2p unproven");
        Assert.DoesNotContain(e.Timeline, t => t.Text.Contains("p2p passed"));
        Assert.Equal("tool_format", e.Cause);
    }

    [Fact]
    public void Plain_prose_replies_do_not_make_a_stall_a_tool_format_problem()
    {
        var rows = Tags2().Select(r => r.Kind == LedgerKinds.ModelText ? Reply(0, "no_tool_calls", "I think the task is done.") with { Ts = r.Ts } : r).ToList();
        var e = RunExplainer.Explain(rows);
        Assert.Equal("no_progress", e.Cause);
        Assert.Equal("factory", e.FixIn);
        Assert.Contains(e.Evidence, x => x.Contains("configurator: 2 turns with no change"));
    }

    [Fact]
    public void A_cut_off_reply_followed_by_a_stall_is_named()
    {
        var rows = Tags2("truncated");
        var e = RunExplainer.Explain(rows);
        Assert.Equal("reply_cut_off", e.Cause);
    }

    private static LedgerEvent Unreadable(int s, bool recovered, string task = "T-001") =>
        At(s, new(Run, "S2", "s2-implementer", LedgerKinds.ModelText, TaskId: task, TeamId: "team-" + task, Outcome: "unreadable",
            Payload: JsonSerializer.Serialize(new { chars = Invoke.Length, reply = Invoke, truncated = false, retried = true, recovered })));
    private static LedgerEvent FailedCheck(int s, string task = "T-001") =>
        At(s, new(Run, "S2", "verify", LedgerKinds.Verify, TaskId: task, TeamId: "team-" + task, Outcome: "failed",
            Payload: """{"attempt":3,"outcomes":[{"Name":"unit tests","ExitCode":1,"DurationMs":9}]}"""));

    [Fact]
    public void A_reply_the_retry_recovered_plus_a_real_failed_check_is_a_tests_failure_not_a_tool_format_problem()
    {
        var e = RunExplainer.Explain([Started(0), Unreadable(1, recovered: true), FailedCheck(2), Ended(3, "failed", "T-001 ran out of verify attempts")]);
        Assert.Equal("tests_failed", e.Cause);
        Assert.Equal("code", e.FixIn);
    }

    [Fact]
    public void Unreadable_replies_in_a_task_that_was_abandoned_for_writing_outside_its_paths_are_a_scope_problem()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0), Unreadable(1, recovered: false), Reply(2, "no_tool_calls", Invoke),
            At(3, new(Run, "S2", "act", LedgerKinds.ScopeViolation, TaskId: "T-001", Outcome: "reverted", Payload: """{"paths":["dist/out.js"]}""")),
            Abandon(4, "not making progress (2 turns with no change): the harness reverted changes outside its writes every turn (dist/out.js)"),
            Ended(5, "checkpoint", "x"),
        };
        Assert.Equal("scope_reverted", RunExplainer.Explain(rows).Cause);
    }

    [Fact]
    public void An_unreadable_reply_and_its_failed_retry_count_once_and_only_when_the_task_stalled_on_it()
    {
        var pair = new List<LedgerEvent> { Started(0), Unreadable(1, recovered: false), Reply(2, "no_tool_calls", Invoke), Abandon(3), Ended(4, "checkpoint", "x") };
        var e = RunExplainer.Explain(pair);
        Assert.Equal("tool_format", e.Cause);
        Assert.Contains(e.Evidence, x => x.StartsWith("1 model reply on task T-001"));

        // no abandon: the unreadable reply is not what ended the run
        Assert.NotEqual("tool_format", RunExplainer.Explain([Started(0), Unreadable(1, recovered: false), Reply(2, "no_tool_calls", Invoke), Ended(3, "failed", "x")]).Cause);
        // the task stalled later on plain prose: the old unreadable reply does not explain it
        var later = new List<LedgerEvent> { Started(0), Unreadable(1, recovered: false), Reply(2, "no_tool_calls", Invoke), Reply(3, "no_tool_calls", "All done, I think."), Abandon(4), Ended(5, "checkpoint", "x") };
        Assert.Equal("no_progress", RunExplainer.Explain(later).Cause);
    }

    [Fact]
    public void A_cut_off_reply_without_a_stall_is_not_named()
    {
        Assert.NotEqual("reply_cut_off", RunExplainer.Explain([Started(0), Reply(1, "truncated", "<invoke name=\"write_file\">"), FailedCheck(2), Ended(3, "failed", "x")]).Cause);
    }

    [Fact]
    public void Drift_means_registry_main_moved_and_the_steps_are_the_drift_flow()
    {
        var e = RunExplainer.Explain([Started(0), Ended(1, "checkpoint_drift", "registry main has moved since this design was approved; new on main: abc fix. Next: bring main into change/x")]);
        Assert.Equal("drift", e.Cause);
        Assert.Contains("main has moved", e.Summary);
        Assert.DoesNotContain("fix the design", string.Join(" ", e.Next));
        Assert.Contains("bring main into the change branch", e.Next[0]);
        Assert.Contains("approve the new commit", e.Next[1]);
        Assert.Contains("same --run-id " + Run, e.Next[2]);
    }

    [Fact]
    public void A_review_that_was_blocked_and_later_passed_is_not_an_open_review()
    {
        LedgerEvent Rev(int s, string o) => At(s, new(Run, "S2", "review", LedgerKinds.Review, TaskId: "T-001", Outcome: o));
        Assert.NotEqual("review_open", RunExplainer.Explain([Started(0), Rev(1, "blocked"), Rev(2, "passed"), Ended(3, "parked", "x")]).Cause);
        Assert.Equal("review_open", RunExplainer.Explain([Started(0), Rev(1, "passed"), Rev(2, "blocked"), Ended(3, "parked", "x")]).Cause);
    }

    [Fact]
    public void A_plan_preflight_is_a_design_problem_and_a_failed_codegen_is_not_guessed()
    {
        Assert.Equal(("plan_preflight", "design"), (RunExplainer.Explain([Started(0), Ended(1, "plan_preflight", "no element has a code area")]) is var p ? (p.Cause, p.FixIn) : default));
        var c = RunExplainer.Explain([Started(0), Ended(1, "codegen_failed", "generator failed")]);
        Assert.Equal(("codegen_failed", "unknown"), (c.Cause, c.FixIn));
    }

    [Fact]
    public void Frozen_checks_that_cannot_start_are_a_setup_problem_that_quotes_what_is_missing_and_says_start_fresh()
    {
        var e = RunExplainer.Explain([Started(0), Ended(1, "checks_unrunnable", "@axe-core/playwright is not declared")]);
        Assert.Equal(("checks_unrunnable", "setup"), (e.Cause, e.FixIn));
        Assert.Contains("@axe-core/playwright", string.Join(" ", e.Evidence));
        Assert.Contains("fresh run", string.Join(" ", e.Next));
    }

    [Fact]
    public void The_explain_hint_carries_repo_only_when_the_repo_is_not_the_current_directory()
    {
        var here = Path.GetFullPath("/tmp/work");
        Assert.Equal("To see why: factory-s2 explain tags2", ExplainCommand.Hint("tags2", "/tmp/work", here));
        Assert.Equal("To see why: factory-s2 explain tags2", ExplainCommand.Hint("tags2", "/tmp/work/", here));
        Assert.Equal("To see why: factory-s2 explain tags2 --repo " + Path.GetFullPath("/tmp/app"), ExplainCommand.Hint("tags2", "/tmp/app", here));
        Assert.Equal("To see why: factory-s2 explain tags2 --repo \"" + Path.GetFullPath("/tmp/my app") + "\"", ExplainCommand.Hint("tags2", "/tmp/my app", here));
    }

    [Fact]
    public void Writes_reverted_outside_scope_every_turn_are_named_with_the_paths()
    {
        var rows = Tags2().Where(r => r.Kind != LedgerKinds.ModelText).ToList();
        rows[rows.FindIndex(r => r.Kind == LedgerKinds.TaskEvent)] = Abandon(13, "not making progress (2 turns with no change): the harness reverted changes outside its writes every turn (dist/out.js), so done never counted");
        rows.Insert(5, At(6, new(Run, "S2", "act", LedgerKinds.ScopeViolation, TaskId: "T-001", Outcome: "reverted", Payload: """{"paths":["dist/out.js"]}""")));
        var e = RunExplainer.Explain(rows);
        Assert.Equal("scope_reverted", e.Cause);
        Assert.Contains("reverted: dist/out.js", e.Evidence);
    }

    [Fact]
    public void A_failed_task_check_names_the_check_and_its_exit_code()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            At(1, new(Run, "S2", "verify", LedgerKinds.Verify, TaskId: "T-001", TeamId: "team-T-001", Outcome: "failed",
                Payload: """{"attempt":3,"outcomes":[{"Name":"unit tests","ExitCode":1,"DurationMs":9},{"Name":"lint","ExitCode":0,"DurationMs":3}]}""")),
            Ended(2, "failed", "T-001 ran out of verify attempts"),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("tests_failed", e.Cause);
        Assert.Equal("code", e.FixIn);
        Assert.Equal(["check unit tests failed (exit 1)"], e.Evidence);
    }

    [Fact]
    public void A_ui_check_that_failed_on_a_request_says_the_page_or_the_design_may_be_at_fault()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            At(1, new(Run, "S2", "ui", LedgerKinds.Verify, Outcome: "failed", Payload: """{"name":"ui:orders-grid","ExitCode":1,"kinds":["request"]}""")),
            At(2, new(Run, "S2", "integration_verify", LedgerKinds.UiCheckFailed, TaskId: "T-001", Outcome: "failed", Payload: """{"screen":"orders-grid","kind":"request","detail":"unlisted request: GET /api/extra"}""")),
            Ended(3, "integration_failed", "x"),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("tests_failed", e.Cause);
        Assert.Equal("code or design", e.FixIn);
        Assert.Contains(e.Next, n => n.Contains("fix the page") && n.Contains("declare it"));
        Assert.Contains(e.Evidence, l => l.Contains("neither the spec's data sources nor the approved scenarios"));
    }

    [Fact]
    public void A_ui_check_that_failed_on_something_else_is_still_to_fix_in_code()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            At(1, new(Run, "S2", "ui", LedgerKinds.Verify, Outcome: "failed", Payload: """{"name":"ui:orders-grid","ExitCode":1,"kinds":["aria"]}""")),
            Ended(2, "integration_failed", "x"),
        };
        Assert.Equal("code", RunExplainer.Explain(rows).FixIn);
    }

    [Fact]
    public void An_integration_failure_shows_the_output_tail_but_never_holdout_content()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            At(1, new(Run, "S2", "integration_verify", LedgerKinds.Verify, Outcome: "failed",
                Payload: JsonSerializer.Serialize(new { name = "suite", ExitCode = 1, tail = "a\nb\nFAIL orders at /home/someone/app/src/orders.test.ts:12\nexpected 3 got 4" }))),
            At(2, new(Run, "S2", "integration_verify", LedgerKinds.Verify, Outcome: "failed",
                Payload: JsonSerializer.Serialize(new { name = "ui-holdout", ExitCode = 1, tail = "SECRET-HOLDOUT-STEPS" }))),
            Ended(3, "integration_failed", "x"),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("tests_failed", e.Cause);
        Assert.Contains("  FAIL orders at …/orders.test.ts:12", e.Evidence);
        Assert.Contains("holdout check ui-holdout failed", e.Evidence);
        Assert.DoesNotContain("SECRET-HOLDOUT-STEPS", RunExplainer.ToJson(e));
        Assert.DoesNotContain("/home/someone", RunExplainer.ToJson(e));
    }

    [Fact]
    public void A_refused_restore_is_a_setup_cause_with_the_reasons()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            At(1, new(Run, "S2", "restore", LedgerKinds.Verify, TeamId: "team-T-001", Outcome: "refused", Payload: """{"reasons":["registry host not allowed"]}""")),
            Abandon(2),
            Ended(3, "checkpoint", "x"),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("setup", e.Cause);
        Assert.Equal("setup", e.FixIn);
        Assert.Contains("  registry host not allowed", e.Evidence);
    }

    [Fact]
    public void A_parked_run_with_an_open_question_needs_a_decision()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            At(1, new(Run, "S2", "wave", LedgerKinds.NeedsDecision, TaskId: "T-002", Outcome: "raised", Payload: """{"id":"ND-1","Question":"Dedupe on message id?"}""")),
            Ended(2, "parked", "waiting on ND-1"),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("needs_decision", e.Cause);
        Assert.Equal("design", e.FixIn);
        Assert.Equal(["Dedupe on message id?"], e.Evidence);
    }

    [Fact]
    public void A_cause_it_cannot_recognise_is_unknown_and_shows_the_last_rows()
    {
        var rows = new List<LedgerEvent> { Started(0), Stage(1, "building", "x"), Ended(2, "error", "something odd happened") };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("unknown", e.Cause);
        Assert.Equal("unknown", e.FixIn);
        Assert.Contains("Cause not recognised", e.Summary);
        Assert.Contains("something odd happened", e.Evidence);
        Assert.Contains("run finalize error", e.Evidence);
    }

    [Fact]
    public void A_run_still_in_progress_says_so_and_a_resume_after_an_end_is_in_progress_again()
    {
        var running = RunExplainer.Explain([Started(0), Stage(1, "building", "x")]);
        Assert.Equal("in_progress", running.Status);
        Assert.Equal("in_progress", running.Cause);
        var resumed = RunExplainer.Explain([.. Tags2(), Started(40)]);
        Assert.Equal("in_progress", resumed.Status);
    }

    [Fact]
    public void Absolute_paths_keep_only_their_last_segment_and_relative_paths_are_left_alone()
    {
        Assert.Equal("see …/orders.ts and src/a/b.ts and …/x.cs", RunExplainer.Clean("see /home/a/b/orders.ts and src/a/b.ts and C:\\Users\\a\\x.cs", 200));
    }

    // ---- the registry row ----

    private static List<JsonElement> Ends(IEnumerable<LedgerEvent> rows, Func<IReadOnlyList<LedgerEvent>, RunExplanation>? explain = null) =>
        RegistryLedgerProjector.Project([.. rows], Handover, new(5, 3), explain)
            .Where(r => r.Stream == "pipeline.jsonl").Select(r => JsonDocument.Parse(r.Line).RootElement.Clone())
            .Where(r => r.GetProperty("kind").GetString() == "run_ended").ToList();

    [Fact]
    public void A_tool_format_stall_projects_its_explanation_under_payload_and_leaves_reason_and_checkpoint_as_they_were()
    {
        var end = Assert.Single(Ends(Tags2()));
        Assert.Equal("parked", end.GetProperty("status").GetString());
        Assert.StartsWith("unit ORD-1 failed its gates", end.GetProperty("reason").GetString());
        Assert.Equal("unit", end.GetProperty("checkpoint").GetProperty("kind").GetString());
        Assert.False(end.TryGetProperty("explanation", out _)); // never a top-level field: designc rejects the row
        var x = end.GetProperty("payload").GetProperty("explanation");
        Assert.Equal(1, x.GetProperty("version").GetInt32());
        Assert.Equal("tool_format", x.GetProperty("cause").GetString());
        Assert.Equal("factory", x.GetProperty("fix_in").GetString());
        Assert.Equal("T-001", x.GetProperty("task").GetString());
        Assert.NotEmpty(x.GetProperty("evidence").EnumerateArray());
        Assert.NotEmpty(x.GetProperty("next").EnumerateArray());
        Assert.All(x.GetProperty("timeline").EnumerateArray(), t => { Assert.True(t.GetProperty("ts").TryGetInt64(out _)); Assert.NotEqual("", t.GetProperty("text").GetString()); });
        Assert.Equal(".factory/ledger.runs/tags2.jsonl", x.GetProperty("files")[0].GetString());
        Assert.Equal("tags2", end.GetProperty("payload").GetProperty("run_id").GetString());
    }

    [Fact]
    public void An_unrecognised_failure_projects_cause_unknown_and_a_succeeded_run_carries_none()
    {
        var failed = Assert.Single(Ends([Started(0), Ended(1, "error", "odd")]));
        Assert.Equal("unknown", failed.GetProperty("payload").GetProperty("explanation").GetProperty("cause").GetString());
        var ok = Assert.Single(Ends([Started(0), Ended(1, "merged", "x")]));
        Assert.False(ok.GetProperty("payload").TryGetProperty("explanation", out _));
    }

    [Fact]
    public void The_explanation_never_passes_the_size_cap_and_loses_its_timeline_first()
    {
        var rows = new List<LedgerEvent> { Started(0) };
        for (var i = 0; i < 300; i++) rows.Add(Reply(i + 1, "unreadable", "<invoke name=\"x\">" + new string('y', 700)));
        rows.Add(Abandon(400)); rows.Add(Ended(401, "checkpoint", new string('z', 5000)));
        var full = RunExplainer.Explain(rows);
        var json = RunExplainer.ForRow(full);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= RunExplainer.RowLimit);
        var x = JsonDocument.Parse(json).RootElement;
        Assert.Equal("tool_format", x.GetProperty("cause").GetString());
        Assert.Equal(full.Evidence.Count, x.GetProperty("evidence").GetArrayLength()); // evidence survived: the timeline paid
        Assert.True(x.GetProperty("timeline").GetArrayLength() < full.Timeline.Count);
        var end = Assert.Single(Ends(rows));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(end.GetProperty("payload").GetProperty("explanation").GetRawText()) <= RunExplainer.RowLimit);
    }

    [Fact]
    public void An_explainer_that_throws_still_writes_the_run_ended_row_without_an_explanation()
    {
        var end = Assert.Single(Ends(Tags2(), _ => throw new InvalidOperationException("boom")));
        Assert.Equal("parked", end.GetProperty("status").GetString());
        Assert.False(end.GetProperty("payload").TryGetProperty("explanation", out _));
        Assert.Equal("unit", end.GetProperty("checkpoint").GetProperty("kind").GetString());
    }

    [Fact]
    public void Projecting_again_gives_the_same_row_and_a_resume_does_not_change_an_earlier_run_ended_id()
    {
        var first = RegistryLedgerProjector.Project(Tags2(), Handover, new(5, 3)).Where(r => r.Line.Contains("\"run_ended\"")).Single();
        Assert.Equal(first, RegistryLedgerProjector.Project(Tags2(), Handover, new(5, 3)).Where(r => r.Line.Contains("\"run_ended\"")).Single());
        // The same run resumed and failing differently later: the first end row keeps its id, the second is a new row.
        var resumed = Tags2().Concat([Started(60), Reply(61, "unreadable", Invoke), Ended(62, "failed", "later trouble")]).ToList();
        var ends = RegistryLedgerProjector.Project(resumed, Handover, new(5, 3)).Where(r => r.Line.Contains("\"run_ended\"")).ToList();
        Assert.Equal(2, ends.Count);
        Assert.Equal(first.EventId, ends[0].EventId);
        Assert.NotEqual(first.EventId, ends[1].EventId);
    }

    // ---- the command ----

    private sealed class Repo : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "explain-" + Guid.NewGuid().ToString("N")[..8]);
        public Repo() => Directory.CreateDirectory(Path);
        public async Task Write(string run, IEnumerable<LedgerEvent> rows)
        {
            var ledger = new JsonlLedger(System.IO.Path.Combine(Path, ".factory", "ledger.jsonl"));
            foreach (var r in rows) await ledger.AppendAsync(r with { RunId = run });
        }
        public async Task<(int Code, string Out, string Err)> Explain(params string[] args)
        {
            var o = new StringWriter(); var e = new StringWriter();
            var opts = CliOptions.ParseOptions(args);
            if (!opts.ContainsKey("repo")) opts["repo"] = Path;
            var code = await ExplainCommand.RunAsync(args, opts, o, e, CancellationToken.None);
            return (code, o.ToString(), e.ToString());
        }
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task With_no_run_id_the_latest_run_is_explained_and_the_text_says_so()
    {
        using var repo = new Repo();
        await repo.Write("older", [Started(0), Ended(1, "error", "old trouble")]);
        await Task.Delay(30);
        await repo.Write("tags2", Tags2());
        var (code, text, _) = await repo.Explain("--repo", repo.Path);
        Assert.Equal(0, code);
        Assert.Contains("Run tags2 (the latest run in this repo)", text);
        Assert.Contains("Outcome:", text);
        Assert.Contains("parked at a checkpoint", text);
        Assert.Contains("stage building, unit ORD-1, task T-001", text);
        Assert.Contains("cause: tool_format", text);
        Assert.Contains("What to do next:", text);
        Assert.Contains("Last model reply that held no tool call:", text);
        Assert.Contains("Raw files:", text);
        Assert.True(text.IndexOf("Outcome:") < text.IndexOf("Why:") && text.IndexOf("Why:") < text.IndexOf("What to do next:") && text.IndexOf("What to do next:") < text.IndexOf("Timeline:") && text.IndexOf("Timeline:") < text.IndexOf("Raw files:"));
    }

    [Fact]
    public async Task A_run_id_before_or_after_the_repo_option_picks_that_run()
    {
        using var repo = new Repo();
        await repo.Write("older", [Started(0), Ended(1, "error", "old trouble")]);
        await repo.Write("tags2", Tags2());
        Assert.Contains("Run older", (await repo.Explain("older", "--repo", repo.Path)).Out);
        Assert.Contains("Run older", (await repo.Explain("--repo", repo.Path, "older")).Out);
        Assert.DoesNotContain("the latest run", (await repo.Explain("older", "--repo", repo.Path)).Out);
    }

    [Fact]
    public async Task Json_is_the_same_structure_the_registry_row_carries()
    {
        using var repo = new Repo();
        await repo.Write("tags2", Tags2());
        var (_, json, _) = await repo.Explain("tags2", "--json");
        var x = JsonDocument.Parse(json).RootElement;
        Assert.Equal(["version", "cause", "fix_in", "summary", "task", "evidence", "next", "timeline", "files"], x.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("tool_format", x.GetProperty("cause").GetString());
        Assert.DoesNotContain(repo.Path, json);
    }

    [Fact]
    public async Task Save_writes_markdown_into_the_run_folder_and_prints_its_path_otherwise_nothing_is_written()
    {
        using var repo = new Repo();
        await repo.Write("tags2", Tags2());
        var before = Directory.GetFileSystemEntries(repo.Path, "*", SearchOption.AllDirectories).Order().ToList();
        await repo.Explain("tags2");
        await repo.Explain("tags2", "--json");
        Assert.Equal(before, Directory.GetFileSystemEntries(repo.Path, "*", SearchOption.AllDirectories).Order().ToList());
        var (code, printed, _) = await repo.Explain("tags2", "--save");
        Assert.Equal(0, code);
        var file = Path.Combine(repo.Path, ".factory", "runs", "tags2", "explain.md");
        Assert.Equal(file, printed.Trim());
        var md = File.ReadAllText(file);
        Assert.StartsWith("# Run tags2", md);
        Assert.Contains("## Why", md);
        Assert.Contains("cause: tool_format", md);
    }

    [Fact]
    public async Task A_truncated_last_line_and_a_run_still_in_progress_are_explained_not_refused()
    {
        using var repo = new Repo();
        await repo.Write("live", [Started(0), Stage(1, "building", "building task 1 of 2")]);
        File.AppendAllText(Path.Combine(repo.Path, ".factory", "ledger.runs", "live.jsonl"), "{\"run_id\":\"live\",\"system\":\"S2\",\"sta");
        var (code, text, _) = await repo.Explain("live");
        Assert.Equal(0, code);
        Assert.Contains("not ended yet", text);
        Assert.Contains("stage building", text);
    }

    [Fact]
    public async Task An_unknown_run_or_an_empty_repo_is_an_error_with_a_sentence()
    {
        using var repo = new Repo();
        var (code, _, err) = await repo.Explain();
        Assert.Equal(1, code);
        Assert.Contains("no runs in", err);
        await repo.Write("tags2", Tags2());
        var missing = await repo.Explain("nope");
        Assert.Equal(1, missing.Code);
        Assert.Contains("no ledger rows for run nope", missing.Err);
    }

    // ---- parked only for a person ----

    private static LedgerEvent MergeRow(int s, string outcome, string payload) => At(s, new(Run, "S2", "merge", LedgerKinds.Merge, Outcome: outcome, Payload: payload));

    [Fact]
    public void A_run_parked_for_the_merge_answer_is_waiting_not_failed()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0), MergeRow(1, WaitAdvice.MergeOutcome, """{"url":"https://example.test/o/r/pull/7","head":"abc1234"}"""),
            Ended(2, "parked", WaitAdvice.MergeMessage("https://example.test/o/r/pull/7", "re-run with --run-id " + Run)),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("awaiting_merge", e.Cause);
        Assert.Contains("Not a failure", e.Summary);
        Assert.Contains("pull request: https://example.test/o/r/pull/7", e.Evidence);
        Assert.Contains(WaitAdvice.MergeNext("re-run with --run-id " + Run), e.Next);
    }

    [Fact]
    public void A_run_parked_for_pr_approval_is_waiting_not_failed()
    {
        var rows = new List<LedgerEvent> { Started(0), Ended(1, "parked", "awaiting_approval https://example.test/o/r/pull/7 (2 more /approve from ana, bo). Comment on the PR: /approve abc1234 <reason>") };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("awaiting_approval", e.Cause);
        Assert.Contains("Not a failure", e.Summary);
        Assert.Contains("--run-id " + Run, e.Next.Single());
        Assert.Contains(e.Evidence, x => x.Contains("/approve abc1234"));
    }

    [Fact]
    public void A_run_parked_for_a_manual_check_names_the_verify_command()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0),
            Ended(1, "parked", "waiting on a manual check: T-002: print preview (open it and look)\nRecord it with: factory-s2 verify --repo /x/y --run-id " + Run + " --check \"T-002: print preview\" --by <you>, then run again"),
        };
        var e = RunExplainer.Explain(rows);
        Assert.Equal("awaiting_manual_check", e.Cause);
        Assert.Contains("Not a failure", e.Summary);
        Assert.Contains("waiting on: T-002: print preview", e.Evidence);
        Assert.Contains(e.Next, n => n.Contains("factory-s2 verify --run-id " + Run + " --check \"T-002: print preview\" --by <you>"));
        Assert.DoesNotContain(e.Next, n => n.Contains("/x/y"));
    }

    [Fact]
    public void A_run_that_waited_and_then_ended_another_way_is_not_explained_as_waiting()
    {
        var rows = new List<LedgerEvent>
        {
            Started(0), MergeRow(1, WaitAdvice.MergeOutcome, """{"url":"u","head":"h"}"""), Ended(2, "parked", WaitAdvice.MergeMessage("u", "x")),
            Started(3), Ended(4, "merged", "u"),
        };
        Assert.Equal("none", RunExplainer.Explain(rows).Cause);
        rows.RemoveAt(4);
        rows.Add(Ended(4, "error", "something odd happened"));
        Assert.Equal("unknown", RunExplainer.Explain(rows).Cause);
        rows.RemoveAt(4);
        Assert.Equal("in_progress", RunExplainer.Explain(rows).Cause);
    }

    [Theory]
    [InlineData("failed", true)]
    [InlineData("parked", true)]
    [InlineData("checkpoint", true)]
    [InlineData("cancelled", true)]
    [InlineData("integration_failed", true)]
    [InlineData("merged", false)]
    [InlineData("ready_for_review", false)]
    [InlineData("refused", false)]
    public void Failed_parked_and_cancelled_runs_point_at_explain(string status, bool points) =>
        Assert.Equal(points, RunOutcome.NeedsExplaining(status));
}
