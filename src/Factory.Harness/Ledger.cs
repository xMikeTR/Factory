using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Factory.Harness;

/// One row of the shared ledger. Same shape as sql/ledger.sql so the JSONL file and the
/// Postgres table are interchangeable. Payload is the full JSON detail for the event.
public sealed record LedgerEvent(
    string RunId,
    string System,
    string Stage,
    string Kind,
    string? TaskId = null,
    string? TeamId = null,
    string? Requirement = null,
    string? Element = null,
    string? Decision = null,
    string? Code = null,
    string? Severity = null,
    string? Outcome = null,
    string? Model = null,
    long? TokensIn = null,
    long? TokensOut = null,
    decimal? Cost = null,
    string? Payload = null)
{
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;
    public string? TraceId { get; init; } = Activity.Current?.TraceId.ToString();
}

/// Kinds used by System 2. System 4 queries on these, so treat them as a contract.
public static class LedgerKinds
{
    public const string Plan = "plan";              // planner attempt, validator verdict
    public const string Probe = "probe";            // stage probe, outcome judged|skipped, payload = probe.json (factory.probe/1) or {reason}: the baseline probe before planning (FACTORY_PROBE=1). Run ledger only: not in RegistryStreams
    public const string AcceptanceBaseline = "acceptance_baseline"; // stage acceptance_baseline, outcome recorded|unknown (the visible frozen specs run once on the untouched base; payload {ms, tests, reason?}) or compared|unknown (at integration verify; payload {lines, warned, still_works}). Never blocks. Run ledger only: not in RegistryStreams
    public const string Dispatch = "dispatch";
    public const string UiMachineFile = "ui_machine_file"; // stage dispatch, outcome generated|skipped, payload {screen, file, reason}, one row per page screen with a machine: whether the Factory wrote its state machine file, or why it left the page as it was
    public const string AcceptanceReplaced = "acceptance_replaced"; // stage dispatch, outcome replaced, payload {paths, reason}: frozen acceptance specs an earlier Factory run seeded, replaced with this run's version (git history showed the Factory wrote exactly those bytes)
    public const string TaskEvent = "task";         // payload = encoded F# TaskEvent; replayed on resume
    public const string Turn = "turn";              // one agent turn: model, tokens, tool calls
    public const string ToolCall = "tool_call";     // the one outcome row per call: allowed|denied|failed|capped|refusal_capped|repeat_capped|exempt_capped, payload {tool, args, args_sha256, reason, answer?, call_id? (on the allowed path: matches the tool_decision row), policy? {file, source, hash, rule, engine}: the policy that decided, carried on every row of an agent call except the budget caps (which no policy decided; absent when no policy decided, e.g. an unknown role)}. args_sha256 is CanonicalArgs.Sha256; the Jira gate's row carries policy too
    public const string ToolDecision = "tool_decision"; // stage S2, outcome allowed, payload {call_id, tool, args, args_sha256, reason, policy? {file, source, hash, rule, engine}: the policy file (hash = sha256 of its bytes as loaded), matched rule and engine that allowed it}: written BEFORE an allowed call runs (policy allowed it and the turn budget admitted it); if it cannot be appended the tool does not run. The outcome stays in the single tool_call row with the same call_id. Run ledger only: not in RegistryStreams
    public const string ModelText = "model_text";   // outcome no_tool_calls|truncated|unreadable, payload {chars, reply (first 500 chars), truncated, and for unreadable: retried, recovered}: a claude-code model call offered tools and answered without calling one. Run ledger only
    public const string Route = "route";            // task + payload {role, size, risk, ladder: {tier: modelId}, warnings}: the catalog ladder a (task, role) pair was routed to at run start (FACTORY_ROUTING=catalog). Run ledger only: not in RegistryStreams
    public const string Configurator = "configurator"; // routing decision before a turn: kind, tier, reason
    public const string Verify = "verify";
    public const string DecisionBound = "decision_bound"; // task + payload {decision, note}: the designer's answer as the task loop bound it; a restarted loop puts it back in the brief. Run ledger only: not projected
    public const string NeedsDecision = "needs_decision";
    public const string ScopeViolation = "scope_violation";
    public const string Review = "review";          // one review round: outcome, findings kept and dropped, independence
    public const string Merge = "merge";
    public const string ManualCheck = "manual_check"; // task + payload {check, by, outcome: done|deferred, note}: a person recorded a manual check (factory-s2 verify)
    public const string AsBuiltEdge = "asbuilt_edge"; // payload {from, to}: an element pair the code crosses with no relationship in the model (debt)
    public const string TokenLintViolation = "token_lint_violation"; // task + payload {file, line, rule, text}: a raw value where a design token belongs
    public const string UiAcceptanceFailed = "ui_acceptance_failed"; // element + payload {ac, spec, commit, trace}: a frozen Playwright spec failed on this task's element
    public const string UiCheckFailed = "ui_check_failed"; // task + element + payload {screen, state?, placement?, kind, detail?, commit, feedback?, images?}: the ui: check failed on this task's page; feedback = the diff and step text the repair brief carries, images = diff pictures kept under evidence/ui/
    public const string UiResult = "ui_result"; // outcome pass|fail|could_not_run + payload {screen, commit, outcome}: one screen's ui: verdict on the integration commit
    public const string HoldoutFailed = "holdout_failed"; // task + element + payload {screen, state} (UI holdout) or {screen, criterion, state} (acceptance holdout): a holdout the visible checks did not catch. Never trees, steps, data or a trace path. Run ledger only
    public const string CiFailed = "ci_failed";     // task + payload {check, log, files, commit}: CI failed after the run ended (factory-s2 ci-report); a repair run reads it
    public const string Diagnosis = "diagnosis";    // task + payload {finding}: the s2-diagnosis agent's explanation of a failed frozen spec, folded into the repair brief
    public const string Reproduction = "reproduction"; // payload {report, steps}: the s2-repro agent's steps for a reported escape; intake still needs a failing spec
    public const string UxScreenshots = "ux_screenshots"; // payload {command, shots:[{element,state,breakpoint,path}]}: freeze-time screenshots taken for one human review
    public const string UxJudge = "ux_judge";       // element + payload {state, breakpoint, hierarchy, clarity, consistency, note}: a gradient; outcome is always "gradient", never a gate
    public const string Context = "context";        // task + payload {role, source, bundle_id, procedures:[{id,version,hash}]} or {role, source, missed}: the context bundle the task was given, or why none
    public const string ApiScenarioFailed = "api_scenario_failed"; // task + element + payload {scenario, example, title, kind: rows|call|seed|could_not_run, message, commit}: a generated API test failed on integration; one row per blamed task (the tasks of the serving element)
    public const string ApiScenariosSkipped = "api_scenarios_skipped"; // stage codegen, outcome skipped, payload {reason: "codegen off", scenarios}: the handover carries API scenarios with requests and codegen is off, so no api-tests were generated. Run ledger only
    public const string PropertyCheck = "property_check"; // stage integration_verify + element, outcome passed|failed|could_not_run, payload {property, operation, key?, rel?: {from,to}, note?, test, command, commit, exitCode, reason?}: one generated property test (idempotent, or the retry or timeout of an arrow, Slice 3a) run on the integration commit; passed and failed project to designc checks.jsonl {element, property, rel?, proof: code, commit}
    public const string PropertyFailed = "property_failed"; // task + element + payload {property, operation, rel?, test, message, commit}: a generated property test failed on integration; one row per blamed task. Run ledger only
    public const string Codegen = "codegen";        // stage codegen, outcome generated|none|off|reused|failed|could_not_run, payload = the manifest v2 {tools:[{name,version}], files, sources:[{path,sha256,operations,schemas}]} or {detail, commands}: the C# (NSwag) and TypeScript (openapi-typescript schema + Factory client) generated from contracts_api before the planner. Run ledger only: not in RegistryStreams
    public const string UiSkipped = "ui_skipped";   // payload {elements:[id], reason: "no_contract"}: in-scope UI elements the handover has no screen for, so no `ui:` check ran for them. Once per run (not repeated on resume); projected to designc pipeline.jsonl
    public const string UiRouteNote = "ui_route_note"; // payload {notes:[string]}: controls that stage a write with no data to send, and which route the generated UI tests took instead (or what they could not cover). Once per run; run ledger only: not in RegistryStreams
    public const string UnitGate = "unit_gate";     // stage unit, outcome passed|failed, payload {unit, order, kind, jira?, tasks, checks}: a change handover's unit at the end of its tasks (every task verified, or one of its teams failed). Run ledger only: not in RegistryStreams
    public const string RegistryApproved = "registry_approved"; // stage registry_approved, outcome approved, payload {change, pr, commit}: a change run started from this registry commit, the head of the approved registry PR. Run ledger only: not in RegistryStreams
    public const string RegistryReapproved = "registry_reapproved"; // stage registry_approved, outcome reapproved, payload {change, pr, from, to}: a resume found the registry PR head moved to a new approved commit and re-pinned the run to it. Run ledger only
    public const string Checkpoint = "checkpoint"; // stage checkpoint, outcome unit|full_check|drift, payload {change, unit?, commits?, findings, next}: a change run parked for a design fix. Projected as the `checkpoint` field of the registry run_ended
    public const string UsageLimit = "usage_limit"; // stage usage_limit, outcome stopped, payload {resets?, next}: the model account's usage limit ended the attempt. Not a failure of any task or gate; the run parks and the same --run-id goes on. Run ledger only: not in RegistryStreams
    public const string RunPaused = "run_paused"; // stage run_control, outcome paused, payload {resume, next}: `factory-s2 stop --pause` was honoured: no new task was started, the running ones finished, and the run ends parked with the reason "paused by you". Run ledger only: not in RegistryStreams
    public const string TaskReopened = "task_reopened"; // task = the owner + payload {owner, page, file, rule, feedback}: a task that had passed was sent back because its file broke a page rule that a later task's page check found. Run ledger only: not in RegistryStreams
    public const string Run = "run";
    public const string RunStarted = "run_started"; // an attempt at the run began (a resume is a new attempt). Payload {procedures, policies, engine, resume?}: procedures' policy:* entries are the files shipped beside the binary; policies [{role, file, source, hash}] and engine {name, version} are what the tool policy in use loaded and decided with
    public const string RunStage = "run_stage";     // outcome = the stage name + payload {detail?, index?, total?}: the run entered a stage (planning, building, review, integration, merge). Projected as designc's run_stage so Build shows where a run is
    public const string RunAborted = "run_aborted"; // payload {status, detail}: an attempt ended without reaching Finalize (crash, cancel, workflow error)
}

public interface ILedger
{
    ValueTask AppendAsync(LedgerEvent e, CancellationToken ct = default);
    IAsyncEnumerable<LedgerEvent> ReadAsync(string runId, CancellationToken ct = default);
}

/// Append-only JSON Lines ledger for local runs and the Phase 2 slice. Swap for the Postgres
/// implementation once the platform decision (Postgres vs Azure SQL) is made; nothing else changes.
///
/// One file per run: `ledger.jsonl` -> `ledger.runs/<runId>.jsonl`, so a read scans only its own run and two processes
/// on the same repo never append to one file (finding 18). A `ledger.jsonl` left by an older version is still read:
/// it is never written to again.
public sealed class JsonlLedger(string path) : ILedger, IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string RunsDir => Path.ChangeExtension(Path.GetFullPath(path), ".runs");

    /// The file one run's rows live in. A run id is escaped, so it can never name a path outside the folder.
    public string RunFile(string runId) => Path.Combine(RunsDir, Uri.EscapeDataString(runId).Replace("%", "_") + ".jsonl");

    public async ValueTask AppendAsync(LedgerEvent e, CancellationToken ct = default)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e, Json) + "\n");
        var file = RunFile(e.RunId);
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(RunsDir);
            // One write call per row on an append-mode handle: rows from another process land whole, never interleaved.
            await using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            await fs.WriteAsync(bytes, ct);
        }
        finally { _gate.Release(); }
    }

    public IAsyncEnumerable<LedgerEvent> ReadAsync(string runId, CancellationToken ct = default) => ReadRowsAsync(runId, ct);

    /// Releases the append gate. Dispose once no append is in flight.
    public void Dispose() => _gate.Dispose();

    /// Every run's rows (learning reads the whole ledger): an old shared file first, then each run's file by name.
    public IAsyncEnumerable<LedgerEvent> ReadAllAsync(CancellationToken ct = default) => ReadRowsAsync(null, ct);

    /// Whether there is anything to read, and a number that changes whenever a row is added (the learning cache key).
    public bool Exists => File.Exists(path) || Directory.Exists(RunsDir);
    public long TotalBytes => (File.Exists(path) ? new FileInfo(path).Length : 0)
        + (Directory.Exists(RunsDir) ? Directory.EnumerateFiles(RunsDir, "*.jsonl").Sum(f => new FileInfo(f).Length) : 0);

    private async IAsyncEnumerable<LedgerEvent> ReadRowsAsync(string? runId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var files = new List<string>();
        if (File.Exists(path)) files.Add(path);
        if (runId is not null) { if (File.Exists(RunFile(runId))) files.Add(RunFile(runId)); }
        else if (Directory.Exists(RunsDir)) files.AddRange(Directory.EnumerateFiles(RunsDir, "*.jsonl").Order(StringComparer.Ordinal));

        foreach (var file in files)
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                LedgerEvent? e;
                // A line cut short by a crash mid-append is skipped; it must not make the whole run unreadable.
                try { e = JsonSerializer.Deserialize<LedgerEvent>(line, Json); }
                catch (JsonException) { continue; }
                if (e is null || (runId is not null && e.RunId != runId)) continue;
                // TraceId defaults to the current trace, which is the writer's and never the reader's: a row with none keeps none.
                if (e.TraceId is not null && !HasTraceId(line)) e = e with { TraceId = null };
                yield return e;
            }
        }
    }

    private static bool HasTraceId(string line)
    {
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.TryGetProperty("trace_id", out var t) && t.ValueKind == JsonValueKind.String;
    }
}

public static class LedgerExtensions
{
    /// Payloads of a task's state-machine events, in order: the input to Core.Replay.
    public static async Task<List<string>> TaskEventPayloadsAsync(this ILedger ledger, string runId, string taskId, CancellationToken ct)
    {
        var result = new List<string>();
        await foreach (var e in ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.TaskEvent && e.TaskId == taskId && e.Payload is not null)
                result.Add(e.Payload);
        return result;
    }
}
