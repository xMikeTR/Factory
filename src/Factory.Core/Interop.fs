namespace Factory.Core

open System

/// Thrown when an input fails a deterministic check. Errors are written for a human or an
/// agent to act on directly.
type FactoryRejectedException(what: string, errors: string[]) =
    inherit Exception(what + ":\n  - " + String.Join("\n  - ", errors))
    member _.Errors = errors

[<Sealed>]
type PlanValidation(plan: ValidatedPlan, errors: string[], warnings: string[]) =
    new(plan: ValidatedPlan, errors: string[]) = PlanValidation(plan, errors, [||])
    member _.IsValid = not (isNull plan)
    /// null when invalid
    member _.Plan = plan
    member _.Errors = errors
    /// Things that did not stop the plan but the run should show (empty when none).
    member _.Warnings = warnings

/// Where a task is, for designc's Build view (the `progress` of a designc `task` row). Phase is "tests" or "implementing" while the
/// task is in flight and null once it has ended; the counts are the task's Progress (HasCounts false for a passed task, which
/// keeps none: its trace has them).
type TaskProgressView =
    { Phase: string
      Turns: int
      VerifyAttempts: int
      ReviewRounds: int
      OpenFindings: int
      HasCounts: bool }

/// The C# host's view of the F# core: arrays, exceptions and nulls instead of lists and Results.
[<AbstractClass; Sealed>]
type Core =

    static member ParseHandover(json: string) : Handover =
        match Json.parseHandover json with
        | Ok h -> h
        | Error es -> raise (FactoryRejectedException("handover package is malformed", Array.ofList es))

    static member ValidatePlan(handover: Handover, planJson: string) : PlanValidation =
        Core.ValidatePlan(handover, planJson, Array.empty)

    /// With the repo names the run was given (`--repo Api=.. --repo Ui=..`); an empty array leaves repos unchecked.
    static member ValidatePlan(handover: Handover, planJson: string, knownRepos: string[]) : PlanValidation =
        Core.ValidatePlan(handover, planJson, knownRepos, null)

    /// Also with the bound pages whose approved placements are not in the repo today (page file -> placement ids), read by the caller.
    /// A page listed here must be written by at least one task. Null or empty leaves the page rule off.
    static member ValidatePlan(handover: Handover, planJson: string, knownRepos: string[], pagesMissing: System.Collections.Generic.IReadOnlyDictionary<string, string[]>) : PlanValidation =
        Core.ValidatePlan(handover, planJson, knownRepos, pagesMissing, null, 0)

    /// Also with the existing files at or near the file-size limit (path -> lines) and the limit: a task that writes one of them as an
    /// exact path with no write path for a sibling beside it is refused, as a split would be. Null or limit 0 leaves the rule off.
    static member ValidatePlan(handover: Handover, planJson: string, knownRepos: string[], pagesMissing: System.Collections.Generic.IReadOnlyDictionary<string, string[]>, nearLimit: System.Collections.Generic.IReadOnlyDictionary<string, int>, fileLimit: int) : PlanValidation =
        Core.ValidatePlan(handover, planJson, knownRepos, pagesMissing, nearLimit, fileLimit, null)

    /// Also with the popup files that have to be built: each needs exactly one task of its own, and the task of the page that hosts it must depend on that task. Null or empty leaves the rule off.
    static member ValidatePlan(handover: Handover, planJson: string, knownRepos: string[], pagesMissing: System.Collections.Generic.IReadOnlyDictionary<string, string[]>, nearLimit: System.Collections.Generic.IReadOnlyDictionary<string, int>, fileLimit: int, popupFiles: System.Collections.Generic.IReadOnlyList<PopupFile>) : PlanValidation =
        let popups = if isNull popupFiles then [] else List.ofSeq popupFiles
        let sizes = if isNull nearLimit then [] else nearLimit |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
        let pages = if isNull pagesMissing then [] else pagesMissing |> Seq.map (fun kv -> kv.Key, List.ofArray kv.Value) |> List.ofSeq
        match Json.parsePlan planJson with
        | Error es -> PlanValidation(null, es |> List.map (fun e -> "Plan JSON: " + e) |> Array.ofList)
        | Ok plan ->
            match PlanValidator.validateWithPopups (List.ofArray knownRepos) pages popups sizes fileLimit handover plan with
            | Ok vp ->
                let warnings =
                    PlanValidator.splitWarnings sizes fileLimit handover vp.Plan
                    |> List.map (fun (t, f) -> $"{t}: {f} is near the file-size limit and the design's code area for its elements leaves no room for a file beside it, so the plan was let through; the agent must raise a decision to ask for a wider code area if the file has to be split")
                    |> Array.ofList
                PlanValidation(vp, [||], warnings)
            | Error es -> PlanValidation(null, es |> List.map PlanError.describe |> Array.ofList)

    /// The baseline probe's checks: (element, checks) pairs, every in-scope element listed (see Probe.checks).
    static member ProbeChecks(handover: Handover) : (string * ProbeCheck list) list = Probe.checks handover

    /// Judges the probe's outcomes and returns probe.json's text.
    static member JudgeProbe(handover: Handover, commit: string, checks: (string * ProbeCheck list) list, outcomes: VerifyOutcome seq) : string =
        Probe.judge checks (List.ofSeq outcomes) |> Probe.report handover.Id commit |> Probe.toJson

    /// Same, for a split run: the base-branch commit per repo.
    static member JudgeProbe(handover: Handover, commits: System.Collections.Generic.IReadOnlyDictionary<string, string>, checks: (string * ProbeCheck list) list, outcomes: VerifyOutcome seq) : string =
        Probe.judge checks (List.ofSeq outcomes) |> Probe.reportOf handover.Id (commits |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq) |> Probe.toJson

    /// Where a probe check runs: (repo, null), or (null, why it is not run). `repos` is ["."] for a single-repo run.
    static member ProbeRoute(repos: string seq, check: ProbeCheck) : System.Tuple<string, string> =
        match Probe.route (List.ofSeq repos) check with
        | Ok r -> System.Tuple.Create(r, null)
        | Error why -> System.Tuple.Create(null, why)

    /// The ledger outcome of an acceptance run (passed, failed, or unproven when every test was skipped). `counts` is None when there was no readable report.
    static member AcceptanceOutcome(exitCode: int, counts: TestCounts option) : string = TestCounts.acceptanceOutcome exitCode counts

    /// Which visible acceptance tests passed before the run and still pass (and which criteria show nothing new). `baseline` null: the base run gave no results.
    static member StillWorks(handover: Handover, baseline: AcceptanceTestResult list option, reason: string, final: AcceptanceTestResult list) : StillWorksReport =
        StillWorks.compare handover baseline reason final

    /// A run that skipped tests and passed none proved nothing.
    static member ProvedNothing(counts: TestCounts) : bool = TestCounts.provedNothing counts

    /// The refusal text when an in-scope UI criterion has a case with no check of its own; null when none (or the handover does not say).
    static member UnprovenCriteriaRefusal(handover: Handover) : string =
        match AcceptanceChecks.unproven handover with
        | [] -> null
        | items -> AcceptanceChecks.refusal items

    /// One line saying the handover does not record which cases have checks; null when it does (or has no acceptance specs).
    static member AcceptanceChecksNote(handover: Handover) : string = AcceptanceChecks.unknownNote handover |> Option.toObj

    /// Zero-token checks before the planner: why the handover cannot be planned (empty when it can).
    static member PlanPreflight(handover: Handover) : string[] = PlanPreflight.check handover |> Array.ofList

    /// The same checks, one structured issue each (code, element, decision, message, fix), for `factory-s2 check`.
    static member PlanPreflightIssues(handover: Handover) : PlanPreflight.Issue[] = PlanPreflight.issues handover |> Array.ofList

    /// The planner brief's "## Where you may write" section; null when no element is in scope.
    static member WriteScopeBrief(handover: Handover) : string = PlanPreflight.briefSection handover |> Option.toObj

    /// Sorted, deduplicated errors: equal arrays mean an attempt repeated the last one.
    static member NormaliseErrors(errors: string[]) : string[] = PlanPreflight.normalise errors |> Array.ofList

    /// Guidance for errors the planner cannot fix (elements the model lacks); null when none.
    static member PlanGuidance(errors: string[]) : string = PlanPreflight.guidance errors |> Option.toObj

    /// The planner brief's "## Baseline probe" section from probe.json's text; null when there is nothing to say.
    static member ProbeBrief(probeJson: string) : string =
        match Probe.ofJson probeJson with
        | Ok r -> Probe.briefSection r |> Option.toObj
        | Error _ -> null

    /// Plan errors from the probe (tasks that only touch satisfied elements, with no stated reason). A plan that does not
    /// parse gives none here: the validator already reports it. A probe.json that does not parse is itself the error.
    static member ProbePlanErrors(probeJson: string, planJson: string) : string[] =
        match Probe.ofJson probeJson, Json.parsePlan planJson with
        | Error e, _ -> [| e |]
        | Ok r, Ok plan -> Probe.planErrors r plan |> Array.ofList
        | Ok _, Error _ -> [||]

    static member Dispatch(plan: ValidatedPlan) : DispatchPlan = Dispatcher.dispatch plan

    /// Which of the plan's tasks a re-frozen handover re-runs (see Regeneration.between).
    static member Regenerate(before: Handover, plan: ValidatedPlan) : Regeneration =
        Regeneration.between before plan.Handover plan.Plan

    /// Why a run --since cannot reuse the earlier plan (empty when it can): an element added or removed, a changed one no task covers,
    /// another work item or scope. A plan that does not parse gives none here: the validator reports it.
    static member RedraftReasons(before: Handover, after: Handover, planJson: string) : string[] =
        match Json.parsePlan planJson with
        | Ok plan -> Regeneration.redraft before after plan |> Array.ofList
        | Error _ -> [||]

    /// One line per task and reason of a regeneration, for the person.
    static member RegenerationLines(r: Regeneration) : string[] = Regeneration.lines r |> Array.ofList

    static member DispatchJson(d: DispatchPlan) : string = Json.writeDispatch d

    static member HandoverJson(h: Handover) : string = Json.writeHandover h

    static member Queued = TaskState.queued

    static member MaxReviewRounds = TaskState.maxReviewRounds

    static member Transition(limits: Limits, state: TaskState, ev: TaskEvent) : TaskState =
        match TaskState.transition limits state ev with
        | Ok s -> s
        | Error e -> raise (InvalidOperationException($"illegal task transition: {e.Event} in state {e.State}"))

    /// Rebuild state from ledger payloads (JSON produced by EncodeEvent).
    static member Replay(limits: Limits, payloads: string seq) : TaskState =
        let events =
            payloads
            |> Seq.map (fun p ->
                match Json.decodeTaskEvent p with
                | Ok e -> e
                | Error es -> raise (FactoryRejectedException("unreadable task event in ledger", Array.ofList es)))
        match TaskState.replay limits events with
        | Ok s -> s
        | Error e -> raise (InvalidOperationException($"ledger replay hit an illegal transition: {e.Event} in state {e.State}"))

    /// A task's phase and counts from its ledger payloads, replayed with the run's limits. Throws as Replay does.
    static member TaskProgress(limits: Limits, payloads: string seq) : TaskProgressView =
        let phase ph =
            match ph with
            | TestAuthor -> "tests"
            | Implementer _ -> "implementing"
        let view (p: Progress) (ph: string) =
            { Phase = ph
              Turns = p.Turns
              VerifyAttempts = p.VerifyAttempts
              ReviewRounds = p.ReviewRounds
              OpenFindings = List.length p.OpenFindings
              HasCounts = true }
        match Core.Replay(limits, payloads) with
        | Ready (p, ph) -> view p (phase ph)
        | Running (p, ph, _) -> view p (phase ph)
        | Blocked (p, ph, _) -> view p (phase ph)
        | Verifying (p, ph) -> view p (phase ph)
        | Reviewing (p, ph, _, _) -> view p (phase ph)
        | Failed (_, p) -> view p null
        | Passed _ ->
            { Phase = null
              Turns = 0
              VerifyAttempts = 0
              ReviewRounds = 0
              OpenFindings = 0
              HasCounts = false }

    static member EncodeEvent(ev: TaskEvent) : string = Json.encodeTaskEvent ev

    static member DecodeEvent(payload: string) : TaskEvent =
        match Json.decodeTaskEvent payload with
        | Ok e -> e
        | Error es -> raise (FactoryRejectedException("unreadable task event in ledger", Array.ofList es))

    static member DecideMerge(policy: MergePolicy, input: MergeInput) : MergeVerdict = Merge.decide policy input

    static member DefaultMergePolicy = Merge.defaultPolicy
    static member MergeActionFor(policy: MergePolicy, verdict: MergeVerdict) : MergeAction = Merge.action policy verdict
    static member DescribeBlock(block: MergeBlock) : string = Merge.describe block
    static member Approvals(tier: MergeTier, approvers: string list, head: string, comments: PrComment seq) : Approval = Merge.approvals tier approvers head (List.ofSeq comments)
    static member ApproveLine(head: string) : string = Merge.approveLine head
    static member RecordVerified(approvers: string list, comments: PrComment seq, verdict: MergeVerdict) : MergeVerdict = Merge.recordVerified approvers (List.ofSeq comments) verdict

    static member WithBuiltInProtected(listed: PathPattern seq) : PathPattern list = PathPattern.withBuiltIn (List.ofSeq listed)

    static member Matches(pattern: PathPattern, path: string) = PathPattern.matches pattern path

    static member ToList(xs: 'a seq) : 'a list = List.ofSeq xs

    /// Why a changed restore input stops the restore window; empty when it may restore. Null before = new file.
    static member ReviewRestoreInput(path: string, before: string, after: string) : string list =
        let review = if PackageJsonChange.affects path then PackageJsonChange.review else ProjectFileChange.review
        match review path (Option.ofObj before) (Some after) with
        | Ok() -> []
        | Error errors -> errors

    /// The same with a private npm feed: `registries` are (scope or "", url), the ones HEAD's .npmrc names first, then the person's.
    static member ReviewRestoreInput(path: string, before: string, after: string, registries: (string * string) seq) : string list =
        let review = if PackageJsonChange.affects path then PackageJsonChange.reviewWith (Some(List.ofSeq registries)) else ProjectFileChange.review
        match review path (Option.ofObj before) (Some after) with
        | Ok() -> []
        | Error errors -> errors

    /// Errors in the options of a raised decision; empty when they make a real choice. Null recommended = none.
    static member DecisionOptionErrors(options: DecisionOption seq, recommended: string) : string list =
        NeedsDecision.optionErrors (List.ofSeq options) (Option.ofObj recommended)

    /// The answer for the agent, from the designer's chosen option and note (either may be null).
    static member AnswerDecision(nd: NeedsDecision, option: string, note: string) : Result<string, string> =
        NeedsDecision.answer nd (Option.ofObj option) (Option.ofObj note)

    /// A task's end and rounds from its ledger payloads, replayed with the run's limits (as a resume does).
    static member ReplayTrace(limits: Limits, payloads: string seq) : ReplayedTask =
        let events =
            payloads
            |> Seq.map (fun p ->
                match Json.decodeTaskEvent p with
                | Ok e -> e
                | Error es -> raise (FactoryRejectedException("unreadable task event in ledger", Array.ofList es)))
            |> List.ofSeq
        match Trace.replayed limits events with
        | Ok r -> r
        | Error e -> raise (InvalidOperationException($"ledger replay hit an illegal transition: {e.Event} in state {e.State}"))

    /// The task's trace; null while the task is still in flight.
    static member BuildTrace(input: TraceInput) : TaskTrace =
        match Trace.build input with
        | Some t -> t
        | None -> Unchecked.defaultof<TaskTrace>

    /// designc's spelling: stalled | parked | abandoned | gate_failed:<gate>.
    static member CauseToLedger(cause: TraceCause) : string = TraceCause.toLedger cause

    /// A seed that is the same on every machine and run for the same text (unlike string.GetHashCode):
    /// the first 8 hex of hash16, so a resumed run seeds the router the same way.
    static member StableSeed(text: string) : int =
        int (Convert.ToUInt32((Hash16.compute text).Substring(0, 8), 16))

    /// Router.taskSpec with a .NET sequence for the implementer's families.
    static member TaskSpecFor(config: TaskSpecConfig, handover: Handover, task: PlannedTask, role: Role, contextChars: int, implementerFamilies: string seq) : TaskSpec =
        Router.taskSpec config handover task role contextChars (Set.ofSeq implementerFamilies)

    /// Router.route with no learned stats and an Ok budget (phase 2), seeded so the same seed gives the same ladder.
    static member RouteTask(policy: RoutingPolicy, seed: int, spec: TaskSpec, catalog: ModelEntry seq) : RouteOutcome =
        let rng = Random(seed)
        Router.route policy rng.NextDouble Map.empty BudgetState.Ok spec (List.ofSeq catalog)

    /// Router.route with learned stats, then the canary draw from the same seeded rng (after the route draws, so
    /// the ladder does not depend on the share). The flag says the Standard entry was swapped for Frontier.
    static member RouteTaskLearned(policy: RoutingPolicy, seed: int, spec: TaskSpec, catalog: ModelEntry seq, stats: Stats, canaryShare: float) : RouteOutcome * bool =
        Core.RouteTaskBudgeted(policy, seed, spec, catalog, stats, canaryShare, BudgetState.Ok)

    /// RouteTaskLearned under a budget state (phase 4): Downgrade caps the tier at Standard, Blocked refuses.
    static member RouteTaskBudgeted(policy: RoutingPolicy, seed: int, spec: TaskSpec, catalog: ModelEntry seq, stats: Stats, canaryShare: float, budget: BudgetState) : RouteOutcome * bool =
        let rng = Random(seed)
        match Router.route policy rng.NextDouble stats budget spec (List.ofSeq catalog) with
        | RouteOutcome.Routed(ladder, warnings) ->
            let ladder', canary = Router.applyCanary canaryShare rng.NextDouble ladder
            RouteOutcome.Routed(ladder', warnings), canary
        | other -> other, false

    /// Learning.attribute for C#: events in ledger order, a predicate for catalog model ids.
    static member Attribute(known: Func<string, bool>, learnReviewer: bool, events: LearnEvent seq) : Attempt list =
        Learning.attribute known.Invoke learnReviewer (List.ofSeq events)

    /// Learning.fold from empty stats: attempts weighted by age at `now`.
    static member FoldAttempts(now: DateTime, halfLifeDays: float, attempts: Attempt seq) : Stats =
        Learning.fold now halfLifeDays Map.empty (List.ofSeq attempts)

