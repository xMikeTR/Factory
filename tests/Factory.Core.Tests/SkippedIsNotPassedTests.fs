module Factory.Core.Tests.SkippedIsNotPassedTests

open Factory.Core
open Factory.Core.Tests.Support

let private report (statuses: string list) =
    let tests = statuses |> List.mapi (fun i s -> $"""{{"title":"ready k{i}","fullName":"s t{i}","status":"{s}","ancestorTitles":["Home page"],"failureMessages":[]}}""")
    $"""{{"testResults":[{{"name":"/w/a.test.tsx","status":"passed","assertionResults":[{String.concat "," tests}]}}]}}"""

let tests: (string * (unit -> unit)) list =
    [ "skipped is not passed: a run that only skipped tests is unproven, whatever its exit code", fun () ->
          equal "unproven" (TestCounts.acceptanceOutcome 0 (Some { Passed = 0; Failed = 0; Skipped = 4 })) "all skipped"
          equal "passed" (TestCounts.acceptanceOutcome 0 (Some { Passed = 1; Failed = 0; Skipped = 3 })) "one real pass"
          equal "passed" (TestCounts.acceptanceOutcome 0 None) "no counts keeps the exit code"
          equal "failed" (TestCounts.acceptanceOutcome 1 (Some { Passed = 0; Failed = 0; Skipped = 4 })) "failure wins"
          check (not (TestCounts.provedNothing TestCounts.empty)) "an empty run is not 'only skipped'"

      "skipped is not passed: the page check does not count a skipped test as executed", fun () ->
          equal 2 (UiReport.executed "Home" (report [ "passed"; "failed"; "skipped"; "pending"; "todo" ])) "executed"

      "skipped is not passed: the per-test reading lists a skipped test as neither passed nor failed", fun () ->
          let out = P2pResults.marker + "\n" + report [ "passed"; "skipped"; "failed" ]
          match P2pResults.parse "/w" out with
          | Ok r ->
              equal 1 r.Passed.Count "passed"
              equal 1 r.Failed.Count "failed"
          | Error e -> raise (AssertFailed e)

      "p2p outcome: a row whose only results are unproven is unproven, never passed", fun () ->
          equal "unproven" (P2pOutcome.decide false 0 false [ "unproven" ]) "all unproven"
          equal "unproven" (P2pOutcome.decide false 0 false [ "unproven"; "unproven" ]) "all unproven, two"
          equal "passed" (P2pOutcome.decide false 0 false [ "unproven"; "passed" ]) "a real pass in the mix"
          equal "passed" (P2pOutcome.decide false 1 false [ "unproven" ]) "a green command passed"
          equal "passed" (P2pOutcome.decide false 0 false []) "nothing ran"
          equal "failed" (P2pOutcome.decide false 0 false [ "unproven"; "failed" ]) "a failure wins"
          equal "failed" (P2pOutcome.decide false 1 true [ "unproven" ]) "green failed"
          equal "timed_out" (P2pOutcome.decide true 0 false [ "unproven" ]) "timeout wins" ]
