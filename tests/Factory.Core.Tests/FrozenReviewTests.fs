module Factory.Core.Tests.FrozenReviewTests

open System.Text.Json.Nodes
open Factory.Core
open Factory.Core.Tests.Support

// A task with no testWrites has frozen tests: a review of it carries "tests_frozen". The flag is set through the JSON
// the ledger holds, which is also how a resumed run sees it.
let private limits = { MaxTurns = 9; MaxVerifyAttempts = 9 }
let private outcome name code = { Name = name; ExitCode = code; DurationMs = 10L; OutputTail = "" }
let private red = match RedEvidence.Create([ outcome "a" 1 ], AssertionFailure) with Ok r -> r | Error e -> failwith e
let private finding cat = { Category = cat; File = "src/Q.cs"; Line = 4; Message = "m" }
let private review blocking = ReviewCompleted { Blocking = blocking; Advisory = []; Independence = Independent; TestsFrozen = false }

let private frozen (e: TaskEvent) =
    let o = JsonNode.Parse(Json.encodeTaskEvent e).AsObject()
    o.["tests_frozen"] <- JsonValue.Create true
    match Json.decodeTaskEvent (o.ToJsonString()) with Ok x -> x | Error es -> failwithf "%A" es

let private verified =
    [ TestsAuthored red; TurnStarted Standard; TurnEnded; VerifyRequested; VerifyCompleted([ outcome "a" 0 ], [ outcome "a" 1 ]) ]

let private nd = { Question = "q"; Elements = []; Source = "reviewer"; Options = []; Recommended = None }

let tests: (string * (unit -> unit)) list =
    [ "frozen review: weak tests with other blocking findings go to the implementer, and the weak ones stay open", fun () ->
          let s = TaskState.replay limits (verified @ [ frozen (review [ finding WeakTests; finding Security ]) ])
          check (match s with
                 | Ok(Ready(p, Implementer _)) -> p.ReviewRounds = 1 && p.OpenFindings = [ finding WeakTests; finding Security ]
                 | _ -> false) $"%A{s}"

      "frozen review: only weak tests parks the task for a designer, never the test author, never abandons", fun () ->
          let s = TaskState.replay limits (verified @ [ frozen (review [ finding WeakTests ]) ])
          check (match s with
                 | Ok(Reviewing(p, Implementer _, _, None)) -> p.ReviewRounds = TaskState.maxReviewRounds && p.OpenFindings = [ finding WeakTests ]
                 | _ -> false) $"parks like exhausted rounds: %A{s}"
          check (Result.isError (TaskState.replay limits (verified @ [ frozen (review [ finding WeakTests ]); review [] ]))) "no further review before the designer"

      "frozen review: the parked review is answered as when the rounds run out", fun () ->
          let parked = verified @ [ frozen (review [ finding WeakTests ]); NeedsDecisionRaised nd ]
          check (match TaskState.replay limits parked with Ok(Reviewing(_, _, _, Some n)) -> n = nd | _ -> false) "parked"
          check (match TaskState.replay limits (parked @ [ ReviewAccepted("tests are fine", Independent) ]) with
                 | Ok(Passed(_, r)) -> r.Accepted = [ finding WeakTests ] && r.Note = Some "tests are fine"
                 | _ -> false) "accepted with a note keeps the finding on the PR"
          check (match TaskState.replay limits (parked @ [ ReviewGuided "do X" ]) with
                 | Ok(Ready(p, Implementer _)) -> p.ReviewRounds = 0
                 | _ -> false) "guidance goes to the implementer with fresh rounds"
          check (match TaskState.replay limits (parked @ [ Abandon "rejected" ]) with Ok(Failed(Abandoned _, _)) -> true | _ -> false) "rejected"

      "frozen review: a review of tasks with testWrites is routed as before", fun () ->
          let s = TaskState.replay limits (verified @ [ review [ finding WeakTests ] ])
          check (match s with Ok(Ready(_, TestAuthor)) -> true | _ -> false) $"%A{s}"

      "frozen review: the flag is in the ledger row only when set, and survives a round trip", fun () ->
          let plain = Json.encodeTaskEvent (review [ finding WeakTests ])
          check (not (plain.Contains "tests_frozen")) "absent when false"
          let set = frozen (review [ finding WeakTests ])
          let text = Json.encodeTaskEvent set
          check (text.Contains "tests_frozen") "written when true"
          equal (Ok set) (Json.decodeTaskEvent text) "round trip" ]
