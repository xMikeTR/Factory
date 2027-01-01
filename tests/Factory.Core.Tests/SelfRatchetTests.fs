module Factory.Core.Tests.SelfRatchetTests

open Factory.Core
open Factory.Core.Tests.Support

let private m file name line cc cov : FunctionMetrics =
    { File = file; Name = name; Line = line; Cyclomatic = cc; Lines = 10; Coverage = cov }
let private size path n : SelfSize = { FilePath = path; LineCount = n }
let private fns ms = SelfRatchet.functions ms
let private empty : SelfBaseline = { FrozenFiles = []; Functions = [] }
let private baselineOf ms : SelfBaseline = { FrozenFiles = []; Functions = fns ms }
let private rules vs = vs |> List.map (fun (v: SelfViolation) -> v.Where, v.Rule)

let tests: (string * (unit -> unit)) list =
    [ "self-ratchet size: a new file over 1000 lines fails", fun () ->
          let vs = SelfRatchet.check empty [ size "src/A.cs" 1001 ] []
          equal [ "src/A.cs", "size" ] (rules vs) "new file"
      "self-ratchet size: a frozen file may stay or shrink, never grow", fun () ->
          let b = { empty with FrozenFiles = [ size "src/B.cs" 1200 ] }
          equal [] (rules (SelfRatchet.check b [ size "src/B.cs" 1200 ] [])) "same"
          equal [] (rules (SelfRatchet.check b [ size "src/B.cs" 1100 ] [])) "shrank"
          let grew = SelfRatchet.check b [ size "src/B.cs" 1201 ] []
          equal [ "src/B.cs", "size" ] (rules grew) "grew"
          equal "src/B.cs: 1201 lines > baseline 1200 (size ratchet)" (List.head grew).Text "message names file, rule and numbers"
      "self-ratchet size: a file under the limit may not cross it", fun () ->
          equal [ "src/C.cs", "size" ] (rules (SelfRatchet.check empty [ size "src/C.cs" 1001 ] [])) "crossed"
          equal [] (rules (SelfRatchet.check empty [ size "src/C.cs" 1000 ] [])) "exactly the limit"
      "self-ratchet crap: a new function over 30 fails", fun () ->
          // complexity 12, 50% covered: 144 * 0.125 + 12 = 30 (not over); 10% covered: 144 * 0.729 + 12 = 116.98
          let now = fns [ m "a.cs" "T.ok" 1 12 (Some 0.5); m "a.cs" "T.bad" 20 12 (Some 0.1) ]
          let vs = SelfRatchet.check empty [] now
          equal [ "a.cs", "crap"; "a.cs", "crap-count" ] (rules vs) "only the bad one, plus the file count"
          check ((List.head vs).Text.Contains "T.bad" && (List.head vs).Text.Contains "116.98") "names the function and the number"
      "self-ratchet crap: a new uncovered function is judged at 0%", fun () ->
          // complexity 6, no data: 36 + 6 = 42 > 30. Complexity 5: 25 + 5 = 30, not over (and not tracked).
          let vs = SelfRatchet.check empty [] (fns [ m "a.cs" "T.six" 1 6 None; m "a.cs" "T.five" 20 5 None ])
          equal [ "a.cs", "crap"; "a.cs", "crap-count" ] (rules vs) "six fails, five is fine"
          check ((List.head vs).Text.Contains "judged at 0%") "says it was judged at 0%"
      "self-ratchet crap: an existing uncovered function is skipped", fun () ->
          let b = baselineOf [ m "a.cs" "T.old" 1 9 None ]
          // more complex now but still no coverage data: skipped, and its baseline value still counts in the file
          equal [] (rules (SelfRatchet.check b [] (fns [ m "a.cs" "T.old" 1 15 None ]))) "skipped"
      "self-ratchet crap: an uncovered existing function is judged at its complexity as a lower bound", fun () ->
          let b = baselineOf [ m "a.cs" "T.old" 1 6 None ] // baseline 42 (worst case)
          let vs = SelfRatchet.check b [] (fns [ m "a.cs" "T.old" 1 50 None ])
          equal [ "a.cs", "crap" ] (rules vs) "cc 50 > baseline 42 fails without coverage"
          // was under 30 (cc 12, 90% covered: 144 * 0.001 + 12 = 12.14), now complexity 31 with no data: crossed the limit
          let b2 = baselineOf [ m "a.cs" "T.low" 1 12 (Some 0.9) ]
          equal [ "a.cs", "crap"; "a.cs", "crap-count" ] (rules (SelfRatchet.check b2 [] (fns [ m "a.cs" "T.low" 1 31 None ]))) "crossed 30"
          // the per-file count uses max(baseline, cc): another function frozen at 42 now at cc 50 (fails above); a second file function stays
          let b3 = baselineOf [ m "a.cs" "T.a" 1 6 None; m "a.cs" "T.b" 20 6 (Some 0.9) ]
          let now = fns [ m "a.cs" "T.a" 1 6 None; m "a.cs" "T.b" 20 31 None ]
          check (rules (SelfRatchet.check b3 [] now) |> List.contains ("a.cs", "crap-count")) "count rises via cc lower bound"
      "self-ratchet crap: CRAP is compared unrounded", fun () ->
          // complexity 12: coverage 0.5 gives exactly 30; find a coverage just under it giving a value in (30, 30.005)
          let cov = 0.5 - 0.004 / 144.0 / 0.75 // CRAP = 144 * (1-cov)^3 + 12 is about 30.004
          let f = fns [ m "a.cs" "T.new" 1 12 (Some cov) ]
          let c = (List.head f).CrapValue.Value
          check (c > 30.0 && c < 30.005) "about 30.004"
          equal [ "a.cs", "crap"; "a.cs", "crap-count" ] (rules (SelfRatchet.check empty [] f)) "new function at 30.004 fails"
          // stored exact, so an unchanged function never fails against it
          let stored = SelfRatchet.update true empty [] f
          equal (Some c) (List.head stored.Functions).CrapValue "stored exact"
          equal [] (rules (SelfRatchet.check stored [] f)) "unchanged vs its exact baseline"
      "self-ratchet crap: an exact 30 passes despite floating-point error", fun () ->
          // complexity 18, 1/3 uncovered: 324 / 27 + 18 = 30 exactly, computed as 30.000000000000004
          let f = fns [ m "a.cs" "T.edge" 1 18 (Some (2.0 / 3.0)) ]
          equal [] (rules (SelfRatchet.check empty [] f)) "exactly 30 is not over"
      "self-ratchet crap: a rise smaller than any rounding step fails", fun () ->
          // complexity 6, 1 of 107 lines covered scores about 41.00006; one more uncovered line gives about 41.00923
          let was = fns [ m "a.cs" "T.big" 1 6 (Some (1.0 / 107.0)) ]
          let now = fns [ m "a.cs" "T.big" 1 6 (Some (1.0 / 108.0)) ]
          let b = SelfRatchet.update true empty [] was
          let vs = SelfRatchet.check b [] now
          equal [ "a.cs", "crap" ] (rules vs) "41.00923 > 41.00006 fails"
          check ((List.head vs).Text.Contains "CRAP 41.01 > baseline 41 ") "the message shows the rise"
          let close = SelfRatchet.check (SelfRatchet.update true empty [] (fns [ m "a.cs" "T.c" 1 31 (Some (299.0 / 300.0)) ])) [] (fns [ m "a.cs" "T.c" 1 31 (Some (298.0 / 299.0)) ])
          equal [ "a.cs", "crap" ] (rules close) "a rise in the 7th decimal fails"
          check (not ((List.head close).Text.Contains "31.000036 > baseline 31.000036")) "and is shown as a rise"
      "self-ratchet update: a plain update never raises a stored value", fun () ->
          let was = fns [ m "a.cs" "T.big" 1 13 (Some 0.5) ] // 34.125
          let b = SelfRatchet.update true empty [] was
          let stored = (List.head b.Functions).CrapValue.Value
          let noisy = [ { (List.head was) with CrapValue = Some(stored + 1e-12) } ]
          equal [] (rules (SelfRatchet.check b [] noisy)) "float noise passes the check"
          equal (Some stored) (List.head (SelfRatchet.update false b [] noisy).Functions).CrapValue "and is not written"
          let small = baselineOf [ m "a.cs" "T.small" 1 12 (Some 1.0) ] // fully covered: 12
          let grown = fns [ m "a.cs" "T.small" 1 13 None ] // no coverage data, at least 13
          equal [] (rules (SelfRatchet.check small [] grown)) "under 30 passes"
          equal (Some 12.0) (List.head (SelfRatchet.update false small [] grown).Functions).CrapValue "uncovered growth not written"
          let lower = fns [ m "a.cs" "T.big" 1 13 (Some 0.9) ]
          check ((List.head (SelfRatchet.update false b [] lower).Functions).CrapValue.Value < stored) "a lower score is written"
      "self-ratchet update: an agreed raise of a function without coverage is recorded", fun () ->
          let b = baselineOf [ m "a.cs" "T.old" 1 6 None ] // stored worst case 42
          let now = fns [ m "a.cs" "T.old" 1 50 None ]
          equal [ "a.cs", "crap" ] (rules (SelfRatchet.check b [] now)) "cc 50 > 42 fails"
          equal b.Functions (SelfRatchet.update false b [] now).Functions "a plain update keeps the stored worst case 42"
          let next = SelfRatchet.update true b [] now
          equal [] (rules (SelfRatchet.check next [] now)) "after --update --allow-raise the same check passes"
      "self-ratchet crap: an existing over-30 function may not get worse", fun () ->
          let b = baselineOf [ m "a.cs" "T.old" 1 12 (Some 0.1) ] // 116.98
          equal [] (rules (SelfRatchet.check b [] (fns [ m "a.cs" "T.old" 1 12 (Some 0.1) ]))) "same"
          equal [] (rules (SelfRatchet.check b [] (fns [ m "a.cs" "T.old" 1 12 (Some 0.5) ]))) "better"
          let worse = SelfRatchet.check b [] (fns [ m "a.cs" "T.old" 1 13 (Some 0.1) ])
          equal [ "a.cs", "crap" ] (rules worse) "worse"
          check ((List.head worse).Text.Contains "baseline 116.98") "names the baseline"
      "self-ratchet crap: an existing function under 30 may not cross it", fun () ->
          let b = baselineOf [ m "a.cs" "T.old" 1 12 (Some 0.5) ] // 30.0
          let vs = SelfRatchet.check b [] (fns [ m "a.cs" "T.old" 1 12 (Some 0.4) ]) // 144 * 0.216 + 12 = 43.1
          equal [ "a.cs", "crap"; "a.cs", "crap-count" ] (rules vs) "crossed: the function and the file count"
      "self-ratchet crap: the key ignores line numbers and keeps overloads apart", fun () ->
          let b = baselineOf [ m "a.cs" "T.old" 1 12 (Some 0.1); m "a.cs" "T.Over" 30 12 (Some 0.1); m "a.cs" "T.Over" 50 12 (Some 0.9) ]
          // everything moved down 100 lines and the overloads swapped places in the report: same keys, same values
          let moved = fns [ m "a.cs" "T.old" 101 12 (Some 0.1); m "a.cs" "T.Over" 130 12 (Some 0.1); m "a.cs" "T.Over" 150 12 (Some 0.9) ]
          equal [] (rules (SelfRatchet.check b [] moved)) "moved, not changed"
          equal 3 (moved |> List.map (fun f -> f.FnKey) |> List.distinct |> List.length) "three distinct keys"
      "self-ratchet update: keeps the baseline of a function without coverage and drops a file that shrank under the limit", fun () ->
          let b = { FrozenFiles = [ size "src/B.cs" 1200 ]; Functions = fns [ m "a.cs" "T.old" 1 9 (Some 0.0) ] }
          let next = SelfRatchet.update false b [ size "src/B.cs" 999 ] (fns [ m "a.cs" "T.old" 1 9 None ])
          equal [] next.FrozenFiles "B.cs is no longer frozen"
          equal (Some 90.0) (List.head next.Functions).CrapValue "T.old keeps its measured baseline (81 + 9)" ]
