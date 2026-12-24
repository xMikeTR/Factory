module Factory.Core.Tests.UiAcceptanceTests

open Factory.Core
open Factory.Core.Tests.Support

let private p = PathPattern.createOrFail
let private el id name = { Id = ElementId id; Name = name; CodeAreas = [ p "src/**" ]; Risk = Low; InScope = true; Repo = None; Why = None; Gaps = []; Kind = None }
let private elements = [ el "Fares/Booking Form" "Booking Form"; el "Fares/Booking API" "Booking API" ]
let private task id els =
    { Id = TaskId id; Title = ""; Instructions = ""; Elements = els |> List.map ElementId; Writes = []; TestWrites = []
      DependsOn = []; Covers = []; Verify = []; Unit = None }
let private spec = "tests/acceptance/booking-form/AC-0107.spec.ts"
let private frozen = [ { Path = spec; Hash = "aaaa" } ]
let private failing = match FailingCheck.create spec with Ok f -> f | Error e -> failwith e
let private bug = { Id = "BUG-1"; Summary = "fee lost on 500" }
let private gate = { Gate = "AC-0107 error state"; Strengthens = None }
let private origin = TranslationOrigin(TaskId "T-001")

let tests: (string * (unit -> unit)) list =
    [ "acceptance: identical specs have no drift", fun () ->
          equal [] (AcceptanceSpecs.drift frozen [ spec, "aaaa" ]) "drift"
      "acceptance: a changed, missing or added spec is a hard fail", fun () ->
          equal [ ModifiedSpec spec ] (AcceptanceSpecs.drift frozen [ spec, "bbbb" ]) "modified"
          equal [ MissingSpec spec ] (AcceptanceSpecs.drift frozen []) "missing"
          equal [ AddedSpec "tests/acceptance/x/AC-1.spec.ts" ] (AcceptanceSpecs.drift frozen [ spec, "aaaa"; "tests/acceptance/x/AC-1.spec.ts", "c" ]) "added"
      "acceptance: a spec on the run's base, unchanged, is not drift; changed, gone or unknown files still are", fun () ->
          let prior = "tests/acceptance/x/AC-1.spec.ts"
          let onBase = [ prior, "c" ]
          equal [] (AcceptanceSpecs.driftFromBase frozen onBase [ spec, "aaaa"; prior, "c" ]) "unchanged"
          equal [ ModifiedSpec prior ] (AcceptanceSpecs.driftFromBase frozen onBase [ spec, "aaaa"; prior, "d" ]) "modified"
          equal [ MissingSpec prior ] (AcceptanceSpecs.driftFromBase frozen onBase [ spec, "aaaa" ]) "deleted"
          equal [ AddedSpec "tests/acceptance/x/new.spec.ts" ] (AcceptanceSpecs.driftFromBase frozen onBase [ spec, "aaaa"; prior, "c"; "tests/acceptance/x/new.spec.ts", "e" ]) "added"
          equal [ ModifiedSpec spec ] (AcceptanceSpecs.driftFromBase frozen onBase [ spec, "bbbb"; prior, "c" ]) "own file modified"
      "acceptance: a failing spec resolves to its AC and element by directory slug", fun () ->
          match AcceptanceSpecs.failure elements spec with
          | Some f ->
              equal "AC-0107" f.Ac "ac"
              equal (Some(ElementId "Fares/Booking Form")) (f.Element |> Option.map (fun e -> e.Id)) "element"
          | None -> failwith "not parsed"
          equal None (AcceptanceSpecs.failure elements "src/a.spec.ts") "outside tests/acceptance"
      "acceptance: a failing spec is a translation error on each task that changes its element only", fun () ->
          let tasks = [ task "T-001" [ "Fares/Booking Form" ]; task "T-002" [ "Fares/Booking API" ]; task "T-003" [ "Fares/Booking Form"; "Fares/Booking API" ] ]
          let f = (AcceptanceSpecs.failure elements spec).Value
          equal [ TranslationError(TaskId "T-001"); TranslationError(TaskId "T-003") ] (AcceptanceSpecs.translationErrors tasks f) "tasks"
      "defect: a bug cannot be classified before it is reproduced", fun () ->
          check (Defect.report bug |> Defect.classify origin |> Result.isError) "classify first"
          check (FailingCheck.create "src/Booking.spec.ts" |> Result.isError) "not an acceptance spec"
      "defect: closing needs classification and a new gate", fun () ->
          check (Defect.report bug |> Defect.close gate |> Result.isError) "close reported"
          let closed =
              Defect.report bug
              |> Defect.reproduce failing
              |> Result.bind (Defect.classify origin)
              |> Result.bind (Defect.close gate)
          check (closed |> Result.map Defect.isClosed = Ok true) $"%A{closed}"
          check (closed |> Result.map Defect.originOf = Ok(Some origin)) "origin kept"
      "defect: origins round-trip through designc's vocabulary and each needs a reference", fun () ->
          for (o, r) in [ "spec_gap", "REQ-1"; "design_error", "D-1"; "translation_error", "T-1"; "gate_gap", "axe"; "catalogue_gap", "button" ] do
              equal (Ok o) (DefectOrigin.parse o r |> Result.map DefectOrigin.toLedger) o
          check (DefectOrigin.parse "spec_gap" " " |> Result.isError) "blank reference"
          check (DefectOrigin.parse "typo" "x" |> Result.isError) "unknown origin" ]
