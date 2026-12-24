namespace Factory.Core

type Limits = { MaxTurns: int; MaxVerifyAttempts: int }

/// ReviewRounds: blocking reviews so far (review turns are not Turns); OpenFindings: what the last
/// blocking review found, handed to the fix turn and to the re-review.
type Progress =
    { Turns: int
      VerifyAttempts: int
      ReviewRounds: int
      OpenFindings: Finding list }

/// One answer a designer can pick, by id ("A", "B"), instead of rewording prose.
type DecisionOption =
    { Id: string
      Summary: string
      /// What follows if this option is chosen.
      Consequence: string }

type NeedsDecision =
    { Question: string
      Elements: ElementId list
      /// Why the task stopped: the agent asked, or the configurator saw a stall.
      Source: string
      /// What the designer chooses from. An agent's question always has at least two;
      /// one the factory raises itself (environment, stall) may have none.
      Options: DecisionOption list
      Recommended: string option }

[<RequireQualifiedAccess>]
module NeedsDecision =
    let private idOk (id: string) = id.Length = 1 && System.Char.IsAsciiLetterUpper id.[0]

    /// Why these options are not a choice a designer can make, in words for the agent; empty when they are.
    let optionErrors (options: DecisionOption list) (recommended: string option) : string list =
        let ids = options |> List.map (fun o -> o.Id)
        [ if options.Length < 2 then "give at least two options: a question with one answer is not a decision"
          for o in options do
              if not (idOk o.Id) then $"option id '{o.Id}' must be one capital letter (A, B, C...)"
              if System.String.IsNullOrWhiteSpace o.Summary then $"option {o.Id} needs a summary"
              if System.String.IsNullOrWhiteSpace o.Consequence then $"option {o.Id} needs a consequence"
          for d in ids |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst do
              $"option id {d} is used twice"
          let known = String.concat ", " ids
          match recommended with
          | Some r when not (List.contains r ids) -> $"recommended '{r}' is not one of the options ({known})"
          | _ -> () ]

    /// The answer the agent gets back: the chosen option in full, then the designer's note.
    /// A resolution naming no option falls back to the note (designc may not record options yet).
    let answer (nd: NeedsDecision) (option: string option) (note: string option) : Result<string, string> =
        let withNote (text: string) = match note with Some n when n.Trim() <> "" -> $"{text}\nNote: {n}" | _ -> text
        match option with
        | Some id ->
            match nd.Options |> List.tryFind (fun o -> o.Id = id) with
            | Some o -> Ok(withNote $"Chosen option {o.Id}: {o.Summary}. Consequence: {o.Consequence}")
            | None ->
                let ids = nd.Options |> List.map (fun o -> o.Id) |> String.concat ", "
                Error $"option '{id}' is not one of the options ({ids})"
        | None -> Ok(defaultArg note "resolved in the registry; re-read the handover and decisions")

type VerifyOutcome =
    { Name: string
      ExitCode: int
      DurationMs: int64
      OutputTail: string }

/// What a check run reports when the restore gate (ProjectFileChange) refused the run's changes to
/// the files `dotnet restore` reads: no check ran, so it is neither red nor a failing stash check.
[<RequireQualifiedAccess>]
module RestoreRefusal =
    let name = "restore refused"

    let outcome (reasons: string list) : VerifyOutcome =
        { Name = name; ExitCode = 1; DurationMs = 0L; OutputTail = String.concat "\n" reasons }

    let isRefusal (o: VerifyOutcome) = o.Name = name

/// Why the tests failed before any implementation existed.
type RedKind =
    | BuildFailure
    | AssertionFailure
    /// The tests pass on the existing code but kill a mutant of it: the behaviour exists, the tests pin it.
    | AgainstMutant

/// Proof that the TestAuthor's tests fail against the code as it was before the Implementer
/// started. Only constructible from a run with at least one non-zero outcome: a test that
/// already passes proves nothing about the change.
type RedEvidence =
    private
        { outcomes: VerifyOutcome list
          kind: RedKind }

    member this.Outcomes = this.outcomes
    member this.Kind = this.kind

    static member Create(outcomes: VerifyOutcome list, kind: RedKind) : Result<RedEvidence, string> =
        match outcomes with
        | [] -> Error "no red run outcomes"
        | os when os |> List.forall (fun o -> o.ExitCode = 0) ->
            Error("every test passed before implementation, so none of them proves the change: " + System.String.Join(", ", os |> List.map (fun o -> o.Name)))
        | os -> Ok { outcomes = os; kind = kind }

    /// Tests that all pass on the existing code count when they kill at least one mutant of it.
    static member CreateAgainstMutant(outcomes: VerifyOutcome list, killedMutants: int) : Result<RedEvidence, string> =
        match outcomes with
        | [] -> Error "no red run outcomes"
        | _ when killedMutants < 1 -> Error "the tests pass on the existing code and kill no mutant, so they prove nothing about the change"
        | os -> Ok { outcomes = os; kind = AgainstMutant }

/// What a red run shows, read before it becomes evidence.
type RedReading =
    | Red of RedKind
    | Unrunnable of checks: string list
    | Refused of reasons: string

/// A browser the sandbox does not have, told apart from a test that fails. Playwright says it as one line, "Executable doesn't exist at <path>",
/// which is the line a cut-down output tail loses first. `keep` puts it back from the full output, so the classifier needs only the line:
/// the provider's stack alone is what a browser that exists but crashes or times out prints too, and is not taken for a missing one.
[<RequireQualifiedAccess>]
module MissingBrowser =
    let private line = System.Text.RegularExpressions.Regex(@"Executable doesn't exist at [^\r\n║]*", System.Text.RegularExpressions.RegexOptions.IgnoreCase)

    /// The significant line of the full output, when it has one. Taken before the output is cut to a tail.
    let significantLine (fullOutput: string) : string option =
        let m = line.Match fullOutput
        if m.Success then Some(m.Value.TrimEnd()) else None

    /// The tail, with the significant line put in front when the cut lost it.
    let keep (fullOutput: string) (tail: string) : string =
        match significantLine fullOutput with
        | Some l when not (tail.Contains l) -> l + "\n" + tail
        | _ -> tail

    /// What reaches the classifier: the line itself (every outcome's tail passes through `keep` first).
    let isIn (output: string) : bool = line.IsMatch output

[<RequireQualifiedAccess>]
module private Outcome =

    let matches (pattern: string) (text: string) =
        System.Text.RegularExpressions.Regex.IsMatch(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase)

    /// The sandbox could not run the check: a package source it cannot reach (verify runs with
    /// the network off), a command the image does not have, or a browser it does not have. No code change fixes any.
    let environmental (o: VerifyOutcome) =
        o.ExitCode = 127 || matches @"error NU1301\b" o.OutputTail || MissingBrowser.isIn o.OutputTail

/// Reads the TestAuthor's red run before it becomes evidence.
[<RequireQualifiedAccess>]
module RedRun =

    /// Refused: the restore gate refused the author's project-file changes, so nothing ran; the
    /// author fixes them. Unrunnable: the checks the sandbox could not run. One is enough: it can
    /// never go green, so the Implementer would spend every turn against it. Red: the kind of red
    /// (a compile failure proves less than a failing assertion); RedEvidence.Create still refuses
    /// a run with no red.
    let classify (outcomes: VerifyOutcome list) : RedReading =
        let failed = outcomes |> List.filter (fun o -> o.ExitCode <> 0)
        match outcomes |> List.tryFind RestoreRefusal.isRefusal, failed |> List.filter Outcome.environmental with
        | Some refused, _ -> Refused refused.OutputTail
        | None, [] when failed |> List.exists (fun o -> Outcome.matches @"error (CS|FS)\d+|Build FAILED" o.OutputTail) -> Red BuildFailure
        | None, [] -> Red AssertionFailure
        | None, env -> Unrunnable(env |> List.map (fun o -> o.Name))

/// What the integration checks' failures show.
[<RequireQualifiedAccess>]
type IntegrationReading =
    /// At least one failure the code could fix.
    | CodeFailures
    /// Every failure is the environment's: nothing ran against the code.
    | Unrunnable of checks: string list

/// Reads the failed integration checks before the run ends on them.
[<RequireQualifiedAccess>]
module IntegrationRun =

    /// Besides what a red run counts, the integration command finding no project or solution to run
    /// (MSB1003) is the command's or the repo layout's, not the code's. A red run does not count it:
    /// there, the TestAuthor not having written the test project yet would look the same.
    let private environmental (o: VerifyOutcome) =
        Outcome.environmental o || Outcome.matches @"error MSB1003\b" o.OutputTail
        // A ui: check that could not run (no runner image, no report): nothing was judged, so no code change fixes it.
        || (o.ExitCode = 3 && o.OutputTail.StartsWith "could_not_run:")

    /// Unrunnable only when every failure is the environment's; one failure the code could fix
    /// makes them code failures, so a real failure never hides behind a runner fix.
    let classify (failed: VerifyOutcome list) : IntegrationReading =
        if not failed.IsEmpty && failed |> List.forall environmental then
            IntegrationReading.Unrunnable(failed |> List.map (fun o -> o.Name))
        else IntegrationReading.CodeFailures

/// Who holds the pen. The Implementer phase cannot exist without the red evidence that ended
/// the TestAuthor phase.
type Phase =
    | TestAuthor
    | Implementer of RedEvidence

/// Proof that a task's checks hold. Three gates: the tests were red before implementation, every
/// automated check is green now, and with the implementation stashed at least one check fails
/// again (so the tests exercise the change rather than pass vacuously). Red evidence against a mutant
/// is exempt from that third gate: those tests pin existing behaviour and pass on the stashed code too. The fourth gate, the
/// review, is what turns this into a pass.
[<Sealed>]
type VerifiedEvidence private (attempt: int, green: VerifyOutcome list, red: RedEvidence, stashedImpl: VerifyOutcome list) =
    member _.Attempt = attempt
    member _.Outcomes = green
    member _.Red = red
    member _.StashedImpl = stashedImpl

    static member Create(attempt: int, green: VerifyOutcome list, red: RedEvidence, stashedImpl: VerifyOutcome list) : Result<VerifiedEvidence, string> =
        match green with
        | [] -> Error "no verify outcomes"
        | os when os |> List.exists (fun o -> o.ExitCode <> 0) ->
            let failed = os |> List.filter (fun o -> o.ExitCode <> 0) |> List.map (fun o -> o.Name)
            Error("failed: " + System.String.Join(", ", failed))
        | _ when red.Kind <> AgainstMutant && stashedImpl |> List.forall (fun o -> o.ExitCode = 0 || RestoreRefusal.isRefusal o) ->
            Error "stashed-impl check: with the implementation stashed every test still passes, so the tests do not exercise it"
        | _ -> Ok(VerifiedEvidence(attempt, green, red, stashedImpl))

type FailureReason =
    | TurnBudgetExhausted of turns: int
    | VerifyBudgetExhausted of lastOutcomes: VerifyOutcome list
    | Abandoned of reason: string

type TaskState =
    /// Waiting for the next turn. `Ready {0;0}` is the queued state.
    | Ready of Progress * Phase
    | Running of Progress * Phase * ModelTier
    | Blocked of Progress * Phase * NeedsDecision
    | Verifying of Progress * Phase
    /// Verified, awaiting review. With `Some nd` it is parked for a designer: the review rounds ran
    /// out (`ReviewRounds >= maxReviewRounds`, `OpenFindings` still blocking) or no usable review came back.
    | Reviewing of Progress * Phase * VerifiedEvidence * NeedsDecision option
    | Passed of VerifiedEvidence * ReviewEvidence
    | Failed of FailureReason * Progress

    member this.IsTerminal =
        match this with
        | Passed _
        | Failed _ -> true
        | _ -> false

type TaskEvent =
    | TurnStarted of ModelTier
    | TurnEnded
    | NeedsDecisionRaised of NeedsDecision
    | DecisionBound of DecisionId
    | VerifyRequested
    /// Green run plus the stashed-impl run (empty when green failed and the stash was skipped).
    | VerifyCompleted of green: VerifyOutcome list * stashedImpl: VerifyOutcome list
    /// TestAuthor -> Implementer. Carries the red run, so it cannot be raised without one.
    | TestsAuthored of RedEvidence
    /// Implementer -> TestAuthor: the tests or checks are broken in a way only the TestAuthor's
    /// write paths can fix. The red evidence goes with the phase; the tests need a new red run.
    | ReturnedToTestAuthor of problem: string
    /// One review round of a verified task. Blocking findings send it back, none passes it.
    | ReviewCompleted of ReviewResult
    /// A designer accepts the open findings at the round limit; they go on the PR.
    | ReviewAccepted of note: string * Independence
    /// A designer sends the task back with guidance, for another set of review rounds.
    | ReviewGuided of guidance: string
    | Abandon of reason: string
    /// A passed task is sent back because a check of another task's work found a fault in a file only this task may write. The
    /// feedback is what the finding says; the task starts again as the Implementer with fresh budgets (the fault is not its own doing).
    | Reopened of feedback: string

type TransitionError = { State: string; Event: string }

[<RequireQualifiedAccess>]
module TaskState =

    /// Blocking review rounds a task gets before it parks for a designer.
    let maxReviewRounds = 3

    let queued = Ready({ Turns = 0; VerifyAttempts = 0; ReviewRounds = 0; OpenFindings = [] }, TestAuthor)

    let private name (s: TaskState) =
        match s with
        | Ready _ -> "Ready"
        | Running _ -> "Running"
        | Blocked _ -> "Blocked"
        | Verifying _ -> "Verifying"
        | Reviewing _ -> "Reviewing"
        | Passed _ -> "Passed"
        | Failed _ -> "Failed"

    let private eventName (e: TaskEvent) =
        match e with
        | TurnStarted _ -> "TurnStarted"
        | TurnEnded -> "TurnEnded"
        | NeedsDecisionRaised _ -> "NeedsDecisionRaised"
        | DecisionBound _ -> "DecisionBound"
        | VerifyRequested -> "VerifyRequested"
        | VerifyCompleted _ -> "VerifyCompleted"
        | TestsAuthored _ -> "TestsAuthored"
        | ReturnedToTestAuthor _ -> "ReturnedToTestAuthor"
        | ReviewCompleted _ -> "ReviewCompleted"
        | ReviewAccepted _ -> "ReviewAccepted"
        | ReviewGuided _ -> "ReviewGuided"
        | Abandon _ -> "Abandon"
        | Reopened _ -> "Reopened"

    /// Passed is final except for this one event: a fault found later in a file only this task may write sends it back to the Implementer.
    let private fromPassed (illegal: unit -> Result<TaskState, TransitionError>) (ev: VerifiedEvidence) (event: TaskEvent) : Result<TaskState, TransitionError> =
        match event with
        | Reopened _ -> Ok(Ready({ Turns = 0; VerifyAttempts = 0; ReviewRounds = 0; OpenFindings = [] }, Implementer ev.Red))
        | TurnStarted _
        | TurnEnded
        | NeedsDecisionRaised _
        | DecisionBound _
        | VerifyRequested
        | VerifyCompleted _
        | TestsAuthored _
        | ReturnedToTestAuthor _
        | ReviewCompleted _
        | ReviewAccepted _
        | ReviewGuided _
        | Abandon _ -> illegal ()

    let private fromReady (limits: Limits) (illegal: unit -> Result<TaskState, TransitionError>) (p: Progress) (ph: Phase) (event: TaskEvent) : Result<TaskState, TransitionError> =
        match event with
        | Abandon r -> Ok(Failed(Abandoned r, p))
        | TurnStarted tier ->
            if p.Turns >= limits.MaxTurns then Ok(Failed(TurnBudgetExhausted p.Turns, p))
            else Ok(Running({ p with Turns = p.Turns + 1 }, ph, tier))
        | NeedsDecisionRaised n -> Ok(Blocked(p, ph, n))
        | TestsAuthored red ->
            match ph with
            | TestAuthor -> Ok(Ready(p, Implementer red))
            | Implementer _ -> illegal ()
        | ReturnedToTestAuthor _ ->
            match ph with
            | TestAuthor -> illegal ()
            | Implementer _ -> Ok(Ready(p, TestAuthor))
        | VerifyRequested ->
            match ph with
            | TestAuthor -> illegal ()
            | Implementer _ ->
                if p.VerifyAttempts >= limits.MaxVerifyAttempts then Ok(Failed(VerifyBudgetExhausted [], p))
                else Ok(Verifying({ p with VerifyAttempts = p.VerifyAttempts + 1 }, ph))
        | TurnEnded
        | DecisionBound _
        | VerifyCompleted _
        | ReviewCompleted _
        | ReviewAccepted _
        | ReviewGuided _
        | Reopened _ -> illegal ()

    let private fromRunning (illegal: unit -> Result<TaskState, TransitionError>) (p: Progress) (ph: Phase) (event: TaskEvent) : Result<TaskState, TransitionError> =
        match event with
        | Abandon r -> Ok(Failed(Abandoned r, p))
        | TurnEnded -> Ok(Ready(p, ph))
        | NeedsDecisionRaised n -> Ok(Blocked(p, ph, n))
        | TurnStarted _
        | DecisionBound _
        | VerifyRequested
        | VerifyCompleted _
        | TestsAuthored _
        | ReturnedToTestAuthor _
        | ReviewCompleted _
        | ReviewAccepted _
        | ReviewGuided _
        | Reopened _ -> illegal ()

    let private fromBlocked (illegal: unit -> Result<TaskState, TransitionError>) (p: Progress) (ph: Phase) (event: TaskEvent) : Result<TaskState, TransitionError> =
        match event with
        | Abandon r -> Ok(Failed(Abandoned r, p))
        | DecisionBound _ -> Ok(Ready(p, ph))
        | TurnStarted _
        | TurnEnded
        | NeedsDecisionRaised _
        | VerifyRequested
        | VerifyCompleted _
        | TestsAuthored _
        | ReturnedToTestAuthor _
        | ReviewCompleted _
        | ReviewAccepted _
        | ReviewGuided _
        | Reopened _ -> illegal ()

    let private fromVerifying (limits: Limits) (illegal: unit -> Result<TaskState, TransitionError>) (p: Progress) (ph: Phase) (event: TaskEvent) : Result<TaskState, TransitionError> =
        match event with
        | Abandon r -> Ok(Failed(Abandoned r, p))
        | VerifyCompleted(green, stashed) ->
            match ph with
            | TestAuthor -> illegal ()
            | Implementer red ->
                let greenOk = not green.IsEmpty && green |> List.forall (fun o -> o.ExitCode = 0)
                match VerifiedEvidence.Create(p.VerifyAttempts, green, red, stashed) with
                | Ok ev -> Ok(Reviewing(p, ph, ev, None))
                | Error _ when p.VerifyAttempts >= limits.MaxVerifyAttempts ->
                    Ok(Failed(VerifyBudgetExhausted(if greenOk then stashed else green), p))
                | Error _ when greenOk -> Ok(Ready(p, TestAuthor))
                | Error _ -> Ok(Ready(p, ph))
        | NeedsDecisionRaised n -> Ok(Blocked(p, ph, n)) // a check that could not answer (timed out twice) is not evidence either way
        | ReturnedToTestAuthor problem -> // mutants survived a green verify: the tests are too weak for the change
            if p.VerifyAttempts >= limits.MaxVerifyAttempts then
                Ok(Failed(VerifyBudgetExhausted [ { Name = "mutation"; ExitCode = 1; DurationMs = 0L; OutputTail = problem } ], p))
            else Ok(Ready(p, TestAuthor))
        | TurnStarted _
        | TurnEnded
        | DecisionBound _
        | VerifyRequested
        | TestsAuthored _
        | ReviewCompleted _
        | ReviewAccepted _
        | ReviewGuided _
        | Reopened _ -> illegal ()

    let private fromReviewing (limits: Limits) (illegal: unit -> Result<TaskState, TransitionError>) (p: Progress) (ph: Phase) (ev: VerifiedEvidence) (parked: NeedsDecision option) (event: TaskEvent) : Result<TaskState, TransitionError> =
        let exhausted = p.ReviewRounds >= maxReviewRounds
        let passed (r: ReviewEvidence) = Ok(Passed(ev, r))
        // A fix that a review (or a designer's guidance) asks for must be verifiable: leave one verify attempt for it, or the
        // task would spend a full turn on the fix and fail at VerifyRequested with nothing verified (finding 11).
        let fixable (q: Progress) = { q with VerifyAttempts = min q.VerifyAttempts (max 0 (limits.MaxVerifyAttempts - 1)) }
        match event, parked with
        | Abandon r, _ -> Ok(Failed(Abandoned r, p))
        | ReviewCompleted r, None when not exhausted ->
            let rounds = p.ReviewRounds + 1
            match r.Blocking with
            | [] -> passed { Advisory = r.Advisory; Accepted = []; Independence = r.Independence; Rounds = rounds; Note = None }
            | blocking ->
                let p' = { p with ReviewRounds = rounds; OpenFindings = blocking }
                if rounds >= maxReviewRounds then Ok(Reviewing(p', ph, ev, None)) // a designer decides next
                else
                    match Review.routeFor r.TestsFrozen blocking with
                    | ToTestAuthor -> Ok(Ready(fixable p', TestAuthor))
                    | ToImplementer -> Ok(Ready(fixable p', ph))
                    // Parked exactly as when the rounds run out (so accept and guide work, and guidance buys fresh rounds).
                    | ToDesigner -> Ok(Reviewing({ p' with ReviewRounds = maxReviewRounds }, ph, ev, None))
        | NeedsDecisionRaised n, None -> Ok(Reviewing(p, ph, ev, Some n)) // rounds ran out, or no usable review could be had
        | ReviewAccepted(note, independence), Some _ ->
            passed { Advisory = []; Accepted = p.OpenFindings; Independence = independence; Rounds = p.ReviewRounds; Note = Some note }
        | ReviewGuided _, Some _ -> Ok(Ready(fixable (if exhausted then { p with ReviewRounds = 0 } else p), ph)) // guidance buys fresh rounds only once they ran out
        | (ReviewCompleted _ | NeedsDecisionRaised _ | ReviewAccepted _ | ReviewGuided _), _
        | (TurnStarted _ | TurnEnded | DecisionBound _ | VerifyRequested | VerifyCompleted _ | TestsAuthored _ | ReturnedToTestAuthor _ | Reopened _), _ -> illegal ()

    /// The whole task lifecycle. Budgets and separation of duties are enforced here, not by
    /// agents or prompts. Spec: every test starting "state:".
    /// Transition table (anything not listed is illegal -> Error { State; Event }):
    ///   Failed                     + anything              -> illegal (terminal)
    ///   Passed                     + Reopened feedback     -> Ready(fresh progress, Implementer red) (the only way out of Passed)
    ///   Passed                     + anything else         -> illegal
    ///   any non-terminal           + Abandon r             -> Failed(Abandoned r, progress)
    ///   Ready(p,ph)                + TurnStarted tier      -> Failed(TurnBudgetExhausted) if p.Turns >= MaxTurns
    ///                                                         else Running({p with Turns+1}, ph, tier)
    ///   Running(p,ph,_)            + TurnEnded             -> Ready(p, ph)
    ///   Running(p,ph,_) | Ready    + NeedsDecisionRaised n -> Blocked(p, ph, n)
    ///   Blocked(p,ph,_)            + DecisionBound _       -> Ready(p, ph)
    ///   Ready(p,TestAuthor)        + TestsAuthored red     -> Ready(p, Implementer red)
    ///   Ready(p,Implementer)       + ReturnedToTestAuthor  -> Ready(p, TestAuthor)
    ///   Ready(p,Implementer)       + VerifyRequested       -> Failed(VerifyBudgetExhausted []) if p.VerifyAttempts >= Max
    ///                                                         else Verifying({p with VerifyAttempts+1}, ph)
    ///   Verifying(p,ph)            + NeedsDecisionRaised n -> Blocked(p, ph, n) (a check timed out twice)
    ///   Verifying(p,ph)            + ReturnedToTestAuthor  -> Ready(p, TestAuthor) (mutants survived), or Failed at the attempt limit
    ///   Verifying(p,Implementer r) + VerifyCompleted(g,s)  -> Reviewing(p, ph, ev) if VerifiedEvidence.Create succeeds
    ///                                                      -> Failed(VerifyBudgetExhausted) if attempts used up
    ///                                                      -> Ready(p, TestAuthor) if green but the stash check failed
    ///                                                      -> Ready(p, Implementer r) otherwise
    ///   Reviewing(p,ph,ev,None)    + ReviewCompleted r     -> Passed(ev, review) if nothing blocks; else ReviewRounds+1 and
    ///                                                         Ready(p, TestAuthor) for weak tests, Ready(p, ph) otherwise (both leave at least one
    ///                                                         verify attempt for the fix: VerifyAttempts capped at Max-1),
    ///                                                         or, at maxReviewRounds, Reviewing awaiting a ND (not a turn).
    ///                                                         A frozen-tests review (TestsFrozen): weak tests go to the implementer with the other
    ///                                                         findings, or, when they are the only ones, park like exhausted rounds
    ///   Reviewing(p,None)          + NeedsDecisionRaised n -> Reviewing(.., Some n) (rounds ran out, or no usable review)
    ///   Reviewing(.., Some _)      + ReviewAccepted        -> Passed(ev, open findings accepted)
    ///   Reviewing(.., Some _)      + ReviewGuided          -> Ready(p, ph); ReviewRounds reset only if they had run out
    let transition (limits: Limits) (state: TaskState) (event: TaskEvent) : Result<TaskState, TransitionError> =
        let illegal () = Error { State = name state; Event = eventName event }
        // Outer match on state, inner on event (in the from* functions), no wildcards: adding a case to either DU is a
        // compile error here until the table says what it means.
        match state with
        | Passed(ev, _) -> fromPassed illegal ev event
        | Failed _ -> illegal ()
        | Ready(p, ph) -> fromReady limits illegal p ph event
        | Running(p, ph, _) -> fromRunning illegal p ph event
        | Blocked(p, ph, _) -> fromBlocked illegal p ph event
        | Verifying(p, ph) -> fromVerifying limits illegal p ph event
        | Reviewing(p, ph, ev, parked) -> fromReviewing limits illegal p ph ev parked event

    /// Rebuild a task's state from its ledger events. This is how a restarted runner resumes.
    let replay (limits: Limits) (events: TaskEvent seq) : Result<TaskState, TransitionError> =
        events
        |> Seq.fold (fun acc e -> acc |> Result.bind (fun s -> transition limits s e)) (Ok queued)
