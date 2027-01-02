using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.Harness.Registry;

/// The handover a run's registry rows belong to, and the decisions whose checks decide how it closes.
/// ElementScreens: element id to the screen whose spec that element owns (its name is the spec's component); an element that owns
/// no screen, or more than one, is absent. Stage verdicts for acceptance criteria use it to name a screen.
public sealed record HandoverRef(string Id, IReadOnlyList<BoundDecision> Decisions, string? WorkItem = null, IReadOnlyDictionary<string, string>? ElementScreens = null)
{
    public static HandoverRef From(Handover h) =>
        new(h.Id, h.Decisions.ToList(), Microsoft.FSharp.Core.FSharpOption<string>.get_IsSome(h.WorkItem) ? h.WorkItem.Value : null, ScreensByElement(h));

    private static Dictionary<string, string> ScreensByElement(Handover h) =>
        h.Elements.SelectMany(e => h.Ui.Where(u => u.Component == e.Name).Select(u => (Element: e.Id.Value, u.Screen)))
            .GroupBy(x => x.Element).Where(g => g.Select(x => x.Screen).Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Screen);
}

/// One designc ledger row. Line is the canonical compact JSON written to {registry}/ledger/{Stream}.
public sealed record RegistryEvent(string Stream, string EventId, string Line);

/// Projects System 2's own ledger onto designc's registry streams. Pure: the same run gives the
/// same bytes, ts is the source row's ts, and event_id is a hash of the row's content, so a row
/// written twice is the same row (designc dedupes on event_id and flags V5 on a mismatch).
public static partial class RegistryLedgerProjector
{
    public const string By = "factory-s2";
    private const string Pipeline = "pipeline.jsonl";
    private const string Checks = "checks.jsonl";

    /// `limits`: the run's task limits; a task's end (and so its cause and trace) is replayed with them, as a resume does.
    public static IReadOnlyList<RegistryEvent> Project(IReadOnlyList<LedgerEvent> run, HandoverRef handover, Limits limits, Func<IReadOnlyList<LedgerEvent>, RunExplanation>? explain = null)
    {
        var rows = new List<(DateTimeOffset Ts, RegistryEvent Row)>();
        var traces = TraceReader.Read(run, limits).ToDictionary(t => t.Task);
        rows.AddRange(Attempts(run, handover, explain ?? RunExplainer.Explain));
        rows.AddRange(Tasks(run, handover, traces, limits));
        rows.AddRange(Traces(run, traces));
        rows.AddRange(AsBuiltEdges(run));
        foreach (var e in run)
        {
            if (e.Kind == LedgerKinds.NeedsDecision && NeedsDecision(e) is { } nd) rows.Add((e.Ts, nd));
            else if (e.Kind == LedgerKinds.Verify && e.Decision is not null && Check(e) is { } check) rows.Add((e.Ts, check));
            else if (e.Kind == LedgerKinds.Verify && e.Decision is null && PObserveCheck(e, handover) is { } pobserve) rows.Add((e.Ts, pobserve));
            else if (e.Kind == LedgerKinds.PropertyCheck && PropertyCheck(e) is { } property) rows.Add((e.Ts, property));
        }
        rows.AddRange(AcceptanceFailures(run, handover));
        rows.AddRange(UiResults(run, handover));
        rows.AddRange(UiSkipped(run, handover));
        rows.AddRange(StageVerdicts(run, handover));
        rows.AddRange(Outcomes(run));
        if (HandoverClosed(run, handover) is { } closed) rows.Add(closed);
        // Stable: ties keep source order.
        return rows.OrderBy(r => r.Ts).Select(r => r.Row).ToList();
    }

    /// One row per task: its latest state, turn count and tokens so far, and where it is (progress) for designc's live Build view.
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> Tasks(IReadOnlyList<LedgerEvent> run, HandoverRef handover, IReadOnlyDictionary<string, TaskTrace> traces, Limits limits)
    {
        var groups = run.Where(e => e.TaskId is not null).GroupBy(e => e.TaskId!).ToList();
        var planners = run.Where(e => e.Kind == LedgerKinds.Plan && e.TaskId is null).ToList();
        var shares = PlannerShares(run);
        foreach (var task in groups)
        {
            var last = task.LastOrDefault(e => e.Kind == LedgerKinds.TaskEvent);
            if (last?.Outcome is null) continue;
            var turns = task.Where(e => e.Kind == LedgerKinds.Turn).ToList();
            var (share, ownIn, ownOut) = shares[task.Key];
            yield return (last.Ts, Row(Pipeline, "task", last, w =>
            {
                w.WriteString("task", task.Key);
                var status = Status(last.Outcome);
                w.WriteString("status", status);
                if (traces.TryGetValue(task.Key, out var trace) && TaskRowCause(status, trace.End) is { } cause) w.WriteString("cause", cause);
                // The elements.json id (System/Container/Component) of the task's first element: designc's cost forecast keys on it.
                if (task.LastOrDefault(e => e.Kind == LedgerKinds.TaskEvent && e.Element is not null)?.Element is { } element) w.WriteString("element", element);
                w.WriteNumber("turns", turns.Count);
                w.WriteNumber("tokens_in", turns.Sum(t => t.TokensIn ?? 0) + ownIn);
                w.WriteNumber("tokens_out", turns.Sum(t => t.TokensOut ?? 0) + ownOut);
                if (turns.LastOrDefault(t => t.Model is not null)?.Model is { } tier) w.WriteString("tier", tier);
                WriteUsage(w, turns);
                WriteByRole(w, turns, ownIn, ownOut, share == 0 ? planners.Count : 0);
                w.WriteString("handover", handover.Id);
                w.WriteString("run", last.RunId);
                WriteProgress(w, task.ToList(), last.Outcome, status, traces.TryGetValue(task.Key, out var ended) ? ended : null, limits);
            }));
        }
    }

    /// designc's task `progress`: the task's state (the TaskState case, so it agrees with status), its phase while in flight, the counts
    /// against the run's limits, and when its first event happened. An ended task takes its counts from its trace, as the trace row does.
    /// Best effort: a payload the replay cannot read leaves the counts out, never the row.
    private static void WriteProgress(Utf8JsonWriter w, IReadOnlyList<LedgerEvent> task, string state, string status, TaskTrace? trace, Limits limits)
    {
        TaskProgressView? view = null;
        try { view = Factory.Core.Core.TaskProgress(limits, task.Where(e => e.Kind == LedgerKinds.TaskEvent && e.Payload is not null).Select(e => e.Payload!)); }
        catch (Exception x) when (x is InvalidOperationException or FactoryRejectedException) { }
        w.WriteStartObject("progress");
        w.WriteString("state", state.ToLowerInvariant());
        if (status == "running" && view?.Phase is { } phase) w.WriteString("phase", phase);
        if (trace is not null)
        {
            w.WriteNumber("turns", trace.Actions.Turns);
            w.WriteNumber("verify_attempts", trace.Actions.VerifyAttempts);
            w.WriteNumber("review_rounds", trace.Actions.ReviewRounds);
        }
        else if (view is { HasCounts: true })
        {
            w.WriteNumber("turns", view.Turns);
            w.WriteNumber("verify_attempts", view.VerifyAttempts);
            w.WriteNumber("review_rounds", view.ReviewRounds);
        }
        if (view is { HasCounts: true }) w.WriteNumber("open_findings", view.OpenFindings);
        w.WriteNumber("max_turns", limits.MaxTurns);
        w.WriteNumber("max_verify_attempts", limits.MaxVerifyAttempts);
        w.WriteNumber("max_review_rounds", Factory.Core.Core.MaxReviewRounds);
        w.WriteNumber("started", task[0].Ts.ToUnixTimeMilliseconds());
        w.WriteEndObject();
    }

    /// designc's `trace`: one per ended task (a blocked one too; the latest per run and task wins), at the task's last state change.
    /// bundle_id is null until tasks get a context bundle; what the task did goes under payload.actions (not in designc's shape).
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> Traces(IReadOnlyList<LedgerEvent> run, IReadOnlyDictionary<string, TaskTrace> traces)
    {
        foreach (var t in traces.Values)
        {
            var last = run.Last(e => e.TaskId == t.Task && e.Kind == LedgerKinds.TaskEvent);
            yield return (last.Ts, Row(Pipeline, "trace", last, w =>
            {
                w.WriteString("run", t.Run);
                w.WriteString("task", t.Task);
                w.WriteString("outcome", t.End.Outcome.IsTracePassed ? "passed" : t.End.Outcome.IsTraceFailed ? "failed" : "blocked");
                if (OptionModule.IsSome(t.End.Cause)) w.WriteString("cause", Factory.Core.Core.CauseToLedger(t.End.Cause.Value));
                if (OptionModule.IsSome(t.BundleId)) w.WriteString("bundle_id", t.BundleId.Value); else w.WriteNull("bundle_id");
                w.WriteStartArray("models");
                foreach (var m in t.Models) w.WriteStringValue(m);
                w.WriteEndArray();
                w.WriteStartArray("procedures");
                foreach (var p in t.Procedures)
                {
                    w.WriteStartObject();
                    w.WriteString("id", p.Id);
                    w.WriteString("version", p.Version);
                    w.WriteString("hash", p.Hash);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteNumber("tokens_in", t.TokensIn);
                w.WriteNumber("tokens_out", t.TokensOut);
                if (OptionModule.IsSome(t.TraceId)) w.WriteString("trace_id", t.TraceId.Value);
                if (OptionModule.IsSome(t.Jira)) w.WriteString("jira", t.Jira.Value);
            }, p =>
            {
                p.WriteStartObject("actions");
                p.WriteNumber("turns", t.Actions.Turns);
                p.WriteNumber("tool_calls", t.Actions.ToolCalls);
                p.WriteNumber("verify_attempts", t.Actions.VerifyAttempts);
                p.WriteNumber("review_rounds", t.Actions.ReviewRounds);
                p.WriteNumber("scope_reverts", t.Actions.ScopeReverts);
                p.WriteEndObject();
            }));
        }
    }

    /// The cause a task row may carry: designc pairs stalled and abandoned with failed, parked with blocked and a failed gate
    /// with either. A task parked after its review rounds ran out projects as running, so its cause stays on the trace only.
    public static string? TaskRowCause(string status, TaskEnd end)
    {
        if (!OptionModule.IsSome(end.Cause)) return null;
        var cause = Factory.Core.Core.CauseToLedger(end.Cause.Value);
        var fits = end.Cause.Value switch
        {
            { IsStalled: true } or { IsAbandoned: true } => status == "failed",
            { IsParked: true } => status == "blocked",
            _ => status is "failed" or "blocked",
        };
        return fits ? cause : null;
    }

    /// The planner works before any task exists: its run-level rows have no task, so they are shared over the tasks
    /// that have a task row, in first-seen order (the first takes the remainder). The trace counts tokens the same way.
    internal static IReadOnlyDictionary<string, (int Index, long In, long Out)> PlannerShares(IReadOnlyList<LedgerEvent> run)
    {
        var planners = run.Where(e => e.Kind == LedgerKinds.Plan && e.TaskId is null).ToList();
        long planIn = planners.Sum(e => e.TokensIn ?? 0), planOut = planners.Sum(e => e.TokensOut ?? 0);
        var tasks = run.Where(e => e.TaskId is not null).GroupBy(e => e.TaskId!)
            .Where(g => g.LastOrDefault(e => e.Kind == LedgerKinds.TaskEvent)?.Outcome is not null).Select(g => g.Key).ToList();
        var shares = new Dictionary<string, (int, long, long)>();
        for (var i = 0; i < tasks.Count; i++)
            shares[tasks[i]] = (i, planIn / tasks.Count + (i == 0 ? planIn % tasks.Count : 0), planOut / tasks.Count + (i == 0 ? planOut % tasks.Count : 0));
        return shares;
    }

    /// designc's task `usage`: one entry per tier and model, in the order first used, with cache_read and cache_write when any turn had them. A turn row with no model_id
    /// (logged before it existed, or a client that does not name its model) is named by its tier.
    private static void WriteUsage(Utf8JsonWriter w, IReadOnlyList<LedgerEvent> turns)
    {
        var groups = turns.Where(t => t.Model is not null)
            .GroupBy(t => (Tier: t.Model!, ModelId: ModelIdOf(t) ?? t.Model!)).ToList();
        if (groups.Count == 0) return;
        w.WriteStartArray("usage");
        foreach (var g in groups)
        {
            w.WriteStartObject();
            w.WriteString("model", g.Key.ModelId);
            w.WriteString("tier", g.Key.Tier);
            w.WriteNumber("turns", g.Count());
            w.WriteNumber("tokens_in", g.Sum(t => t.TokensIn ?? 0));
            w.WriteNumber("tokens_out", g.Sum(t => t.TokensOut ?? 0));
            long read = g.Sum(t => PayloadCount(t, "cache_read")), write = g.Sum(t => PayloadCount(t, "cache_write"));
            if (read + write > 0)
            {
                w.WriteNumber("cache_read", read);
                w.WriteNumber("cache_write", write);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// designc's task `by_role`: tokens per role, in the order first seen. A turn names its role in its payload; a task-planner turn is known by its stage.
    /// The planner's share of the run (see Tasks) is its own entry, its turns counted once on the first task.
    private static void WriteByRole(Utf8JsonWriter w, IReadOnlyList<LedgerEvent> turns, long planIn, long planOut, int planTurns)
    {
        var groups = turns.GroupBy(RoleOf).ToList();
        var hasPlanner = planIn + planOut > 0;
        if (groups.Count == 0 && !hasPlanner) return;
        w.WriteStartArray("by_role");
        void Entry(string role, int count, long tin, long tout, int cold = 0)
        {
            w.WriteStartObject();
            w.WriteString("role", role);
            w.WriteNumber("turns", count);
            w.WriteNumber("tokens_in", tin);
            w.WriteNumber("tokens_out", tout);
            if (cold > 0) w.WriteNumber("cold", cold);
            w.WriteEndObject();
        }
        if (hasPlanner) Entry(Roles.Planner, planTurns, planIn, planOut);
        foreach (var g in groups) Entry(g.Key, g.Count(), g.Sum(t => t.TokensIn ?? 0), g.Sum(t => t.TokensOut ?? 0), g.Count(IsCold));
        w.WriteEndArray();
    }

    /// Reads one value out of a turn's payload object; `fallback` when there is no payload, it is not an object, or it is not JSON.
    private static T FromPayload<T>(LedgerEvent turn, Func<JsonElement, T> pick, T fallback)
    {
        if (turn.Payload is null) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(turn.Payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? pick(doc.RootElement) : fallback;
        }
        catch (JsonException) { return fallback; }
    }

    private static bool IsCold(LedgerEvent turn) =>
        FromPayload(turn, p => p.TryGetProperty("cold", out var c) && c.ValueKind == JsonValueKind.True, false);

    private static string RoleOf(LedgerEvent turn) =>
        FromPayload<string?>(turn, p => p.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 } role ? role : null, null)
        ?? (turn.Stage == "task_plan" ? Roles.TaskPlanner : turn.Stage);

    private static long PayloadCount(LedgerEvent turn, string name) =>
        FromPayload(turn, p => p.TryGetProperty(name, out var n) && n.TryGetInt64(out var v) && v > 0 ? v : 0L, 0L);

    private static string? ModelIdOf(LedgerEvent turn) =>
        FromPayload<string?>(turn, p => p.TryGetProperty("model_id", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } id ? id : null, null);

    /// One run_started per attempt and one run_ended per attempt that ended: at Finalize (a Run row with no
    /// task; a task's Run row is a rerun) or without it (RunAborted).
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> Attempts(IReadOnlyList<LedgerEvent> run, HandoverRef handover, Func<IReadOnlyList<LedgerEvent>, RunExplanation> explain)
    {
        var seen = 0;
        LedgerEvent? lastCheckpoint = null; // the checkpoint row is written just before the run ends on it
        string? registryPr = null;          // the registry PR the run builds from, for code_merged
        foreach (var e in run)
        {
            seen++;
            if (e.Kind == LedgerKinds.Checkpoint) lastCheckpoint = e;
            else if (e.Kind is LedgerKinds.RegistryApproved or LedgerKinds.RegistryReapproved && e.Payload is not null && TryParse(e.Payload) is { } approved)
            {
                using (approved) if (Prop(approved.RootElement, "pr") is { ValueKind: JsonValueKind.String } pr) registryPr = pr.GetString();
            }
            if (e.Kind == LedgerKinds.Merge && e.Outcome == "code_merged" && e.Payload is not null && TryParse(e.Payload) is { } merged)
            {
                using (merged)
                    if (Prop(merged.RootElement, "code") is { ValueKind: JsonValueKind.Object } code && Prop(code, "pr") is { ValueKind: JsonValueKind.String } codePr && codePr.GetString() is { Length: > 0 } cpr)
                    {
                        var regCommit = Prop(merged.RootElement, "registry_commit") is { ValueKind: JsonValueKind.String } rc && rc.GetString() is { Length: > 0 } c ? c : null;
                        var rpr = registryPr;
                        yield return (e.Ts, Row(Pipeline, "code_merged", e, w =>
                        {
                            w.WriteString("run", e.RunId);
                            w.WriteString("handover", handover.Id);
                            w.WriteString("code_pr", cpr);
                            if (rpr is not null) w.WriteString("registry_pr", rpr);
                            if (regCommit is not null) w.WriteString("registry_commit", regCommit);
                        }));
                    }
            }
            else if (e.Kind == LedgerKinds.RunStarted)
                yield return (e.Ts, Row(Pipeline, "run_started", e, w =>
                {
                    w.WriteString("run", e.RunId);
                    w.WriteString("handover", handover.Id);
                    if (ResumeArgsOf(e) is { Count: > 0 } resume)
                    {
                        w.WriteStartObject("resume");
                        w.WriteStartArray("args");
                        foreach (var a in resume) w.WriteStringValue(a);
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                }));
            else if (e.Kind == LedgerKinds.RunStage && e.Outcome is { Length: > 0 } stage)
            {
                var p = e.Payload is null ? null : TryParse(e.Payload);
                var detail = p is null ? null : Prop(p.RootElement, "detail");
                var index = p is null ? null : Prop(p.RootElement, "index");
                var total = p is null ? null : Prop(p.RootElement, "total");
                yield return (e.Ts, Row(Pipeline, "run_stage", e, w =>
                {
                    w.WriteString("run", e.RunId);
                    w.WriteString("handover", handover.Id);
                    w.WriteString("stage", stage);
                    if (detail is { ValueKind: JsonValueKind.String } d) w.WriteString("detail", d.GetString());
                    if (index is { ValueKind: JsonValueKind.Number } i && i.TryGetInt32(out var iv)) w.WriteNumber("index", iv);
                    if (total is { ValueKind: JsonValueKind.Number } t && t.TryGetInt32(out var tv)) w.WriteNumber("total", tv);
                }));
                p?.Dispose();
            }
            else if ((e.Kind == LedgerKinds.Run && e.TaskId is null || e.Kind == LedgerKinds.RunAborted) && e.Outcome is { } s2Status)
            {
                var (status, reason) = RunEnd(s2Status, e.Payload is null ? null : DetailOf(e.Payload));
                // A parked change run says why as fields, taken from the checkpoint row itself (never from the reason text).
                var cp = s2Status is "checkpoint" or "checkpoint_drift" && lastCheckpoint?.Payload is not null ? CheckpointOf(lastCheckpoint) : null;
                // Why it ended, from the rows up to and including this one (a later resume must not change this row's id). Never fails the projection.
                var explanation = status == "succeeded" ? null : ExplanationOf(run, seen, explain);
                yield return (e.Ts, Row(Pipeline, "run_ended", e, w =>
                {
                    w.WriteString("run", e.RunId);
                    w.WriteString("handover", handover.Id);
                    w.WriteString("status", status);
                    if (reason is not null) w.WriteString("reason", reason);
                    if (cp is { } c)
                    {
                        w.WriteStartObject("checkpoint");
                        w.WriteString("kind", c.Kind);
                        if (c.Unit is not null) w.WriteString("unit", c.Unit);
                        if (c.Findings is not null) w.WriteString("findings", c.Findings);
                        w.WriteEndObject();
                    }
                }, explanation is null ? null : w =>
                {
                    w.WritePropertyName("explanation");
                    w.WriteRawValue(explanation);
                }));
            }
        }
    }

    /// The registry form of the run's explanation, or null when it cannot be built: a failure here never costs the run its end row.
    private static string? ExplanationOf(IReadOnlyList<LedgerEvent> run, int upTo, Func<IReadOnlyList<LedgerEvent>, RunExplanation> explain)
    {
        try { return RunExplainer.ForRow(explain([.. run.Take(upTo)])); }
        catch (Exception) { return null; }
    }

    /// The `run` command line the run start row recorded (payload {resume:{args}}), so designc can show the whole resume command. Null on an older row.
    private static List<string>? ResumeArgsOf(LedgerEvent row)
    {
        if (row.Payload is null || TryParse(row.Payload) is not { } doc) return null;
        using (doc)
        {
            if (Prop(doc.RootElement, "resume") is not { ValueKind: JsonValueKind.Object } r || Prop(r, "args") is not { ValueKind: JsonValueKind.Array } a) return null;
            var args = a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
            return args.Count == a.GetArrayLength() ? args : null;
        }
    }

    /// designc's run_ended `checkpoint` from the run ledger's checkpoint row: outcome = kind (unit|full_check|drift|replan), payload {unit?, findings}.
    private static (string Kind, string? Unit, string? Findings)? CheckpointOf(LedgerEvent row)
    {
        if (row.Outcome is not ("unit" or "full_check" or "drift" or "replan")) return null;
        using var doc = TryParse(row.Payload!);
        if (doc is null) return null;
        string? Text(string name) => Prop(doc.RootElement, name) is { ValueKind: JsonValueKind.String } v && v.GetString() is { Length: > 0 } t ? t : null;
        return (row.Outcome, Text("unit"), Text("findings"));
    }

    /// An S2 run status -> designc's run_ended status and reason (required unless succeeded).
    private static (string Status, string? Reason) RunEnd(string s2Status, string? detail) => s2Status switch
    {
        "merged" or "auto_merge_enabled" or "ready_for_review" => ("succeeded", null),
        "parked" or "cancelled" => (s2Status, string.IsNullOrWhiteSpace(detail) ? s2Status : detail),
        "checkpoint" or "checkpoint_drift" => ("parked", string.IsNullOrWhiteSpace(detail) ? s2Status : detail), // designc knows a parked run; the reason says why
        _ => ("failed", string.IsNullOrWhiteSpace(detail) ? s2Status : $"{s2Status}: {detail}"),
    };

    private static string? DetailOf(string payload)
    {
        using var doc = TryParse(payload);
        return doc is null ? null : Prop(doc.RootElement, "detail")?.GetString();
    }

    /// A payload that is not JSON projects as if it had no fields, the way the turn readers treat it.
    private static JsonDocument? TryParse(string payload)
    {
        try { return JsonDocument.Parse(payload); }
        catch (JsonException) { return null; }
    }

    /// Debt the fitness ratchet let through: one row per element pair the code crosses with no relationship in the model,
    /// at its first sighting in the run (every verify attempt logs it again).
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> AsBuiltEdges(IReadOnlyList<LedgerEvent> run)
    {
        var seen = new HashSet<(string, string)>();
        foreach (var e in run.Where(e => e.Kind == LedgerKinds.AsBuiltEdge && e.Payload is not null))
        {
            using var doc = TryParse(e.Payload!);
            if (doc is null) continue;
            if (Prop(doc.RootElement, "from")?.GetString() is not { } from || Prop(doc.RootElement, "to")?.GetString() is not { } to) continue;
            if (!seen.Add((from, to))) continue;
            yield return (e.Ts, Row(Pipeline, "asbuilt_edge", e, w =>
            {
                w.WriteString("from", from);
                w.WriteString("to", to);
            }));
        }
    }

    /// A failing acceptance spec, one row per (ac, element, commit). designc keys it on the work item, so a
    /// run whose handover names none projects nothing: the failure stays in S2's own ledger.
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> AcceptanceFailures(IReadOnlyList<LedgerEvent> run, HandoverRef handover)
    {
        if (handover.WorkItem is not { } item) yield break;
        var seen = new HashSet<(string, string, string)>();
        foreach (var e in run.Where(e => e.Kind == LedgerKinds.UiAcceptanceFailed && e.Payload is not null && e.Element is not null))
        {
            using var doc = TryParse(e.Payload!);
            if (doc is null) continue;
            if (Prop(doc.RootElement, "ac")?.GetString() is not { } ac || Prop(doc.RootElement, "commit")?.GetString() is not { } commit) continue;
            if (!seen.Add((ac, e.Element!, commit))) continue;
            yield return (e.Ts, Row(Pipeline, "ui_acceptance_failed", e, w =>
            {
                w.WriteString("ac", ac);
                w.WriteString("element", e.Element);
                w.WriteString("task", item);
                w.WriteString("commit", commit);
            }));
        }
    }

    /// `ui_result`: one screen's verdict on one commit. A repeat for the same (screen, commit) is a re-check: the latest wins.
    /// A row with no screen or commit says nothing designc could key on, so it stays in S2's own ledger.
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> UiResults(IReadOnlyList<LedgerEvent> run, HandoverRef handover)
    {
        var latest = new Dictionary<(string, string), (LedgerEvent E, string Outcome)>();
        foreach (var e in run.Where(e => e.Kind == LedgerKinds.UiResult && e.Payload is not null))
        {
            using var doc = TryParse(e.Payload!);
            if (doc is null) continue;
            if (Prop(doc.RootElement, "screen")?.GetString() is not { Length: > 0 } screen || Prop(doc.RootElement, "commit")?.GetString() is not { Length: > 0 } commit) continue;
            var outcome = Prop(doc.RootElement, "outcome")?.GetString();
            if (outcome is not ("pass" or "fail" or "could_not_run")) continue;
            latest[(screen, commit)] = (e, outcome);
        }
        foreach (var ((screen, commit), (e, outcome)) in latest)
            yield return (e.Ts, Row(Pipeline, "ui_result", e, w =>
            {
                w.WriteString("screen", screen);
                w.WriteString("commit", commit);
                w.WriteString("outcome", outcome);
                if (handover.WorkItem is { } item) w.WriteString("item", item);
            }));
    }

    /// `ui_skipped {elements, reason}`: in-scope UI elements no `ui:` check ran for, because the handover had no screen for them. One row per run.
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> UiSkipped(IReadOnlyList<LedgerEvent> run, HandoverRef handover)
    {
        var e = run.FirstOrDefault(e => e.Kind == LedgerKinds.UiSkipped && e.Payload is not null);
        if (e is null) yield break;
        using var doc = TryParse(e.Payload!);
        if (doc is null || Prop(doc.RootElement, "elements") is not { ValueKind: JsonValueKind.Array } list) yield break;
        var elements = list.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(s => s.Length > 0).ToList();
        if (elements.Count == 0) yield break;
        yield return (e.Ts, Row(Pipeline, "ui_skipped", e, w =>
        {
            w.WriteStartArray("elements");
            foreach (var el in elements) w.WriteStringValue(el);
            w.WriteEndArray();
            w.WriteString("reason", Prop(doc.RootElement, "reason")?.GetString() is { Length: > 0 } reason ? reason : "no_contract");
            if (handover.WorkItem is { } item) w.WriteString("item", item);
        }));
    }

    /// Run ends that are a verdict on the work, and the evidence kind designc's `outcome.ref` names. Other failed ends
    /// (a rejected plan, a crash, qa_unrunnable) say nothing about the code, so they stay run_ended only.
    private static readonly Dictionary<string, string> RunVerdicts = new()
    {
        ["integration_failed"] = "integration",
        ["integration_unrunnable"] = "integration",
        ["qa_failed"] = "qa",
    };

    /// designc's `outcome`: a verdict that arrives after a task's trace. A CI failure reported with `ci-report` names its
    /// task and check; an integration or QA failure at Finalize is on the whole run (ref id: the run, whose ledger holds the evidence).
    private static IEnumerable<(DateTimeOffset, RegistryEvent)> Outcomes(IReadOnlyList<LedgerEvent> run)
    {
        foreach (var e in run)
        {
            if (e.Kind == LedgerKinds.CiFailed && e.TaskId is not null && e.Payload is not null)
            {
                using var doc = TryParse(e.Payload);
                if (doc is null || Prop(doc.RootElement, "check")?.GetString() is not { Length: > 0 } check) continue;
                var commit = Prop(doc.RootElement, "commit") is { ValueKind: JsonValueKind.String } c && c.GetString() is { Length: > 0 } sha ? sha : null;
                yield return (e.Ts, OutcomeRow(e, "ci_failed", "ci", check, e.TaskId, commit));
            }
            else if (e.Kind == LedgerKinds.Run && e.TaskId is null && e.Outcome is { } status && RunVerdicts.TryGetValue(status, out var refKind))
                yield return (e.Ts, OutcomeRow(e, status, refKind, e.RunId, null, null));
        }
    }

    private static RegistryEvent OutcomeRow(LedgerEvent e, string cause, string refKind, string refId, string? task, string? commit) =>
        Row(Pipeline, "outcome", e, w =>
        {
            w.WriteString("run", e.RunId);
            if (task is not null) w.WriteString("task", task);
            w.WriteString("cause", cause);
            w.WriteStartObject("ref");
            w.WriteString("kind", refKind);
            w.WriteString("id", refId);
            w.WriteEndObject();
            if (commit is not null) w.WriteString("commit", commit);
        });

    /// Run statuses that end the run for good. "parked" waits on a needs-decision and "error" is
    /// the host failing; both resume under the same run id, so the handover stays open. So does
    /// "ready_for_review" until `factory-s2 close` records the person's merge (a Merge row, stage "close").
    private static readonly string[] Merged = ["merged", "auto_merge_enabled"];

    private static (DateTimeOffset, RegistryEvent)? HandoverClosed(IReadOnlyList<LedgerEvent> run, HandoverRef handover)
    {
        var finished = run.LastOrDefault(e => e.Kind == LedgerKinds.Run);
        if (finished?.Outcome == "ready_for_review")
            finished = run.SkipWhile(e => e != finished).FirstOrDefault(e => e is { Kind: LedgerKinds.Merge, Stage: "close", Outcome: "merged" });
        // Only a merge ends a handover: any other end can be resumed with --run-id, and abandoning is a person's call in designc.
        if (finished?.Outcome is null || !Merged.Contains(finished.Outcome)) return null;
        var results = run
            .Where(e => e.Kind == LedgerKinds.Verify && e.Decision is not null && e.Payload is not null)
            .Select(e => (e, Command: CommandOf(e.Payload!)))
            .Where(x => x.Command is not null)
            .Select(x => new CheckResult(DecisionId.NewDecisionId(x.e.Decision!), x.Command!, x.e.Outcome == "passed"));
        var outcome = HandoverClosure.outcome(ListModule.OfSeq(handover.Decisions), true, ListModule.OfSeq(results));
        return (finished.Ts, Row("designc.jsonl", "handover_closed", finished, w =>
        {
            w.WriteString("handover", handover.Id);
            w.WriteString("outcome", outcome.IsDelivered ? "delivered" : "abandoned");
        }));
    }

    private static string? CommandOf(string payload)
    {
        using var doc = TryParse(payload);
        return doc is null ? null : Prop(doc.RootElement, "command")?.GetString();
    }

    /// TaskState case name -> designc task status.
    private static string Status(string state) => state switch
    {
        "Passed" => "passed",
        "Failed" => "failed",
        "Blocked" => "blocked",
        "Ready" or "Running" or "Verifying" or "Reviewing" => "running",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "not a TaskState case"),
    };

    /// Only needs-decisions that carry a registry id (ND-xxxx) are projected.
    private static RegistryEvent? NeedsDecision(LedgerEvent e)
    {
        if (e.Payload is null) return null;
        using var doc = TryParse(e.Payload);
        if (doc is null) return null;
        var p = doc.RootElement;
        if (Prop(p, "id")?.GetString() is not { } id || Prop(p, "question")?.GetString() is not { } question) return null;
        var element = Prop(p, "elements") is { ValueKind: JsonValueKind.Array } els && els.GetArrayLength() > 0 ? els[0].GetString() : e.Element;
        return Row(Pipeline, "needs_decision", e, w =>
        {
            w.WriteString("id", id);
            w.WriteString("question", question);
            w.WriteString("status", e.Outcome == "resolved" ? "resolved" : "open");
            if (e.TaskId is not null) w.WriteString("task", e.TaskId);
            if (element is not null) w.WriteString("element", element);
        }, w =>
        {
            // The options the agent offered; designc's resolution names one in payload.option.
            if (Prop(p, "options") is not { ValueKind: JsonValueKind.Array } options || options.GetArrayLength() == 0) return;
            w.WriteStartArray("options");
            foreach (var o in options.EnumerateArray())
            {
                w.WriteStartObject();
                foreach (var field in new[] { "id", "summary", "consequence" })
                    w.WriteString(field, Prop(o, field)?.GetString());
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (Prop(p, "recommended")?.GetString() is { } recommended) w.WriteString("recommended", recommended);
        });
    }

    private static RegistryEvent? Check(LedgerEvent e)
    {
        if (e.Payload is null || CommandOf(e.Payload) is not { } command) return null;
        using var doc = TryParse(e.Payload);
        if (doc is null) return null;
        var p = doc.RootElement;
        return Row(Checks, "check", e, w =>
        {
            w.WriteString("decision", e.Decision);
            w.WriteString("check", command);
            w.WriteString("outcome", e.Outcome == "passed" ? "pass" : "fail");
            w.WriteString("source", "pipeline");
            if (Prop(p, "ms") is { ValueKind: JsonValueKind.Number } ms) w.WriteNumber("ms", ms.GetInt64());
            if (Prop(p, "exitCode") is { ValueKind: JsonValueKind.Number } code) w.WriteNumber("exit_code", code.GetInt32());
        });
    }

    /// One PObserve spec's run (a Verify row tagged with `spec`, no decision) as designc's `check` with criterion `pobserve/<Spec>`
    /// (designc docs/p-conformance.md, renderer/pobserve.js checkFields). exit_code is pobserve-check's own: 0 holds, 2 violation,
    /// 4 malformed log line, anything else could not run. A row without a spec or command is not a PObserve row and writes nothing.
    private static RegistryEvent? PObserveCheck(LedgerEvent e, HandoverRef handover)
    {
        if (e.Payload is null) return null;
        using var doc = TryParse(e.Payload);
        if (doc is null) return null;
        var p = doc.RootElement;
        if (Prop(p, "spec")?.GetString() is not { Length: > 0 } spec || Prop(p, "command")?.GetString() is not { Length: > 0 } command) return null;
        var code = Prop(p, "exitCode") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var c) ? c : 1;
        var (verdict, why) = code switch
        {
            0 => ("pass", null),
            2 => ("violation", "the logs break the spec"),
            4 => ("malformed", "an event line in the logs is malformed"),
            _ => ("error", "pobserve-check could not run"),
        };
        return Row(Checks, "check", e, w =>
        {
            w.WriteString("criterion", "pobserve/" + spec);
            w.WriteString("check", command);
            w.WriteString("outcome", verdict == "pass" ? "pass" : "fail");
            w.WriteString("source", "pipeline");
            w.WriteNumber("exit_code", code);
            if (Prop(p, "ms") is { ValueKind: JsonValueKind.Number } ms) w.WriteNumber("ms", ms.GetInt64());
            if (why is not null) w.WriteString("reason", $"{verdict}: {why}");
        }, w =>
        {
            w.WriteString("spec", spec);
            w.WriteString("handover", handover.Id);
            w.WriteString("verdict", verdict);
            if (Prop(p, "logs")?.GetString() is { Length: > 0 } logs) w.WriteString("logs", logs);
        });
    }

    /// A generated property test's result as designc's element check: `{element, property, proof: code, commit}` and the command that ran it.
    /// Only a pass or a fail is evidence (designc's `outcome` has no third value), so a could_not_run, or a row without the commit it ran at,
    /// writes nothing. A fail carries the exit code, or the reason when the runner gave none (designc's `fail_needs_evidence`).
    private static RegistryEvent? PropertyCheck(LedgerEvent e)
    {
        if (e.Element is null || e.Payload is null || e.Outcome is not ("passed" or "failed")) return null;
        using var doc = TryParse(e.Payload);
        if (doc is null) return null;
        var p = doc.RootElement;
        if (Prop(p, "property")?.GetString() is not { Length: > 0 } property || Prop(p, "commit")?.GetString() is not { Length: > 0 } commit
            || Prop(p, "command")?.GetString() is not { Length: > 0 } command) return null;
        var passed = e.Outcome == "passed";
        return Row(Checks, "check", e, w =>
        {
            w.WriteString("element", e.Element);
            w.WriteString("property", property);
            w.WriteString("proof", "code");
            WriteRel(w, p);
            w.WriteString("commit", commit);
            w.WriteString("check", command);
            w.WriteString("outcome", passed ? "pass" : "fail");
            w.WriteString("source", "pipeline");
            var hasCode = Prop(p, "exitCode") is { ValueKind: JsonValueKind.Number };
            if (hasCode) w.WriteNumber("exit_code", Prop(p, "exitCode")!.Value.GetInt32());
            if (!passed && !hasCode) w.WriteString("reason", Prop(p, "reason")?.GetString() is { Length: > 0 } reason ? reason : "the generated property test failed");
        }, w =>
        {
            if (Prop(p, "test")?.GetString() is { Length: > 0 } test) w.WriteString("test", test);
            if (Prop(p, "operation")?.GetString() is { Length: > 0 } operation) w.WriteString("operation", operation);
            WriteNote(w, p);
        });
    }

    /// The arrow a retry or timeout check proves (`rel: {from, to}`), absent for an element's own property.
    private static void WriteRel(Utf8JsonWriter w, JsonElement p)
    {
        if (Prop(p, "rel") is not { ValueKind: JsonValueKind.Object } rel || Prop(rel, "from")?.GetString() is not { Length: > 0 } from || Prop(rel, "to")?.GetString() is not { Length: > 0 } to) return;
        w.WriteStartObject("rel");
        w.WriteString("from", from);
        w.WriteString("to", to);
        w.WriteEndObject();
    }

    /// What the proof does not claim (a retry proof counts attempts, not backoff shape), carried so the registry's reader sees it.
    private static void WriteNote(Utf8JsonWriter w, JsonElement p)
    {
        if (Prop(p, "note")?.GetString() is { Length: > 0 } note) w.WriteString("note", note);
    }

    /// Envelope + kind fields in a fixed order, then event_id = hash of everything before it.
    private static RegistryEvent Row(string stream, string kind, LedgerEvent source, Action<Utf8JsonWriter> fields, Action<Utf8JsonWriter>? payload = null)
    {
        string Body(string? eventId)
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                w.WriteString("kind", kind);
                fields(w);
                w.WriteString("by", By);
                w.WriteString("system", source.System);
                // designc's gate loader drops gate kinds carrying any envelope field beyond
                // system/session/task/element/payload, so the run and trace ids go under payload.
                w.WriteStartObject("payload");
                w.WriteString("run_id", source.RunId);
                if (source.TraceId is not null) w.WriteString("trace_id", source.TraceId);
                payload?.Invoke(w);
                w.WriteEndObject();
                w.WriteNumber("schema_version", 1);
                w.WriteNumber("ts", source.Ts.ToUnixTimeMilliseconds());
                if (eventId is not null) w.WriteString("event_id", eventId);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        var id = "s2-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Body(null))))[..32];
        return new RegistryEvent(stream, id, Body(id));
    }

    private static JsonElement? Prop(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }
}

/// Appends projected rows to {registry}/ledger/{stream}, skipping event_ids the stream already has.
public static class RegistryLedgerWriter
{
    public static async Task AppendAsync(string registryPath, IEnumerable<RegistryEvent> events, CancellationToken ct)
    {
        foreach (var stream in events.GroupBy(e => e.Stream))
        {
            var path = Path.Combine(registryPath, "ledger", stream.Key);
            var seen = await EventIdsAsync(path, ct);
            var lines = stream.Where(e => seen.Add(e.EventId)).Select(e => e.Line + "\n").ToList();
            if (lines.Count == 0) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var prefix = File.Exists(path) && new FileInfo(path).Length > 0 && !(await File.ReadAllTextAsync(path, ct)).EndsWith('\n') ? "\n" : "";
            await File.AppendAllTextAsync(path, prefix + string.Concat(lines), ct);
        }
    }

    private static async Task<HashSet<string>> EventIdsAsync(string path, CancellationToken ct)
    {
        var ids = new HashSet<string>();
        if (!File.Exists(path)) return ids;
        foreach (var line in await File.ReadAllLinesAsync(path, ct))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("event_id", out var id) && id.GetString() is { } s) ids.Add(s);
            }
            catch (JsonException) { } // designc owns the stream's validity; an unreadable row is not ours to judge
        }
        return ids;
    }
}
