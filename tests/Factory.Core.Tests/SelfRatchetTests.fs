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
          let next = SelfRatchet.update b [ size "src/B.cs" 999 ] (fns [ m "a.cs" "T.old" 1 9 None ])
          equal [] next.FrozenFiles "B.cs is no longer frozen"
          equal (Some 90.0) (List.head next.Functions).CrapValue "T.old keeps its measured baseline (81 + 9)" ]
