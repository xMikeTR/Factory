module Factory.Core.Tests.AllowedEdgesTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es

let private el id area repo =
    { Id = ElementId id; Name = id; CodeAreas = [ PathPattern.createOrFail area ]; Risk = Low; InScope = true; Repo = repo; Why = None; Gaps = []; Kind = None }
let private edge a b = { Source = a; Target = b }
let private rel a b = { From = ElementId a; To = ElementId b }
let private handover elements rels deps = { baseHandover with Elements = elements; Relationships = rels; Dependencies = deps }
let private allow e a = { Element = ElementId e; Allows = a |> List.map ElementId }
let private pairs (vs: AllowViolation list) = vs |> List.map (fun v -> v.FromElement.Value, v.ToElement.Value)

// designc's example (docs/handover-dependencies.example.json): Web (repo Ui) may use both API elements, Ctl -> Repo -> Db.
let private example =
    handover
        [ el "S/Api/Ctl" "api/ctl/**" None; el "S/Api/Repo" "api/repo/**" None; el "S/Db" "db/**" None; el "S/Web" "web/**" (Some "Ui") ]
        []
        (Some [ allow "S/Api/Ctl" [ "S/Api/Repo" ]; allow "S/Api/Repo" [ "S/Db" ]; allow "S/Db" []; allow "S/Web" [ "S/Api/Ctl"; "S/Api/Repo" ] ])

let tests: (string * (unit -> unit)) list =
    [ "allowed edges: a code edge between two elements must be a modelled relationship, in that direction", fun () ->
          let elements = [ el "api" "src/Api/**" None; el "surcharge" "src/Surcharge/**" None; el "db" "src/Db/**" None ]
          let h = handover elements [ rel "api" "surcharge" ] None
          let vs es = AllowedEdges.violations h None ProjectReference es |> pairs
          equal [] (vs [ edge "src/Api/Api.csproj" "src/Surcharge/Surcharge.csproj" ]) "modelled"
          equal [ "surcharge", "api" ] (vs [ edge "src/Surcharge/Surcharge.csproj" "src/Api/Api.csproj" ]) "the model says api -> surcharge, not back"
          equal [ "api", "db" ] (vs [ edge "src/Api/Api.csproj" "src/Db/Db.csproj" ]) "no relationship"
          equal [] (vs [ edge "src/Api/Api.csproj" "src/Api/Api.Tests.csproj" ]) "inside one element"
          equal [] (vs [ edge "src/Api/Api.csproj" "src/Shared/Shared.csproj" ]) "unowned code is not judged"
      "allowed edges: allows comes from dependencies.json when the handover has one, else from the relationships", fun () ->
          let elements = [ el "a" "a/**" None; el "b" "b/**" None ]
          let withDeps = handover elements [ rel "a" "b" ] (Some [ allow "a" []; allow "b" [ "a" ] ])
          equal (Map.ofList [ ElementId "a", Set.empty; ElementId "b", Set.ofList [ ElementId "a" ] ]) (AllowedEdges.allows withDeps) "dependencies win"
          equal (Map.ofList [ ElementId "a", Set.ofList [ ElementId "b" ] ]) (AllowedEdges.allows (handover elements [ rel "a" "b" ] None)) "fallback"
      "allowed edges: a rel drawn above the code is lifted by dependencies.json, and the same rels alone allow nothing", fun () ->
          let vs h es = AllowedEdges.violations h None Import es |> pairs
          equal [] (vs example [ edge "web/app.ts" "api/repo/x.ts" ]) "S/Web imports api/repo"
          equal [ "S/Db", "S/Web" ] (vs example [ edge "db/a.ts" "web/a.ts" ]) "S/Db -> S/Web is not allowed"
          let plain = { example with Dependencies = None }
          equal [ "S/Web", "S/Api/Repo" ] (vs plain [ edge "web/app.ts" "api/repo/x.ts" ]) "without the lift the container rel allows nothing"
      "allowed edges: owner looks only at the task's repo", fun () ->
          let elements = [ el "ApiSrc" "src/**" (Some "Api"); el "UiSrc" "src/**" (Some "Ui") ]
          equal (Some "UiSrc") (AllowedEdges.owner elements (Some "Ui") "src/a.ts" |> Option.map (fun e -> e.Id.Value)) "Ui"
          equal (Some "ApiSrc") (AllowedEdges.owner elements (Some "Api") "src/a.ts" |> Option.map (fun e -> e.Id.Value)) "Api"
          equal (Some "ApiSrc") (AllowedEdges.owner elements None "src/a.ts" |> Option.map (fun e -> e.Id.Value)) "no repo: first match"
          equal None (AllowedEdges.owner elements (Some "Other") "src/a.ts" |> Option.map (fun e -> e.Id.Value)) "unknown repo"
      "allowed edges: only element pairs the baseline did not already cross are new, and debt is by pair across kinds", fun () ->
          let v kind a b src = { Kind = kind; Edge = edge src "y"; FromElement = ElementId a; ToElement = ElementId b; Repo = None }
          let isNew = AllowedEdges.newSince [ v ProjectReference "api" "db" "a" ] [ v Import "api" "db" "b"; v Import "surcharge" "db" "c" ] |> pairs
          equal [ "surcharge", "db" ] isNew "api->db is debt whatever the kind"
          let debt = AllowedEdges.debt [ v ProjectReference "api" "db" "a"; v ProjectReference "web" "db" "w" ] [ v AssemblyUse "api" "db" "a"; v Import "api" "db" "b"; v Import "surcharge" "db" "r" ]
          equal [ ElementId "api", ElementId "db" ] debt "once, and only the pair the baseline crossed"
      "allowed edges: a violation prints the template with the route the design allows", fun () ->
          let h = { example with Elements = example.Elements |> List.map (fun e -> if e.Id.Value = "S/Web" then { e with Why = Some "Thin UI: no data access" } else e) }
          let v = AllowedEdges.violations h None Import [ edge "web/app.ts" "db/a.ts" ] |> List.head
          let lines = (AllowedEdges.explain h v).Split('\n')
          equal 4 lines.Length "four lines"
          equal "[EDGE S/Web->S/Db] web/app.ts imports db/a.ts" lines[0] "header"
          check (lines[1].StartsWith "Why: S/Web: Thin UI: no data access.") lines[1]
          check (lines[2].StartsWith "Fix: go through S/Api/Repo: S/Web allows it and it allows S/Db.") lines[2]
          check (lines[3].StartsWith "Model: element S/Web, element S/Db") lines[3]
      "allowed edges: with no route or why, the fix says add the relationship or move the code", fun () ->
          let v = AllowedEdges.violations example None ProjectReference [ edge "db/a.csproj" "web/w.csproj" ] |> List.head
          let l = AllowedEdges.explain example v
          check (l.Contains "[EDGE S/Db->S/Web] db/a.csproj project reference to web/w.csproj") l
          check (l.Contains "Why: The design has no relationship S/Db → S/Web.") l
          check (l.Contains "Fix: add the relationship in designc if it is intended (a new handover), or move the code.") l
      "allowed edges: a why is folded to one line without a doubled full stop", fun () ->
          let h = { example with Elements = example.Elements |> List.map (fun e -> if e.Id.Value = "S/Web" then { e with Why = Some "Thin UI.\nNo data access." } else e) }
          let v = AllowedEdges.violations h None Import [ edge "web/app.ts" "db/a.ts" ] |> List.head
          let lines = (AllowedEdges.explain h v).Split('\n')
          equal 4 lines.Length "still four lines"
          equal "Why: S/Web: Thin UI. No data access. The design has no relationship S/Web → S/Db." lines[1] "why"
          let h2 = { example with Elements = example.Elements |> List.map (fun e -> if e.Id.Value = "S/Web" then { e with Why = Some "Thin UI." } else e) }
          check (not ((AllowedEdges.explain h2 v).Contains "..")) "no doubled full stop"
      "allowed edges: when dependencies.json omits an edge the model has, the fix names the missing allow-list entry", fun () ->
          let h = handover [ el "a" "a/**" None; el "b" "b/**" None ] [ rel "a" "b" ] (Some [ allow "a" []; allow "b" [ "a" ] ])
          let v = AllowedEdges.violations h None Import [ edge "a/x.ts" "b/y.ts" ] |> List.head
          let l = AllowedEdges.explain h v
          check (l.Contains "The model has relationship a → b but the allow list lacks it.") l
          check (l.Contains "Fix: remove the dependency or move the code; for an intentional design change, check why Designc did not emit it and generate a fresh handover") l
          check (not (l.Contains "The design has no relationship")) l
          check (not (l.Contains "add b to the allows")) "no advice to edit dependencies.json"
      "allowed edges: a structural or person relationship left out of dependencies.json is not called a missing allow-list entry", fun () ->
          let judge elements rels from target =
              let h = handover elements rels (Some [ allow from []; allow target [] ])
              let v = AllowedEdges.violations h None Import [ edge "f/x.ts" "t/y.ts" ] |> List.head
              AllowedEdges.explain h v
          let structural = judge [ el "S/Api" "f/**" None; el "S/Api/Ctl" "t/**" None ] [ rel "S/Api" "S/Api/Ctl" ] "S/Api" "S/Api/Ctl"
          let person = judge [ { el "p" "f/**" None with Kind = Some "person" }; el "b" "t/**" None ] [ rel "p" "b" ] "p" "b"
          for l in [ structural; person ] do
              check (not (l.Contains "lacks it")) l
              check (l.Contains "structural or involves a person") l
              check (l.Contains "Fix: remove the dependency or move the code. Freezing again will not authorize the edge") l
              check (not (l.Contains "The design has no relationship")) l
      "allowed edges: a fix only routes through intermediaries local to the task's repo", fun () ->
          let h = handover [ el "a" "a/**" (Some "Api"); el "m" "m/**" (Some "Ui"); el "b" "b/**" (Some "Api") ] []
                      (Some [ allow "a" [ "m" ]; allow "m" [ "b" ]; allow "b" [] ])
          let v = AllowedEdges.violations h (Some "Api") Import [ edge "a/x.ts" "b/y.ts" ] |> List.head
          equal [] (AllowedEdges.routesIn h v.Repo v.FromElement v.ToElement) "m lives in Ui"
          check ((AllowedEdges.explain h v).Contains "Fix: add the relationship in designc") "falls back to no-route guidance"
          equal [ ElementId "m" ] (AllowedEdges.routesIn h None v.FromElement v.ToElement) "no repo context keeps it"
      "allowed edges: a route needs from->via and via->to, and never goes through either end", fun () ->
          let h = handover [ el "a" "a/**" None; el "b" "b/**" None; el "c" "c/**" None; el "d" "d/**" None ] []
                      (Some [ allow "a" [ "a"; "b"; "c" ]; allow "b" [ "c" ]; allow "c" [ "a" ]; allow "d" [ "c" ] ])
          equal [ ElementId "b" ] (AllowedEdges.routes h (ElementId "a") (ElementId "c")) "b only: a is itself, c is the target, d is not allowed from a"
          equal [] (AllowedEdges.routes h (ElementId "a") (ElementId "d")) "nothing allows d"
          equal [] (AllowedEdges.routes h (ElementId "d") (ElementId "b")) "c does not allow b"
      "allowed edges: routes are one hop and sorted", fun () ->
          equal [ ElementId "S/Api/Repo" ] (AllowedEdges.routes example (ElementId "S/Web") (ElementId "S/Db")) "web via repo"
          equal [] (AllowedEdges.routes example (ElementId "S/Db") (ElementId "S/Web")) "none"
      "allowed edges: a task's repo is the single repo of its elements", fun () ->
          let elements = [ el "a" "a/**" (Some "Api"); el "b" "b/**" (Some "Ui"); el "c" "c/**" None ]
          let task els = { Id = TaskId "T"; Title = ""; Instructions = ""; Elements = els |> List.map ElementId; Writes = []; TestWrites = []; DependsOn = []; Covers = []; Verify = []; Unit = None }
          equal (Some "Api") (AllowedEdges.taskRepo elements (task [ "a" ])) "one"
          equal None (AllowedEdges.taskRepo elements (task [ "a"; "b" ])) "two repos"
          equal None (AllowedEdges.taskRepo elements (task [ "c" ])) "none"
      // IC7: touched files leave clean. api -> db is not allowed; the baseline already crossed it in two files.
      "touched clean: debt in a file the task did not change is still excused, in one it changed it blocks", fun () ->
          let h = handover [ el "api" "src/Api/**" None; el "db" "src/Db/**" None ] [] (Some [ allow "api" []; allow "db" [] ])
          let edges = [ edge "src/Api/Old/Old.csproj" "src/Db/Db.csproj"; edge "src/Api/Other/Other.csproj" "src/Db/Db.csproj" ]
          let baseline = AllowedEdges.violations h None ProjectReference edges
          let current = AllowedEdges.violations h None ProjectReference edges
          equal [] (AllowedEdges.newSince baseline current) "the ratchet excuses both"
          let debt = AllowedEdges.debtViolations baseline current
          equal 2 (List.length debt) "debt edge by edge"
          equal [] (TouchedClean.blockingEdges (Set.ofList [ "src/Elsewhere/Unrelated.cs" ]) debt |> List.map (fun v -> v.Edge.Source)) "untouched files stay excused"
          equal [ "src/Api/Old/Old.csproj" ] (TouchedClean.blockingEdges (Set.ofList [ "src/Api/Old/Old.csproj" ]) debt |> List.map (fun v -> v.Edge.Source)) "a touched file must leave clean"
      "touched clean: a new violation still blocks and is not debt", fun () ->
          let h = handover [ el "api" "src/Api/**" None; el "db" "src/Db/**" None ] [] (Some [ allow "api" []; allow "db" [] ])
          let now = AllowedEdges.violations h None ProjectReference [ edge "src/Api/New.csproj" "src/Db/Db.csproj" ]
          equal 1 (List.length (AllowedEdges.newSince [] now)) "new"
          equal [] (AllowedEdges.debtViolations [] now) "not debt, so nothing for IC7 to add"
      "touched clean: a soft finding stays advisory, a hard one blocks, in touched files only", fun () ->
          let f file hard = { Rule = "R"; File = file; Hard = hard; ByFolder = false; Item = file }
          let findings = [ f "a.cs" true; f "b.cs" false; f "c.cs" true ]
          equal [ "a.cs" ] (TouchedClean.blocking (Set.ofList [ "a.cs"; "b.cs" ]) findings |> List.map (fun x -> x.Item)) "b is soft, c untouched"
      "touched clean: an invariant finding becomes a debt finding, blocking only when hard and touched", fun () ->
          let inv id sev : ModelInvariant = { Id = id; Severity = sev; Why = "w"; Fix = "f"; Scope = []; Rule = StructuredLogging }
          let finding id sev file : InvariantFinding = { Invariant = inv id sev; File = file; Line = 1; Text = "t" }
          let d = TouchedClean.ofInvariant (finding "INV-1" Hard "a.cs")
          equal ("INV INV-1", "a.cs", true, false) (d.Rule, d.File, d.Hard, d.ByFolder) "fields"
          let all = [ finding "INV-1" Hard "a.cs"; finding "INV-2" Soft "b.cs"; finding "INV-3" Hard "c.cs" ] |> List.map TouchedClean.ofInvariant
          equal [ "INV-1" ] (TouchedClean.blocking (Set.ofList [ "a.cs"; "b.cs" ]) all |> List.map (fun x -> x.Item.Invariant.Id)) "soft and untouched dropped"
      "touched clean: only an assembly-use edge matches by project folder, a project reference needs its exact .csproj", fun () ->
          check (TouchedClean.isTouched (Set.ofList [ "src/Api/Foo.cs" ]) true "src/Api/Api.csproj") "by folder: inside the project folder"
          check (not (TouchedClean.isTouched (Set.ofList [ "src/Apix/Foo.cs" ]) true "src/Api/Api.csproj")) "a sibling folder is not it"
          check (not (TouchedClean.isTouched (Set.ofList [ "src/Api/Foo.cs" ]) true "src/Api/Foo.ts")) "a source file only matches itself"
          check (not (TouchedClean.isTouched (Set.ofList [ "src/Api/Foo.cs" ]) false "src/Api/Api.csproj")) "exact: another file in the folder is not the project file"
          check (TouchedClean.isTouched (Set.ofList [ "src/Api/Api.csproj" ]) false "src/Api/Api.csproj") "exact: the project file itself"
          let h = handover [ el "api" "src/Api/**" None; el "db" "src/Db/**" None ] [] (Some [ allow "api" []; allow "db" [] ])
          let pr = AllowedEdges.violations h None ProjectReference [ edge "src/Api/Api.csproj" "src/Db/Db.csproj" ]
          let au = AllowedEdges.violations h None AssemblyUse [ edge "src/Api/Api.csproj" "src/Db/Db.csproj" ]
          let touched = Set.ofList [ "src/Api/NewThing.cs" ]
          equal [] (TouchedClean.blockingEdges touched pr) "a new .cs file does not make old ProjectReference debt block"
          equal 1 (List.length (TouchedClean.blockingEdges touched au)) "a file in the project folder makes assembly-use debt block"
          equal 1 (List.length (TouchedClean.blockingEdges (Set.ofList [ "src/Api/Api.csproj" ]) pr)) "editing the .csproj makes ProjectReference debt block"
      "touched clean: the per-file counts and the split threshold", fun () ->
          let h = handover [ el "api" "src/Api/**" None; el "db" "src/Db/**" None ] [] (Some [ allow "api" []; allow "db" [] ])
          let many n = AllowedEdges.violations h None ProjectReference [ for i in 1..n -> edge "src/Api/Api.csproj" $"src/Db/D{i}.csproj" ] |> List.map TouchedClean.ofEdge
          equal [] (TouchedClean.tooBig (many TouchedClean.MaxDebtPerFile)) "at the limit is clearable"
          equal [ "src/Api/Api.csproj", TouchedClean.MaxDebtPerFile + 1 ] (TouchedClean.tooBig (many (TouchedClean.MaxDebtPerFile + 1))) "over it splits"
          equal [ "file src/Api/Api.csproj has 2 existing violations of EDGE api->db; this task must clear them" ]
              (TouchedClean.perFile (many 2) |> List.map TouchedClean.briefLine) "brief line"
      "touched clean: the failure text says it is existing debt in a touched file, then the IC1 template", fun () ->
          let h = handover [ el "api" "src/Api/**" None; el "db" "src/Db/**" None ] [] (Some [ allow "api" []; allow "db" [] ])
          let v = AllowedEdges.violations h None ProjectReference [ edge "src/Api/Api.csproj" "src/Db/Db.csproj" ] |> List.head
          let text = TouchedClean.explain v.Edge.Source (AllowedEdges.explain h v)
          check (text.StartsWith "Existing debt in a touched file: this task changed src/Api/Api.csproj") text
          check (text.Contains "[EDGE api->db]" && text.Contains "Fix:" && text.Contains "Model:") text ]
