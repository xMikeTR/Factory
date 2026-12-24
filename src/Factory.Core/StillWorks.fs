namespace Factory.Core

/// One acceptance test as a run's report gave it: the frozen spec path, the exact test title, and passed | failed | skipped.
type AcceptanceTestResult = { File: string; Title: string; Status: string }

/// A criterion whose every passing proving test already passed on the untouched base: this run shows nothing new for it.
type StillWorksReport =
    { /// False when the visible tests were not run on the base (could not run, no report, timed out): nothing is labelled.
      Known: bool
      /// Tests that passed before the run and pass now: (spec path, test title).
      Labelled: (string * string) list
      /// Criteria whose every passing proving test is in `Labelled`.
      Warned: string list
      /// What a person reads: the run summary, `explain` and the PR text.
      Lines: string list }

[<RequireQualifiedAccess>]
module StillWorks =
    let private passed (r: AcceptanceTestResult) = r.Status = "passed"

    /// A test is "still works" only if it passed on the base AND passes now. A red or skipped test on the base (the page does not exist yet)
    /// is the normal case and says nothing. `baseline` is None when the base run did not give results, with the reason it could not.
    /// Visible tests only: holdouts are never in either list.
    let compare (h: Handover) (baseline: AcceptanceTestResult list option) (reason: string) (final: AcceptanceTestResult list) : StillWorksReport =
        match baseline with
        | None ->
            { Known = false; Labelled = []; Warned = []
              Lines = [ $"Which acceptance tests already passed before this run is unknown: the visible tests could not be run on the untouched base ({reason})." ] }
        | Some before ->
            let key (r: AcceptanceTestResult) = r.File, r.Title
            let before' = before |> List.filter passed |> List.map key |> Set.ofList
            let now = final |> List.filter passed |> List.map key |> Set.ofList
            let labelled = Set.intersect before' now
            let perCriterion =
                [ for c in (defaultArg h.AcceptanceChecks [] |> List.sortBy (fun c -> c.Criterion)) do
                      // the proving cases that pass now: a case with no check of its own proves nothing
                      let passing = [ for k in c.Cases do if k.Assertions > 0 && now.Contains((c.Spec, k.Test)) then yield (c.Spec, k.Test) ]
                      let old = passing |> List.filter labelled.Contains
                      if not passing.IsEmpty && not old.IsEmpty then yield c.Criterion, passing.Length, old.Length ]
            let warned = perCriterion |> List.filter (fun (_, n, k) -> n = k) |> List.map (fun (c, _, _) -> c)
            let lines =
                [ if not labelled.IsEmpty then
                      yield $"{labelled.Count} of {now.Count} passing acceptance tests already passed before this run (still works)."
                  for (c, n, k) in perCriterion do
                      if k = n then
                          yield $"{c}: every passing test that proves it already passed before this run, so this run shows nothing new for it."
                      else
                          yield $"{c}: {k} of {n} passing tests already passed before this run (still works)." ]
            { Known = true; Labelled = Set.toList labelled; Warned = warned; Lines = lines }
