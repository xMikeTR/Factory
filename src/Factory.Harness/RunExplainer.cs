using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Harness.Registry;

namespace Factory.Harness;

/// One step of a run's story: when, which task (null for the run itself), what happened.
public sealed record ExplainEntry(long Ts, string? Task, string Text)
{
    public string Line => Task is null ? Text : $"{Task} {Text}";
}

/// Why a run ended the way it did, read from its ledger rows alone (no model, no network, no disk beyond the rows).
/// The JSON shape (`version`, `cause`, `fix_in`, `summary`, `task`, `evidence`, `next`, `timeline`, `files`) is a contract:
/// `factory-s2 explain --json` prints it and the registry's run_ended carries it as `payload.explanation`.
/// The other members only feed the text report.
public sealed record RunExplanation(
    string Cause, string FixIn, string Summary, string? Task,
    IReadOnlyList<string> Evidence, IReadOnlyList<string> Next, IReadOnlyList<ExplainEntry> Timeline, IReadOnlyList<string> Files)
{
    public const int Version = 1;

    /// Run id, how the run ended ("in_progress" when it has not), the stage it was in, the unit, and the last model reply that held no tool call.
    public string RunId { get; init; } = "";
    public string Status { get; init; } = "";
    public string? Stage { get; init; }
    public string? Unit { get; init; }
    public string? LastReply { get; init; }
}

/// Deterministic rules over a run's ledger rows. Never guesses: a cause it does not recognise is `unknown`, with the last rows as evidence.
/// Pure: the same rows give the same explanation, so the registry row it rides on keeps a stable event_id.
public static class RunExplainer
{
    /// The most a registry row carries, in UTF-8 bytes: it is committed to a git repo.
    public const int RowLimit = 6 * 1024;
    private const int TimelineMax = 40;

    public static string LogPath(string runId) => ".factory/ledger.runs/" + Uri.EscapeDataString(runId).Replace("%", "_") + ".jsonl";
    public static string RunFolder(string runId) => ".factory/runs/" + runId + "/";

    /// True when the row ends an attempt: the run's own row (no task) or a run_aborted.
    public static bool IsEnd(LedgerEvent e) => e.Kind == LedgerKinds.Run && e.TaskId is null || e.Kind == LedgerKinds.RunAborted;

    /// The explanation of a run's rows (in file order). When the last attempt has not ended (a RunStarted after the last end row, or no end row) the status is `in_progress`.
    public static RunExplanation Explain(IReadOnlyList<LedgerEvent> rows)
    {
        var runId = rows.Count > 0 ? rows[0].RunId : "";
        var endAt = -1;
        for (var i = rows.Count - 1; i >= 0; i--) if (IsEnd(rows[i])) { endAt = i; break; }
        var running = endAt < 0 || rows.Skip(endAt + 1).Any(r => r.Kind == LedgerKinds.RunStarted);
        var end = running ? null : rows[endAt];
        var status = end?.Outcome ?? "in_progress";
        var detail = end?.Payload is { } p ? Text(Doc(p), "Detail", "detail") : null;

        var failedTask = FailedTask(rows);
        var task = failedTask?.TaskId ?? (end is null ? null : FailedVerifyTask(rows));
        var stage = rows.LastOrDefault(r => r.Kind == LedgerKinds.RunStage)?.Outcome;
        var unit = UnitOf(rows);
        var entries = Timeline(rows);
        var lastReply = LastReply(rows, task);

        var (cause, fixIn, summary, evidence, next) = Decide(rows, runId, status, detail, failedTask, task, running);
        return new RunExplanation(cause, fixIn, summary, task, Distinct(evidence), next, entries, [LogPath(runId), RunFolder(runId)])
        {
            RunId = runId, Status = status, Stage = stage, Unit = unit, LastReply = lastReply is null ? null : Clean(lastReply, 600),
        };
    }

    // ---- the rules, in order ----

    private static (string, string, string, List<string>, List<string>) Decide(IReadOnlyList<LedgerEvent> rows, string runId, string status, string? detail,
        LedgerEvent? failedTask, string? task, bool running)
    {
        var ev = new List<string>();
        var who = task is null ? "" : $" on task {task}";

        if (running)
            return ("in_progress", "unknown", "The run has not ended: it is still running, or the process stopped without recording an end (a crash or a kill).",
                LastRows(rows), [$"if it is still running, wait; if not, re-run with --run-id {runId} to resume"]);
        if (status is "merged" or "auto_merge_enabled" or "ready_for_review")
            return ("none", "unknown", $"The run ended well ({status}).", ev, []);

        // The model account's usage limit ended this attempt: nobody's failure. Only the last attempt's row counts; an earlier stop that was resumed explains nothing.
        if (status == "parked" && LastUsageLimit(rows) is { } limit)
        {
            ev.Add("the model CLI reported its usage limit" + (limit.Resets is null ? "" : $" ({limit.Resets})"));
            ev.Add("no task, unit or gate failed because of it; finished work is kept");
            return ("usage_limit", "setup", $"The run stopped because the model account's usage limit was reached{(limit.Resets is null ? "" : $" ({limit.Resets})")}. Nothing is lost.", ev,
                [$"after the limit resets, resume the same run: {ResumeCommand.Line(rows, runId)}"]);
        }

        // Two branches of the run changed the same lines: nobody's task failed and nothing is lost; a person merges them, then the same run id goes on. Only the last attempt's row counts.
        if (status == "parked" && LastMergeConflict(rows) is { } clash)
        {
            ev.AddRange(clash.Clashes);
            ev.Add("no task failed because of it; both branches are unchanged and no merge is left half done");
            return ("merge_conflict", "code", $"The run stopped because two branches changed the same file and git could not merge them: {string.Join(", ", clash.Files)}. Nothing is lost.", ev, [clash.Next]);
        }

        // The person asked for a pause (`factory-s2 stop --pause`): nobody's failure, and the same run id goes on. Only the last attempt's row counts.
        if (status == "parked" && LastPause(rows) is { } next)
        {
            ev.Add("no new task was started after the request; tasks already running finished");
            return ("paused", "none", $"The run was paused by you, resume with {next}.", ev, [$"paused by you, resume with {next}"]);
        }

        // Parked only because a person has to act: not a failure. Decided by the end row's own text, so a run that waited and then went on is explained by how it ended.
        if (status == "parked" && Waiting(rows, runId, detail) is { } wait) return wait;

        // Git's own message when two worktrees were added at once in one repository (Factory now serialises them; a run from an older build can still end this way).
        if (detail is not null && detail.Contains("failed to read", StringComparison.Ordinal) && detail.Contains("worktrees/", StringComparison.Ordinal))
        {
            ev.Add(Clean(detail, 300));
            return ("worktree_race", "factory", "Two worktrees were created at the same moment in one repository and git failed to read the other's half-written entry. Nothing was built wrong.", ev,
                [$"update Factory (it now creates worktrees one at a time), then re-run with --run-id {runId} to resume"]);
        }

        // The registry's main moved after approval: decided by the end status alone.
        if (status == "checkpoint_drift")
            return ("drift", "design", "Registry main has moved since this design was approved, so the run stopped before building on a design that may have changed.", Quote(ev, detail ?? CheckpointText(rows)),
                ["in designc, bring main into the change branch and send it off again", "approve the new commit on the registry PR", "re-run with the same --run-id " + runId]);

        // Setup: the sandbox could not restore, or a stage could not run at all.
        if (Setup(rows, task) is { } setup)
            return ("setup", "setup", $"The build environment could not be set up{who}: {setup.Summary}", setup.Evidence,
                ["fix the environment problem in the evidence, then re-run with --run-id " + runId + " to resume"]);
        if (status == "plan_preflight")
            return ("plan_preflight", "design", "The design cannot be planned as it stands (checked before any model call).", Quote(ev, detail),
                ["fix what the evidence names in the design, send it off again and approve it, then start a run on the new handover"]);
        if (status == "checks_unrunnable")
            return ("checks_unrunnable", "setup", "The frozen checks cannot start in this repository: a runner, config or package they need is missing (checked before any model call; nothing was installed).",
                Quote(ev, detail), ["run the install command the evidence names in the repository, commit it to the base branch, then start a fresh run (a new run id); `factory-s2 doctor` shows the same check"]);
        if (status == "codegen_failed")
            return ("codegen_failed", "unknown", "Generating the test files did not finish.", Quote(ev, detail), ["read the evidence, then re-run with --run-id " + runId + " to resume"]);
        if (status is "integration_unrunnable" or "qa_unrunnable")
            return ("setup", "setup", $"A stage could not run ({status}).", Quote(ev, detail), ["fix what the evidence names, then re-run with --run-id " + runId + " to resume"]);

        var abandon = failedTask is null ? null : Text(Doc(failedTask.Payload), "reason");
        var alsoStalled = rows.Where(r => r.Kind == LedgerKinds.TaskEvent && r.Outcome == "Failed" && r.TaskId is not null && r.TaskId != task && Text(Doc(r.Payload), "type") == "abandon")
            .Select(r => r.TaskId!).Distinct().ToList();
        void Also(List<string> list) { if (alsoStalled.Count > 0) list.Add("also stalled: " + string.Join(", ", alsoStalled)); }
        if (abandon is not null && abandon.Contains("outside its writes", StringComparison.Ordinal))
        {
            var paths = Reverted(rows, task);
            ev.Add(Clean(abandon, 200));
            if (paths.Count > 0) ev.Add("reverted: " + string.Join(", ", paths.Take(4).Select(x => Clean(x, 80))));
            return ("scope_reverted", "code", $"The task{(task is null ? "" : " " + task)} stalled because Factory reverted writes outside its allowed paths every turn.", ev,
                ["look at what the build or tests write outside the task's paths (the evidence names some), then start again with a new run id"]);
        }

        // A stall is the only thing that makes a reply problem the cause: the task was abandoned for "not making progress"
        // and its last model reply was one of these. A reply that was read after the retry, or one in a task that went on, explains nothing.
        var stalled = abandon is not null && abandon.Contains("not making progress", StringComparison.Ordinal);
        var texts = stalled ? ModelTexts(rows, task, alsoStalled) : [];
        var unreadable = texts.Where(t => t.Counts).ToList();
        if (stalled && texts.Count > 0 && texts[^1].Unread && unreadable.Count > 0)
        {
            ev.Add($"{unreadable.Count} model repl{(unreadable.Count == 1 ? "y" : "ies")}{who} held a tool call in a form Factory could not read");
            ev.Add("last: " + Clean(unreadable[^1].Reply, 160));
            ev.Add("then the task was abandoned: " + Clean(abandon!, 160));
            Also(ev);
            return ("tool_format", "factory", $"The model's tool calls{who} came back in a form Factory could not read, so nothing ran and the task stalled.", ev,
                [$"this is a Factory problem, not the design: update Factory, then start again with a new run id (the same id, {runId}, does not retry an abandoned task)"]);
        }

        var cut = texts.Where(t => t.Outcome == "truncated").ToList();
        if (stalled && texts.Count > 0 && texts[^1].Outcome == "truncated")
        {
            ev.Add($"{cut.Count} model repl{(cut.Count == 1 ? "y" : "ies")}{who} ended mid-call (cut off)");
            ev.Add("last: " + Clean(cut[^1].Reply, 160));
            ev.Add(Clean(abandon!, 160));
            Also(ev);
            return ("reply_cut_off", "factory", $"The model's reply{who} was cut off before its tool call finished, so nothing ran and the task stalled.", ev,
                [$"start again with a new run id (the same id, {runId}, does not retry an abandoned task); if it repeats, the model's output limit is too small for this task"]);
        }

        if (abandon is not null && abandon.Contains("not making progress", StringComparison.Ordinal))
        {
            ev.Add(Clean(abandon, 200));
            foreach (var r in rows.Where(r => r.Kind == LedgerKinds.Configurator && r.Outcome == "Escalate" && (task is null || r.TaskId == task)).TakeLast(1))
                if (Text(Doc(r.Payload), "reason") is { } why) ev.Add("configurator: " + Clean(why, 160));
            Also(ev);
            return ("no_progress", "factory", $"The task{(task is null ? "" : " " + task)} stalled: its turns changed nothing in the worktree, and no unreadable or cut-off reply explains it.", ev,
                [$"the pipeline stalled, so the design does not need to change; start again with a new run id (the same id, {runId}, does not retry an abandoned task)"]);
        }

        // A task that used up its turns or its verify attempts: neither is a design problem, and the same run id carries on with a higher limit.
        var failed = FailedChecks(rows, task, status);
        if (BudgetAdvice.Kind(detail ?? CheckpointText(rows)) is { } budget && status is not ("parked" or "cancelled"))
        {
            ev.Add(Clean(detail ?? CheckpointText(rows) ?? "", 200));
            ev.AddRange(failed.SelectMany(f => f.Lines).Take(6));
            return (budget == "turns" ? "turn_budget" : "verify_budget", "setup",
                $"The task{(task is null ? "" : " " + task)} used up its {(budget == "turns" ? "turns" : "verify attempts")} before it passed.", ev, [BudgetAdvice.NextStep(budget, runId)]);
        }

        // Verification failed: which check, and the output tail where the ledger keeps one.
        if (failed.Count > 0 && status is not ("parked" or "cancelled"))
        {
            // A ui check can fail on a request three ways (RequestParity): one the spec does not list ("unlisted request"), one the page
            // never made ("never called"), or one with the wrong shape ("request shape"). Only the first is "neither listed nor in a scenario",
            // so the claim rests on the per-failure rows (ui_check_failed), not on the verify row's bare "request" kind.
            var requestDetails = rows.Where(r => r.Kind == LedgerKinds.UiCheckFailed && Text(Doc(r.Payload), "kind") == "request")
                .Select(r => Text(Doc(r.Payload), "detail") ?? "").Where(d => d.Length > 0).Distinct().Take(6).ToList();
            var requestKind = rows.Any(r => r.Kind == LedgerKinds.Verify && r.Outcome == "failed" && Text(Doc(r.Payload), "name") is { } n && n.StartsWith("ui:", StringComparison.Ordinal)
                && Prop(Doc(r.Payload), "kinds") is { ValueKind: JsonValueKind.Array } ks && ks.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && k.GetString() == "request"));
            if (requestKind || requestDetails.Count > 0)
            {
                var lines = failed.SelectMany(f => f.Lines).Concat(requestDetails.Select(d => "request: " + Clean(d, 200))).ToList();
                var unlisted = requestDetails.Any(d => d.StartsWith("unlisted request", StringComparison.Ordinal));
                if (unlisted)
                    return ("tests_failed", "code or design", $"A check failed{who}: {failed[0].Name}.", lines.Append("a request the page made is in neither the spec's data sources nor the approved scenarios for this screen").ToList(),
                        ["if the page should not make that request, fix the page; if the design needs it, declare it in the screen spec's data or in a scenario of that screen in designc and freeze again", "then re-run with --run-id " + runId]);
                if (requestDetails.Count > 0)
                    return ("tests_failed", "code", $"A check failed{who}: {failed[0].Name}.", lines,
                        ["the page's requests do not match what the design declares (a request it never made, or one with a different shape): fix the page, or the declared data if the design is wrong", "then re-run with --run-id " + runId]);
                return ("tests_failed", "code or design", $"A check failed{who}: {failed[0].Name}.", lines,
                    ["a request check failed but the ledger holds no per-request detail: look at the ui_check_failed rows or the evidence of this run; fix the page, or declare the request in the design and freeze again", "then re-run with --run-id " + runId]);
            }
            return ("tests_failed", "code", $"A check failed{who}: {failed[0].Name}.", failed.SelectMany(f => f.Lines).ToList(),
                ["fix the failing check in the code (or the design when the check itself is wrong), then re-run with --run-id " + runId]);
        }

        var raised = Raised(rows);
        if (status is "parked" && raised.Count > 0)
        {
            foreach (var q in raised.Take(3)) ev.Add(Clean(q, 200));
            return ("needs_decision", "design", $"The run is parked: {raised.Count} question{(raised.Count == 1 ? "" : "s")} need{(raised.Count == 1 ? "s" : "")} a person's answer.", ev,
                ["answer the question(s) in designc, then re-run with --run-id " + runId + " to resume"]);
        }
        // Open means: the task's last review row is still blocked.
        var open = rows.Where(r => r.Kind == LedgerKinds.Review && r.TaskId is not null).GroupBy(r => r.TaskId!).Select(g => g.Last()).LastOrDefault(r => r.Outcome == "blocked");
        if (status is "parked" && open is not null)
        {
            ev.Add($"review blocked task {open.TaskId}: findings left open");
            return ("review_open", "code", "The run is parked: review findings are left open.", ev, ["resolve the open review findings, then re-run with --run-id " + runId + " to resume"]);
        }

        if (status == "cancelled")
            return ("cancelled", "unknown", "The run was cancelled before it finished.", Quote(ev, detail), [$"re-run with --run-id {runId} to resume"]);

        // Nothing above fits: say so, and show the end and the last rows. No invented cause.
        if (detail is not null) ev.Add(Clean(detail, 300));
        if (rows.LastOrDefault(r => r.Kind == LedgerKinds.UnitGate && r.Outcome == "failed") is { } gate && Text(Doc(gate.Payload), "failure") is { } failure) ev.Add("unit gate: " + Clean(failure, 300));
        ev.AddRange(LastRows(rows));
        return ("unknown", "unknown", $"Cause not recognised (the run ended {status}).", ev, ["read the evidence and the raw ledger rows for this run"]);
    }

    /// The three parks that wait for a person (merge answer with no terminal, PR approval, manual check). Null when the end row is none of them.
    private static (string, string, string, List<string>, List<string>)? Waiting(IReadOnlyList<LedgerEvent> rows, string runId, string? detail)
    {
        if (detail is null) return null;
        var resume = ResumeCommand.Line(rows, runId);
        if (detail.StartsWith(WaitAdvice.MergeOutcome, StringComparison.Ordinal))
        {
            var url = rows.LastOrDefault(r => r.Kind == LedgerKinds.Merge && r.Outcome == WaitAdvice.MergeOutcome) is { } m ? Text(Doc(m.Payload), "url") : null;
            return ("awaiting_merge", "unknown", "Not a failure: the build is finished and every check passed. It is waiting for a person to answer the merge question, and this run had no terminal to ask on. Nothing was merged.",
                [url is null ? "the merge answer is missing" : "pull request: " + url], [WaitAdvice.MergeNext(resume)]);
        }
        if (detail.StartsWith(WaitAdvice.ApprovalOutcome + " ", StringComparison.Ordinal))
            return ("awaiting_approval", "unknown", "Not a failure: the build is finished and passed. The run is waiting for a person to approve the pull request before it merges. Nothing was merged.",
                [Clean(detail, 300)], [$"approve the pull request as the evidence says, then resume the same run: {resume}"]);
        if (detail.StartsWith(WaitAdvice.ManualPrefix, StringComparison.Ordinal))
        {
            var checks = detail.Split('\n').Where(l => l.StartsWith(WaitAdvice.ManualPrefix, StringComparison.Ordinal))
                .Select(l => l[WaitAdvice.ManualPrefix.Length..]).Select(l => l.Contains(" (", StringComparison.Ordinal) ? l[..l.IndexOf(" (", StringComparison.Ordinal)] : l).ToList();
            return ("awaiting_manual_check", "unknown", $"Not a failure: the build is finished and passed. The run is waiting for {(checks.Count == 1 ? "a manual check" : "manual checks")} to be recorded by a person. Nothing was merged.",
                checks.Select(c => "waiting on: " + Clean(c, 160)).ToList(),
                [$"do the check, then record it: {WaitAdvice.RecordCheckCommand(null, runId, checks[0])}", $"then resume the same run: {resume}"]);
        }
        return null;
    }

    private static (string? Resets, string Next)? LastUsageLimit(IReadOnlyList<LedgerEvent> rows)
    {
        var start = rows.ToList().FindLastIndex(r => r.Kind == LedgerKinds.RunStarted);
        var row = rows.Skip(start + 1).LastOrDefault(r => r.Kind == LedgerKinds.UsageLimit);
        return row is null ? null : (Text(Doc(row.Payload), "resets"), Text(Doc(row.Payload), "next") ?? "");
    }

    /// The merge conflict the last attempt parked on: each clash as a sentence, the files, and the `next` text the park carried.
    private static (List<string> Clashes, List<string> Files, string Next)? LastMergeConflict(IReadOnlyList<LedgerEvent> rows)
    {
        var start = rows.ToList().FindLastIndex(r => r.Kind == LedgerKinds.RunStarted);
        var row = rows.Skip(start + 1).LastOrDefault(r => r.Kind == LedgerKinds.Dispatch && r.Outcome == "merge_conflict");
        if (row is null || Doc(row.Payload) is not { } doc || Prop(doc, "conflicts") is not { ValueKind: JsonValueKind.Array } list) return null;
        var clashes = new List<string>();
        var files = new List<string>();
        foreach (var c in list.EnumerateArray())
        {
            var fs = Prop(c, "Files") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Select(f => f.GetString() ?? "").ToList() : [];
            files.AddRange(fs);
            clashes.Add($"{Text(c, "Branch")} and {Text(c, "Into")} both changed {string.Join(", ", fs)}");
        }
        return (clashes, files.Distinct().ToList(), Text(doc, "next") ?? "merge the branches by hand, then resume the same run");
    }

    /// The command that resumes a run the person paused, from the last attempt's `run_paused` row.
    private static string? LastPause(IReadOnlyList<LedgerEvent> rows)
    {
        var start = rows.ToList().FindLastIndex(r => r.Kind == LedgerKinds.RunStarted);
        var row = rows.Skip(start + 1).LastOrDefault(r => r.Kind == LedgerKinds.RunPaused);
        return row is null ? null : Text(Doc(row.Payload), "resume") ?? "the same --run-id";
    }

    private static List<string> Quote(List<string> ev, string? text) { if (!string.IsNullOrWhiteSpace(text)) ev.Add(Clean(text, 300)); return ev; }

    private static List<string> LastRows(IReadOnlyList<LedgerEvent> rows) =>
        rows.TakeLast(4).Select(r => $"{r.Kind}{(r.Stage.Length > 0 ? " " + r.Stage : "")}{(r.Outcome is null ? "" : " " + r.Outcome)}{(r.TaskId is null ? "" : " " + r.TaskId)}").ToList();

    private static List<string> Distinct(List<string> items) => items.Where(i => i.Length > 0).Distinct().ToList();

    private static string? CheckpointText(IReadOnlyList<LedgerEvent> rows) =>
        rows.LastOrDefault(r => r.Kind == LedgerKinds.Checkpoint) is { } c ? Text(Doc(c.Payload), "findings") : null;

    // ---- readers ----

    private static LedgerEvent? FailedTask(IReadOnlyList<LedgerEvent> rows) =>
        rows.FirstOrDefault(r => r.Kind == LedgerKinds.TaskEvent && r.Outcome == "Failed" && r.TaskId is not null && Text(Doc(r.Payload), "type") == "abandon");

    /// A task whose last green-run verify failed (its attempts ran out, or the run ended mid-repair).
    private static string? FailedVerifyTask(IReadOnlyList<LedgerEvent> rows) =>
        rows.Where(r => r.Kind == LedgerKinds.Verify && r.Stage == "verify" && r.TaskId is not null).GroupBy(r => r.TaskId!)
            .Where(g => g.Last().Outcome == "failed").Select(g => g.Key).LastOrDefault();

    private static string? UnitOf(IReadOnlyList<LedgerEvent> rows)
    {
        foreach (var r in rows.Reverse())
            if (r.Kind is LedgerKinds.UnitGate or LedgerKinds.Checkpoint && Text(Doc(r.Payload), "unit") is { Length: > 0 } u) return u;
        return null;
    }

    /// One model reply row. Counts: it left a tool call Factory could not read and no retry recovered it.
    /// A `no_tool_calls` row right after an unreadable row for the same task is the retry of that same reply, so it is not counted again.
    private sealed record Tagged(string Outcome, string Reply, bool Counts, bool Unread);

    private static List<Tagged> ModelTexts(IReadOnlyList<LedgerEvent> rows, string? task, IReadOnlyList<string> alsoTasks)
    {
        var list = new List<Tagged>();
        Tagged? prev = null; string? prevTask = null;
        foreach (var r in rows.Where(r => r.Kind == LedgerKinds.ModelText && r.Outcome is { } && (task is null || r.TaskId == task || r.TaskId is null || alsoTasks.Contains(r.TaskId))))
        {
            var p = Doc(r.Payload);
            var reply = Text(p, "reply") ?? "";
            var recovered = p is not null && Prop(p, "recovered") is { ValueKind: JsonValueKind.True };
            // The retry of an unreadable reply that did not recover logs its own row: the same bad reply, so it is not counted again.
            var retryOfPrev = prev is { Outcome: "unreadable", Counts: true } && prevTask == r.TaskId && r.Outcome == "no_tool_calls";
            var counts = r.Outcome == "unreadable" ? !recovered : r.Outcome == "no_tool_calls" && !retryOfPrev && LooksXml(reply);
            prev = new Tagged(r.Outcome!, reply, counts, counts || retryOfPrev); prevTask = r.TaskId;
            list.Add(prev);
        }
        return list;
    }

    private static bool LooksXml(string reply) =>
        reply.Contains("<invoke", StringComparison.Ordinal) || reply.Contains("<function_calls", StringComparison.Ordinal) || reply.Contains("<parameter", StringComparison.Ordinal);

    private static string? LastReply(IReadOnlyList<LedgerEvent> rows, string? task) =>
        rows.LastOrDefault(r => r.Kind == LedgerKinds.ModelText && r.Outcome is "no_tool_calls" or "truncated" or "unreadable" && (task is null || r.TaskId == task)
            && !(r.Outcome == "unreadable" && Doc(r.Payload) is { } d && Prop(d, "recovered") is { ValueKind: JsonValueKind.True }))
            is { } m ? Text(Doc(m.Payload), "reply") : null;

    private static List<string> Reverted(IReadOnlyList<LedgerEvent> rows, string? task)
    {
        var paths = new List<string>();
        foreach (var r in rows.Where(r => r.Kind == LedgerKinds.ScopeViolation && (task is null || r.TaskId == task)))
            if (Doc(r.Payload) is { } d && Prop(d, "paths") is { ValueKind: JsonValueKind.Array } a)
                paths.AddRange(a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
        return paths.Distinct().ToList();
    }

    private static List<string> Raised(IReadOnlyList<LedgerEvent> rows)
    {
        var resolved = rows.Where(r => r.Kind == LedgerKinds.NeedsDecision && r.Outcome == "resolved").Select(r => Text(Doc(r.Payload), "id")).ToHashSet();
        return rows.Where(r => r.Kind == LedgerKinds.NeedsDecision && r.Outcome == "raised" && !resolved.Contains(Text(Doc(r.Payload), "id")))
            .Select(r => Text(Doc(r.Payload), "question")).Where(q => q is not null).Select(q => q!).ToList();
    }

    private sealed record FailedCheck(string Name, List<string> Lines);

    /// Failed verify rows of the failing task (its last verify attempt), else the run's failed integration rows. A holdout check shows pass/fail only.
    private static List<FailedCheck> FailedChecks(IReadOnlyList<LedgerEvent> rows, string? task, string status)
    {
        var found = new List<FailedCheck>();
        var gate = rows.Where(r => r.Kind == LedgerKinds.Verify && r.Outcome == "failed" && r.Stage is not ("red_run" or "stash_check" or "restore" or "p2p_baseline" or "ui_mutants")).ToList();
        if (task is not null && rows.LastOrDefault(r => r.Kind == LedgerKinds.Verify && r.TaskId == task && r.Stage == "verify") is { Outcome: "failed" } v)
        {
            foreach (var o in Outcomes(v))
            {
                var holdout = Holdout(o.Name) || Holdout(v.Stage);
                var lines = new List<string> { holdout ? $"holdout check {o.Name} failed" : $"check {o.Name} failed (exit {o.Exit})" };
                if (!holdout) lines.AddRange(TailLines(o.Tail));
                found.Add(new FailedCheck(o.Name, lines));
            }
            return found;
        }
        foreach (var r in gate.Where(r => r.TaskId is null && !rows.Any(x => x.Kind == LedgerKinds.Verify && x.Outcome == "passed" && x.Stage == r.Stage && x.Ts > r.Ts && Text(Doc(x.Payload), "name") == Text(Doc(r.Payload), "name"))).TakeLast(2))
        {
            var p = Doc(r.Payload);
            var name = Text(p, "name") ?? r.Stage;
            var lines = new List<string>();
            if (Holdout(name) || Holdout(r.Stage)) lines.Add($"holdout check {name} failed");
            else
            {
                lines.Add($"check {name} failed" + (p is not null && Prop(p, "ExitCode") is { ValueKind: JsonValueKind.Number } n ? $" (exit {n.GetInt32()})" : ""));
                lines.AddRange(TailLines(Text(p, "tail")));
                if (name.StartsWith("ui:", StringComparison.Ordinal)) lines.AddRange(UiFindings(rows, name[3..], p));
            }
            found.Add(new FailedCheck(name, lines));
        }
        return found;
    }

    /// What a failed `ui:<screen>` check found (its `ui_check_failed` rows: the code, request, scenario and path findings), the tasks it blamed,
    /// and what it did not run because of them. The verify row alone only says the check failed.
    private static IEnumerable<string> UiFindings(IReadOnlyList<LedgerEvent> rows, string screen, JsonElement? verify)
    {
        var mine = rows.Where(r => r.Kind == LedgerKinds.UiCheckFailed && Text(Doc(r.Payload), "screen") == screen).ToList();
        foreach (var d in mine.Select(r => (Kind: Text(Doc(r.Payload), "kind"), Detail: Text(Doc(r.Payload), "detail"))).Where(x => x.Detail is not null).Distinct().Take(8))
            yield return $"  {d.Kind}: {Clean(d.Detail!, 200)}";
        var blamed = mine.Select(r => r.TaskId).Where(t => t is not null).Distinct().ToList();
        if (blamed.Count > 0) yield return "  blamed: " + string.Join(", ", blamed);
        if (verify is { } v && Prop(v, "skipped") is { ValueKind: JsonValueKind.Array } sk && sk.EnumerateArray().Any(x => x.GetString() == "request"))
            yield return "  not run: the request check (code findings come first), nor the holdout checks (they run only when every visible check passes)";
    }

    private static bool Holdout(string s) => s.Contains("holdout", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> TailLines(string? tail) =>
        (tail ?? "").Split('\n').Select(l => l.TrimEnd('\r').Trim()).Where(l => l.Length > 0).TakeLast(5).Select(l => "  " + Clean(l, 160));

    private static IEnumerable<(string Name, int Exit, string? Tail)> Outcomes(LedgerEvent verify)
    {
        if (Doc(verify.Payload) is not { } d || Prop(d, "outcomes") is not { ValueKind: JsonValueKind.Array } a) yield break;
        foreach (var o in a.EnumerateArray())
            if (Prop(o, "ExitCode") is { ValueKind: JsonValueKind.Number } n && n.GetInt32() != 0)
                yield return (Text(o, "Name") ?? "check", n.GetInt32(), Text(o, "Tail"));
    }

    private sealed record SetupFault(string Summary, List<string> Evidence);

    /// A restore the sandbox refused or failed, with no later restore of the same team that passed.
    private static SetupFault? Setup(IReadOnlyList<LedgerEvent> rows, string? task)
    {
        // When a task is the one that failed, only its own team's restore counts; a restore trouble in another team does not explain it.
        var team = task is null ? null : rows.FirstOrDefault(r => r.TaskId == task && r.TeamId is not null)?.TeamId;
        foreach (var r in rows.Where(r => r.Kind == LedgerKinds.Verify && r.Stage == "restore" && r.Outcome is "refused" or "failed" && (task is null || r.TeamId is null || r.TeamId == team)).Reverse())
        {
            if (rows.Any(x => x.Kind == LedgerKinds.Verify && x.Stage == "restore" && x.Outcome == "passed" && x.TeamId == r.TeamId && x.Ts > r.Ts)) continue;
            var p = Doc(r.Payload);
            var ev = new List<string> { $"restore {r.Outcome}" + (r.TeamId is null ? "" : $" for {r.TeamId}") };
            if (p is not null && Prop(p, "reasons") is { ValueKind: JsonValueKind.Array } reasons) ev.AddRange(reasons.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Take(3).Select(x => "  " + Clean(x.GetString()!, 160)));
            if (Text(p, "tail") is { Length: > 0 } tail) ev.AddRange(tail.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(4).Select(l => "  " + Clean(l, 160)));
            return new SetupFault(r.Outcome == "refused" ? "the sandbox refused the restore" : "the restore failed", ev);
        }
        return null;
    }

    // ---- timeline ----

    private static List<ExplainEntry> Timeline(IReadOnlyList<LedgerEvent> rows)
    {
        var list = new List<ExplainEntry>();
        var tools = 0; var denied = 0; LedgerEvent? toolFirst = null;
        void Flush()
        {
            if (toolFirst is null) return;
            list.Add(new ExplainEntry(toolFirst.Ts.ToUnixTimeMilliseconds(), toolFirst.TaskId, $"{tools} tool call{(tools == 1 ? "" : "s")}" + (denied > 0 ? $" ({denied} refused by policy)" : "")));
            toolFirst = null; tools = 0; denied = 0;
        }
        foreach (var r in rows)
        {
            if (r.Kind == LedgerKinds.ToolCall) { toolFirst ??= r; tools++; if (r.Outcome == "denied") denied++; continue; }
            var text = Describe(r);
            if (text is null) continue;
            Flush();
            list.Add(new ExplainEntry(r.Ts.ToUnixTimeMilliseconds(), r.TaskId, text));
        }
        Flush();
        return list.Count > TimelineMax ? list.GetRange(list.Count - TimelineMax, TimelineMax) : list;
    }

    private static string? Describe(LedgerEvent r)
    {
        var p = Doc(r.Payload);
        switch (r.Kind)
        {
            case LedgerKinds.RunStarted: return "run started";
            case LedgerKinds.RunStage: return $"stage {r.Outcome}" + (Text(p, "detail") is { } d ? $": {Clean(d, 80)}" : "");
            case LedgerKinds.Plan: return $"plan {r.Outcome}";
            case LedgerKinds.Turn:
            {
                if (r.Stage == "task_plan") return "planned the task";
                var role = Text(p, "role") ?? r.Stage;
                var calls = p is not null && Prop(p, "tool_calls") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : 0;
                var files = p is not null && Prop(p, "files") is { ValueKind: JsonValueKind.Array } f ? f.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
                var wrote = files.Count == 0 ? "changed no files" : "wrote " + string.Join(", ", files.Take(3).Select(x => Clean(x, 60))) + (files.Count > 3 ? $" and {files.Count - 3} more" : "");
                var ended = p is not null && Prop(p, "repeat_capped") is { ValueKind: JsonValueKind.True } ? "; ended: it kept checking code that had not changed"
                    : p is not null && Prop(p, "exempt_capped") is { ValueKind: JsonValueKind.True } ? "; ended: too many free checks in one turn" : "";
                return $"{role} turn: {calls} tool call{(calls == 1 ? "" : "s")}, {wrote}{ended}";
            }
            case LedgerKinds.ModelText:
            {
                var recoveredRow = p is not null && Prop(p, "recovered") is { ValueKind: JsonValueKind.True };
                var how = r.Outcome switch { "unreadable" when recoveredRow => "tool call not readable on the first try, recovered on retry", "unreadable" => "tool call not readable", "truncated" => "reply cut off", "no_tool_calls" when LooksXml(Text(p, "reply") ?? "") => "tool call not readable (old log shape)", _ => "reply with no tool call" };
                return $"{how}: {Clean(Text(p, "reply") ?? "", 120)}";
            }
            case LedgerKinds.Configurator when r.Outcome == "Escalate": return $"configurator escalated: {Clean(Text(p, "reason") ?? "", 120)}";
            case LedgerKinds.TaskEvent when r.Outcome is not ("Running" or "Ready" or null):
                return $"task {r.Outcome!.ToLowerInvariant()}" + (Text(p, "reason") is { } why ? $": {Clean(why, 160)}" : "");
            case LedgerKinds.Verify:
                if (r.Outcome == "passed" && r.Stage == "restore") return null;
                if (r.Stage is "ui_mutants" or "slot_wait" or "flaky_retry" or "sandbox_skipped") return null;
                var names = Outcomes(r).Select(o => $"{o.Name} exit {o.Exit}").ToList();
                return $"{r.Stage} {r.Outcome}" + (names.Count > 0 && !Holdout(r.Stage) ? $" ({string.Join("; ", names.Take(3).Select(x => Clean(x, 60)))})" : "");
            case LedgerKinds.AcceptanceBaseline when r.Outcome is "compared" or "unknown" && StillWorksRows.LinesOf(r) is { Count: > 0 } lines:
                return Clean(string.Join(" ", lines), 400);
            case LedgerKinds.ScopeViolation: return "reverted writes outside scope: " + string.Join(", ", Reverted([r], null).Take(3).Select(x => Clean(x, 60)));
            case LedgerKinds.Review: return $"review {r.Outcome}";
            case LedgerKinds.NeedsDecision when r.Outcome == "raised": return $"needs a decision: {Clean(Text(p, "question") ?? "", 100)}";
            case LedgerKinds.HoldoutFailed: return "a holdout check failed";
            case LedgerKinds.UnitGate: return $"unit {Text(p, "unit")} {r.Outcome}";
            case LedgerKinds.TaskReopened: return $"task {r.TaskId} had passed but was sent back: {Text(p, "file")} broke the page rule {Text(p, "rule")} found while checking {Text(p, "page")}";
            case LedgerKinds.Checkpoint: return $"checkpoint {r.Outcome}";
            case LedgerKinds.RunPaused: return "paused by you (factory-s2 stop --pause)";
            case LedgerKinds.UsageLimit: return "model usage limit reached" + (Text(p, "resets") is { } at ? $" ({at})" : "");
            case LedgerKinds.Run when r.TaskId is null: return $"run ended: {r.Outcome}";
            case LedgerKinds.RunAborted: return $"run aborted: {r.Outcome}";
            default: return null;
        }
    }

    // ---- JSON ----

    public static void WriteTo(Utf8JsonWriter w, RunExplanation e)
    {
        w.WriteStartObject();
        w.WriteNumber("version", RunExplanation.Version);
        w.WriteString("cause", e.Cause);
        w.WriteString("fix_in", e.FixIn);
        w.WriteString("summary", e.Summary);
        if (e.Task is not null) w.WriteString("task", e.Task);
        w.WriteStartArray("evidence"); foreach (var x in e.Evidence) w.WriteStringValue(x); w.WriteEndArray();
        w.WriteStartArray("next"); foreach (var x in e.Next) w.WriteStringValue(x); w.WriteEndArray();
        w.WriteStartArray("timeline");
        foreach (var t in e.Timeline) { w.WriteStartObject(); w.WriteNumber("ts", t.Ts); w.WriteString("text", t.Line); w.WriteEndObject(); }
        w.WriteEndArray();
        w.WriteStartArray("files"); foreach (var x in e.Files) w.WriteStringValue(x); w.WriteEndArray();
        w.WriteEndObject();
    }

    /// The explanation as JSON text (compact, or indented for people). `relaxed` keeps `<` and `'` readable; the registry row uses the default escaping.
    public static string ToJson(RunExplanation e, bool indented = false)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteTo(w, e);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// The registry's form: the same object, at most RowLimit bytes (oldest timeline entries go first, then the last evidence lines, then the summary is cut).
    public static string ForRow(RunExplanation e)
    {
        string Json(RunExplanation x)
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer)) WriteTo(w, x);
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        // Committed rows carry no command output: indented evidence lines are output tails, kept for the local report only.
        var cur = e with { Evidence = e.Evidence.Where(l => !l.StartsWith("  ")).ToList() };
        var json = Json(cur);
        while (Encoding.UTF8.GetByteCount(json) > RowLimit && cur.Timeline.Count > 0) { cur = cur with { Timeline = cur.Timeline.Skip(1).ToList() }; json = Json(cur); }
        while (Encoding.UTF8.GetByteCount(json) > RowLimit && cur.Evidence.Count > 1) { cur = cur with { Evidence = cur.Evidence.Take(cur.Evidence.Count - 1).ToList() }; json = Json(cur); }
        while (Encoding.UTF8.GetByteCount(json) > RowLimit && (cur.Summary.Length > 40 || cur.Evidence.Count > 0 || cur.Next.Any(n => n.Length > 40)))
        {
            cur = cur with
            {
                Summary = cur.Summary.Length > 40 ? cur.Summary[..(cur.Summary.Length / 2)] : cur.Summary,
                Evidence = cur.Evidence.Count > 0 ? cur.Evidence.Take(cur.Evidence.Count - 1).ToList() : cur.Evidence,
                Next = cur.Next.Select(n => n.Length > 40 ? n[..(n.Length / 2)] : n).ToList(),
            };
            json = Json(cur);
        }
        return json;
    }

    // ---- text hygiene ----

    private static readonly Regex AbsolutePath = new(@"(?<![\w.:/\\-])(?:[A-Za-z]:[\\/]|/|\\\\)(?:[^\s""'`<>|:*?]+[\\/])+([^\s""'`<>|:*?]*)", RegexOptions.Compiled);

    /// One line, no absolute paths (a path keeps its last segment), cut at `max` characters. No secret redaction exists in Factory beyond the npm login,
    /// so evidence is short quotes only (names, exit codes, a few output lines), never environment values or full replies.
    public static string Clean(string s, int max)
    {
        s = AbsolutePath.Replace(s.Replace('\r', ' ').Replace('\n', ' '), m => "…/" + m.Groups[1].Value).Trim();
        s = Regex.Replace(s, @"\s{2,}", " ");
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    private static JsonElement? Doc(string? payload)
    {
        if (payload is null) return null;
        try { using var d = JsonDocument.Parse(payload); return d.RootElement.ValueKind == JsonValueKind.Object ? d.RootElement.Clone() : null; }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Prop(JsonElement? obj, string name)
    {
        if (obj is not { } o) return null;
        foreach (var p in o.EnumerateObject()) if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string? Text(JsonElement? obj, params string[] names)
    {
        foreach (var n in names) if (Prop(obj, n) is { ValueKind: JsonValueKind.String } v && v.GetString() is { Length: > 0 } s) return s;
        return null;
    }
}
