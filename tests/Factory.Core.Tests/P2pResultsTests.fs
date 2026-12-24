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
      "per-test: a failing test already red on the baseline is not a regression, a new failing one is", fun () ->
          let baseline = Set.ofList [ "src/a.test.ts :: adds" ]
          match P2pResults.parse "/n" (report "/n" [ "src/a.test.ts", "adds"; "src/b.test.ts", "subtracts" ] []) with
          | Ok now ->
              equal [ "src/b.test.ts :: subtracts" ] (P2pResults.regressions baseline now) "regression"
              equal [ "src/a.test.ts :: adds" ] (P2pResults.alreadyRed baseline now) "ignored, listed"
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
