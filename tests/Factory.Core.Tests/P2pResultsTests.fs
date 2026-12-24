module Factory.Core.Tests.P2pResultsTests

open Factory.Core
open Factory.Core.Tests.Support

let private report (root: string) (failed: (string * string) list) (passed: (string * string) list) =
    let one status (file: string, name: string) =
        $"""{{"name":"{root}/{file}","status":"{status}","message":"","assertionResults":[{{"title":"{name}","fullName":"{name}","status":"{status}","failureMessages":["boom\nat x"]}}]}}"""
    let files = (failed |> List.map (one "failed")) @ (passed |> List.map (one "passed"))
    $"""some output\n{P2pResults.marker}\n{{"success":{(if failed.IsEmpty then "true" else "false")},"testResults":[{String.concat "," files}]}}"""

let tests : (string * (unit -> unit)) list =
    [ "per-test: the wrapped command keeps the exit code and prints the report after the marker, only for plain vitest calls", fun () ->
          let w = P2pResults.wrap "npx vitest related --run --passWithNoTests 'src/a.ts'"
          check (w.IsSome) "wrapped"
          check (w.Value.Contains "--reporter=json" && w.Value.EndsWith "exit $s") "json, exit code kept"
          check (w.Value.Contains P2pResults.rootMarker && w.Value.Contains "pwd -P") "prints its own root"
          check (P2pResults.wrap "cd 'web' && npx vitest run --project ui-page").IsSome "cd prefix"
          equal None (P2pResults.wrap "dotnet test 'a.csproj'") "dotnet"
          equal None (P2pResults.wrap "npx vitest run --reporter=junit") "own reporter"
          equal None (P2pResults.wrap "npx vitest run | tee x") "pipe"
          equal None (P2pResults.wrap "node --test") "node"
      "per-test: failed tests are read as file :: name, relative to the root", fun () ->
          let out = report "/w/co" [ "src/a.test.ts", "adds" ] [ "src/b.test.ts", "subtracts" ]
          match P2pResults.parse "/w/co" out with
          | Ok r ->
              equal (Set.ofList [ "src/a.test.ts :: adds" ]) r.Failed "failed"
              equal 2 r.Total "total"
          | Error e -> failwith e
      "per-test: judged against what passed on the baseline: red-then-red is ignored, passed-then-red is a regression, never-seen red is listed as new", fun () ->
          let base' = report "/b" [ "src/a.test.ts", "adds" ] [ "src/b.test.ts", "subtracts" ]
          let baseline = match P2pResults.parse "/b" base' with Ok r -> P2pResults.baselineOf r | Error e -> failwith e
          match P2pResults.parse "/n" (report "/n" [ "src/a.test.ts", "adds"; "src/b.test.ts", "subtracts"; "src/b.test.ts", "brand new" ] []) with
          | Ok now ->
              let j = P2pResults.judge baseline now
              equal [ "src/b.test.ts :: subtracts" ] j.Regressions "regression"
              equal [ "src/a.test.ts :: adds" ] j.AlreadyRed "ignored, listed"
              equal [ "src/b.test.ts :: brand new" ] j.NewRed "a test that did not exist is not a regression"
          | Error e -> failwith e
      "per-test: a suite that did not load at the baseline and loads now with red tests is not a regression", fun () ->
          let suiteDown = P2pResults.marker + "\n" + """{"success":false,"testResults":[{"name":"/b/src/page.test.ts","status":"failed","message":"Cannot find module","assertionResults":[]}]}"""
          let baseline = match P2pResults.parse "/b" suiteDown with Ok r -> P2pResults.baselineOf r | Error e -> failwith e
          match P2pResults.parse "/n" (report "/n" [ "src/page.test.ts", "renders"; "src/page.test.ts", "saves" ] []) with
          | Ok now ->
              let j = P2pResults.judge baseline now
              equal [] j.Regressions "no regression"
              equal 2 j.NewRed.Length "listed as new red"
          | Error e -> failwith e
      "per-test: a suite with passed tests at the baseline that does not load now is a regression", fun () ->
          let baseline = match P2pResults.parse "/b" (report "/b" [ "src/a.test.ts", "adds" ] [ "src/page.test.ts", "renders" ]) with Ok r -> P2pResults.baselineOf r | Error e -> failwith e
          let suiteDown = P2pResults.marker + "\n" + """{"success":false,"testResults":[{"name":"/n/src/page.test.ts","status":"failed","message":"Cannot find module","assertionResults":[]}]}"""
          match P2pResults.parse "/n" suiteDown with
          | Ok now -> equal [ "src/page.test.ts :: (suite did not run)" ] (P2pResults.judge baseline now).Regressions "regression"
          | Error e -> failwith e
      "per-test: the root is the one the run printed in its own sandbox, so a path map that is not the identity still gives equal keys", fun () ->
          let mapped (root: string) = $"{P2pResults.rootMarker} {root}\n{P2pResults.rootMarker} {root}\n" + report root [ "src/a.test.ts", "adds" ] []
          // the host checkout is C:\runs\co, the sandbox sees /work; the baseline checkout is another host path mapped to the same /work
          match P2pResults.parse "C:\\runs\\co" (mapped "/work"), P2pResults.parse "C:\\runs\\baseline" (mapped "/work") with
          | Ok a, Ok b ->
              equal (Set.ofList [ "src/a.test.ts :: adds" ]) a.Failed "task"
              equal a.Failed b.Failed "same key on both sides"
          | _ -> failwith "unreadable"
      "per-test: a symlinked worktree is stripped through either printed root", fun () ->
          let out = $"{P2pResults.rootMarker} /link/co\n{P2pResults.rootMarker} /real/co\n" + report "/real/co" [ "src/a.test.ts", "adds" ] []
          match P2pResults.parse "/x" out with
          | Ok r -> equal (Set.ofList [ "src/a.test.ts :: adds" ]) r.Failed "realpath root"
          | Error e -> failwith e
      "per-test: a report that is missing or unreadable is an error, never an empty failure set", fun () ->
          check (Result.isError (P2pResults.parse "/n" "no marker here")) "no marker"
          check (Result.isError (P2pResults.parse "/n" (P2pResults.marker + "\nnot json"))) "not json"
          check (Result.isError (P2pResults.parse "/n" (P2pResults.marker + "\n{\"x\":1}"))) "wrong shape"
      "per-test: a file that failed to load counts as a failed suite", fun () ->
          let out = P2pResults.marker + "\n" + """{"success":false,"testResults":[{"name":"/n/src/a.test.ts","status":"failed","message":"Cannot find module","assertionResults":[]}]}"""
          match P2pResults.parse "/n" out with
          | Ok r -> equal (Set.ofList [ "src/a.test.ts :: (suite did not run)" ]) r.Failed "suite"
          | Error e -> failwith e
      "per-test: the root follows a cd prefix", fun () ->
          equal "/w/co/web" (P2pResults.rootOf "/w/co" "cd 'web' && npx vitest run") "cd"
          equal "/w/co" (P2pResults.rootOf "/w/co" "npx vitest run") "none"
      "fail fast: vitest and playwright get their stop-after-one flag, anything else is left alone", fun () ->
          equal (Some "npx vitest run --bail=1 --project ui-page x.test.tsx") (FailFast.apply "npx vitest run --project ui-page x.test.tsx") "vitest run"
          equal (Some "cd 'w' && npx vitest related --bail=1 --run 'a.ts'") (FailFast.apply "cd 'w' && npx vitest related --run 'a.ts'") "related"
          equal (Some "npx playwright test --max-failures=1 AC-1.spec.ts") (FailFast.apply "npx playwright test AC-1.spec.ts") "playwright"
          equal None (FailFast.apply "npx vitest run --bail=3 x") "own bail"
          equal None (FailFast.apply "npx playwright test --max-failures=2") "own max-failures"
          equal None (FailFast.apply "dotnet test 'a.csproj'") "dotnet"
          equal None (FailFast.apply "npx vitest run && npx vitest run") "two calls"
          equal None (FailFast.apply "npx vitest run && npx playwright test") "two runners"
          equal None (FailFast.apply "pytest -x") "other"
      "affected: vitest related can leave out tests another check already runs", fun () ->
          let withVitest = """{"devDependencies":{"vitest":"5.1.0"}}"""
          let r = Affected.vitestRelatedWith [ "**/ui-contract/tests/orders.*page.test.tsx" ] [ "package.json", withVitest ] [ "src/x.ts" ]
          equal [ "", [ "src/x.ts" ], "npx vitest related --run --passWithNoTests --exclude '**/ui-contract/tests/orders.*page.test.tsx' 'src/x.ts'" ] r "exclude" ]
