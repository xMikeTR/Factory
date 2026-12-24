module Factory.Core.Tests.FileSizeTests

open Factory.Core
open Factory.Core.Tests.Support

let private f path lines b = { Path = path; Lines = lines; Base = b }
let private kinds vs = vs |> List.map (fun (v: FileSizeViolation) -> v.File.Path, v.Kind)

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private handover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es
let private plan =
    match Json.parsePlan (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "plan.json"))) with
    | Ok p -> p
    | Error es -> failwithf "%A" es
let private splitErrors sizes (pl: Plan) =
    match PlanValidator.validateWithFiles [] [] sizes 1000 handover pl with
    | Ok _ -> []
    | Error es -> es |> List.filter (function SplitHasNowhereToGo _ -> true | _ -> false)
/// T-001 writes the exact file instead of its folder glob.
let private exactPlan (writes: string list) =
    { plan with Tasks = plan.Tasks |> List.map (fun t -> if t.Id = TaskId "T-001" then { t with Writes = writes |> List.map PathPattern.createOrFail } else t) }

/// The Bookings DB element's code areas replaced: a narrow design leaves no room for a file beside the one it names.
let private withAreas (areas: string list) =
    { handover with Elements = handover.Elements |> List.map (fun e -> if e.Id.Value.Contains "Bookings DB" then { e with CodeAreas = areas |> List.map PathPattern.createOrFail } else e) }
let private splitErrorsIn (h: Handover) sizes (pl: Plan) =
    match PlanValidator.validateWithFiles [] [] sizes 1000 h pl with
    | Ok _ -> []
    | Error es -> es |> List.filter (function SplitHasNowhereToGo _ -> true | _ -> false)
let private exactAreas = [ "src/Bookings.Data/Repo.cs"; "db/migrations/**"; "tests/Bookings.Data.Tests/RepoTests.cs" ]

let private big0 = [ "src/Bookings.Data/Repo.cs", 980 ]

let tests: (string * (unit -> unit)) list =
    [ "file size: lines are counted by newline, with an unterminated last line counting", fun () ->
          equal 0 (FileSize.countLines "") "empty"
          equal 1 (FileSize.countLines "a") "no newline"
          equal 1 (FileSize.countLines "a\n") "one line"
          equal 2 (FileSize.countLines "a\nb") "two"
          equal 3 (FileSize.countLines "a\r\n\r\nb\r\n") "crlf"
      "file size: at or under the limit is always fine", fun () ->
          equal [] (FileSize.check 1000 [ f "a.cs" 1000 None; f "b.fs" 3 (Some 5000) ]) "exactly the limit, and a file that shrank under it"
      "file size: a new file over the limit fails", fun () ->
          equal [ "a.cs", NewOver ] (FileSize.check 1000 [ f "a.cs" 1001 None ] |> kinds) "new over"
      "file size: a file at or under the limit may not cross it", fun () ->
          equal [ "a.ts", Crossed ] (FileSize.check 1000 [ f "a.ts" 1001 (Some 1000) ] |> kinds) "1000 -> 1001"
          equal [ "a.ts", Crossed ] (FileSize.check 1000 [ f "a.ts" 2000 (Some 10) ] |> kinds) "a jump"
      "file size: a file already over the limit may stay the same or shrink but not grow", fun () ->
          equal [] (FileSize.check 1000 [ f "a.cs" 1107 (Some 1107); f "b.cs" 1050 (Some 1107) ]) "equal and shrunk"
          equal [ "a.cs", Grew ] (FileSize.check 1000 [ f "a.cs" 1108 (Some 1107) ] |> kinds) "grew by one"
      "file size: the limit is configurable", fun () ->
          equal [ "a.cs", NewOver ] (FileSize.check 300 [ f "a.cs" 301 None ] |> kinds) "300"
          equal [] (FileSize.check 2000 [ f "a.cs" 1500 None ]) "2000"
      "file size: covers source and test files of every language the gate covers, TS and TSX included", fun () ->
          for p in [ "src/A.cs"; "src/A.fs"; "web/a.ts"; "web/A.tsx"; "web/a.test.tsx"; "web/a.js"; "web/a.jsx"; "tests/ATests.cs"; "src/A.fsi" ] do
              check (FileSize.isMeasured [] p) $"{p} is measured"
      "file size: does not cover generated, lock, vendored, binary or fixture files", fun () ->
          for p in [ "package-lock.json"; "yarn.lock"; "pnpm-lock.yaml"; "src/x.png"; "data/big.json"; "docs/a.md"
                     "node_modules/a/index.js"; "vendor/x.cs"; "dist/app.js"; "src/obj/A.cs"; "web/a.d.ts"; "web/a.min.js"
                     "src/Model.g.cs"; "tests/fixtures/big.ts"; "tests/testdata/x.cs"; "generated/contracts/api.cs"
                     "ui-contract/page.test.ts"; ".factory/policy.cs" ] do
              check (not (FileSize.isMeasured [] p)) $"{p} is not measured"
          check (not (FileSize.isMeasured [ "src/Gen/Api.cs" ] "src/Gen/Api.cs")) "a manifest path is generated"
          check (FileSize.isMeasured [ "src/Gen/Api.cs" ] "src/Gen/Other.cs") "another file beside it is not"
      "file size: the block message names the file, its lines, the limit, the base size and what to do", fun () ->
          let v = (FileSize.check 1000 [ f "src/Big.cs" 1042 (Some 990) ]).Head
          let m = FileSize.message true v
          for part in [ "src/Big.cs"; "1042 lines"; "limit 1000"; "990 lines at base"; "its own file next to this one"; "Do not squeeze"; "delete tests" ] do
              check (m.Contains part) $"message has '{part}': {m}"
          check (not (m.Contains "raise_needs_decision")) "a sibling is reachable"
          check ((FileSize.message false v).Contains "raise_needs_decision") "no sibling in scope: ask for a decision"
          check ((FileSize.message true (FileSize.check 1000 [ f "n.cs" 1200 None ]).Head).Contains "new file") "new file named"
      "file size: the brief lists files near or over the limit, biggest first, and says nothing when there are none", fun () ->
          let lines = FileSize.nearLimit 1000 [ "a.cs", 100; "b.cs", 950; "c.cs", 1107; "d.cs", 899; "e.cs", 900 ]
          equal 3 lines.Length "c, b, e"
          check (lines.Head.StartsWith "- c.cs: 1107 lines, over the limit") "over first"
          check (lines.[1].Contains "50 left") "b has 50 left"
          equal [] (FileSize.nearLimit 1000 [ "a.cs", 10 ]) "none"
          check ((FileSize.briefLine 1000).Contains "may not be over 1000 lines") "limit told"
      "file size: a name is only an exemption for a file that was already there under it, so a folder name is no way round the limit", fun () ->
          // a new file, or one moved in from a measured path, is measured wherever it is put
          for p in [ "vendor/Big.cs"; "tests/fixtures/big.ts"; "src/generated/Big.cs"; "src/build/Big.fs"; "web/node_modules/x/big.js"; "web/big.d.ts"; "src/Big.g.cs" ] do
              check (FileSize.isMeasuredChange [] p None) $"new {p} is measured"
              check (FileSize.isMeasuredChange [] p (Some "src/Big.cs")) $"{p} moved in from a measured path is measured"
              check (not (FileSize.isMeasuredChange [] p (Some p))) $"{p} already there under that name stays exempt"
          check (not (FileSize.isMeasuredChange [] "data/big.json" None)) "a language the gate does not cover is never measured"
          check (not (FileSize.isMeasuredChange [ "src/Gen/Api.cs" ] "src/Gen/Api.cs" None)) "a manifest path is never measured"
          check (FileSize.isMeasuredChange [] "src/Big.cs" (Some "vendor/Big.cs")) "moved out of a vendor folder into code: measured"
      "file size: a sibling is probed beside the file, by a free name and by its stem", fun () ->
          equal [ "src/A/split-part.cs"; "src/A/BigPart.cs" ] (FileSize.siblingProbes "src/A/Big.cs") "folder file"
          equal [ "split-part.ts"; "xPart.ts" ] (FileSize.siblingProbes "x.ts") "root file"
      "plan: a task writing a big file as one exact path with nowhere for a sibling is refused before any model call", fun () ->
          let big = [ "src/Bookings.Data/Repo.cs", 980 ]
          let errs = splitErrors big (exactPlan [ "src/Bookings.Data/Repo.cs"; "db/migrations/**" ])
          equal 1 errs.Length "one error"
          match errs.Head with
          | SplitHasNowhereToGo(t, f, n, limit) ->
              equal (TaskId "T-001") t "task"
              equal "src/Bookings.Data/Repo.cs" f "file"
              equal (980, 1000) (n, limit) "lines and limit"
              let text = PlanError.describe errs.Head
              check (text.Contains "folder or stem glob") "tells the planner how to fix it"
          | e -> failwithf "%A" e
      "plan: a folder glob, a stem glob or the sibling's own path leaves room to split, a small file or an off rule is not asked", fun () ->
          equal [] (splitErrors big0 (plan)) "the example plan uses folder globs"
          equal [] (splitErrors big0 (exactPlan [ "src/Bookings.Data/Repo.cs"; "src/Bookings.Data/RepoPart.cs" ])) "the stem sibling is named"
          equal [] (splitErrors big0 (exactPlan [ "src/Bookings.Data/Repo*.cs" ])) "a stem glob"
          equal [] (splitErrors [ "src/Bookings.Data/Repo.cs", 100 ] (exactPlan [ "src/Bookings.Data/Repo.cs" ])) "under 90% of the limit is not near"
          match PlanValidator.validateWithFiles [] [] big0 0 handover (exactPlan [ "src/Bookings.Data/Repo.cs" ]) with
          | Ok _ -> ()
          | Error es -> check (es |> List.forall (function SplitHasNowhereToGo _ -> false | _ -> true)) "limit 0 is off"
      "plan: a test file split needs room among the testWrites, not the writes", fun () ->
          let pl = { plan with Tasks = plan.Tasks |> List.map (fun t -> if t.Id = TaskId "T-001" then { t with TestWrites = [ PathPattern.createOrFail "tests/Bookings.Data.Tests/RepoTests.cs" ] } else t) }
          equal 1 (splitErrors [ "tests/Bookings.Data.Tests/RepoTests.cs", 1200 ] pl).Length "exact test path, no sibling in testWrites"
      "plan: a code area that is one exact file leaves no room for any plan, so the plan passes and is warned about, in writes and in testWrites", fun () ->
          let h = withAreas exactAreas
          let one = exactPlan [ "src/Bookings.Data/Repo.cs"; "db/migrations/**" ]
          equal [] (splitErrorsIn h big0 one) "writes: not refused, no plan could pass"
          equal [ TaskId "T-001", "src/Bookings.Data/Repo.cs" ] (PlanValidator.splitWarnings big0 1000 h one) "writes: the warning names the task and file"
          let tests = { plan with Tasks = plan.Tasks |> List.map (fun t -> if t.Id = TaskId "T-001" then { t with TestWrites = [ PathPattern.createOrFail "tests/Bookings.Data.Tests/RepoTests.cs" ] } else t) }
          let big = [ "tests/Bookings.Data.Tests/RepoTests.cs", 1200 ]
          equal [] (splitErrorsIn h big tests) "testWrites: not refused"
          equal [ TaskId "T-001", "tests/Bookings.Data.Tests/RepoTests.cs" ] (PlanValidator.splitWarnings big 1000 h tests) "testWrites: warned"
          equal 1 (splitErrorsIn handover big tests).Length "the same plan with a folder code area is still refused"
          equal [] (PlanValidator.splitWarnings big 1000 handover tests) "and then it is not a warning"
      "plan: a folder code area still refuses an exact file, and a sibling path in writes passes without a warning", fun () ->
          equal 1 (splitErrorsIn handover big0 (exactPlan [ "src/Bookings.Data/Repo.cs"; "db/migrations/**" ])).Length "folder code area: refused"
          let h = withAreas exactAreas
          let withSibling = exactPlan [ "src/Bookings.Data/Repo.cs"; "src/Bookings.Data/split-part.cs" ]
          equal [] (splitErrorsIn handover big0 withSibling) "folder code area, sibling named: passes"
          equal [] (splitErrorsIn h big0 withSibling) "sibling named is not refused even outside a narrow code area"
          equal [] (PlanValidator.splitWarnings big0 1000 handover withSibling) "no warning when the sibling is in writes" ]
