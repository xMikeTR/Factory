module Factory.Core.Tests.SkeletonsTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es

let private pat (s: string) = PathPattern.createOrFail s

let private elem (id: string) (areas: string list) : ElementSpec =
    { baseHandover.Elements.Head with Id = ElementId id; Name = id; CodeAreas = areas |> List.map pat; Repo = Some "Api"; InScope = true }

let private serves (element: string) (opId: string) (file: string) : ElementInterface =
    { Element = element; Role = "serves"; From = "Ui"; To = element; Kind = "operation"; Id = opId; Method = Some "get"
      Path = Some "/x"; File = Some file; Version = "v1" }

let private handover (elements: ElementSpec list) (ifaces: ElementInterface list) =
    { baseHandover with Elements = elements; Interfaces = ifaces; Units = []; AcceptanceCriteria = []; EventContracts = [] }

/// What NSwag writes for /ControllerStyle:Partial, trimmed to the parts that matter.
let private nswag =
    """namespace Contracts.Fares
{
    using System = global::System;

    [System.CodeDom.Compiler.GeneratedCode("NSwag", "14.0.0.0")]
    public interface IFaresController
    {
        /// <summary>Confirm a booking.</summary>
        /// <returns>OK</returns>
        System.Threading.Tasks.Task<Confirmation> ConfirmBookingAsync(BookingRequest body);

        [Microsoft.AspNetCore.Mvc.HttpGet]
        System.Threading.Tasks.Task<System.Collections.Generic.ICollection<Fare>> ListFaresAsync(
            string route,
            int? limit);
    }
}
"""

let private serverPath = "generated/contracts/csharp/Fares/Fares.Server.g.cs"
let private openApi = "contracts/openapi/fares.yaml"

let private tree (files: (string * string) list) : Skeletons.Tree =
    let m = Map.ofList files
    { Files = files |> List.map fst; Read = (fun p -> Map.tryFind p m); Template = None }

let private baseFiles = [ serverPath, nswag; "src/Fares/Fares.csproj", "<Project><ItemGroup><Compile Include=\"../../generated/contracts/csharp/Fares/**/*.cs\" /></ItemGroup></Project>" ]
let private fares = elem "Fares" [ "src/Fares/**" ; "tests/Fares.Tests/**" ]
let private one = handover [ fares ] [ serves "Fares" "Fares_confirmBooking" openApi; serves "Fares" "Fares_listFares" openApi ]

let private planOf h files = Skeletons.plan h "Api" (tree files)

let tests: (string * (unit -> unit)) list =
    [ "skeletons: the interface is read from the generated file, in order, multi-line members included", fun () ->
          match Skeletons.parseInterface "Fares" nswag with
          | Some [ a; b ] ->
              equal "ConfirmBookingAsync" a.Name "first"
              equal "System.Threading.Tasks.Task<Confirmation>" a.Returns "returns"
              equal "BookingRequest body" a.Params "params"
              equal "ListFaresAsync" b.Name "second"
              equal "string route, int? limit" b.Params "params 2"
          | x -> failwithf "%A" x

      "skeletons: two operations give one sealed class with a named gap each, before any model call", fun () ->
          let p = planOf one baseFiles
          equal [] p.Problems "no problem"
          let i = p.Items |> List.exactlyOne
          equal "src/Fares/FaresHandler.cs" i.Path "path"
          check (i.Text.Contains "public sealed class FaresHandler : IFaresController") "class"
          check (i.Text.Contains "public System.Threading.Tasks.Task<Confirmation> ConfirmBookingAsync(BookingRequest body)") "signature copied"
          check (i.Text.Contains "throw new NotImplementedException(\"GAP Fares_confirmBooking\")") "throw"
          check (i.Text.Contains "throw new NotImplementedException(\"GAP Fares_listFares\")") "throw 2"
          check (p.Generated |> List.exists (fun (f, t) -> f = "generated/contracts/handlers/GeneratedHandlers.g.cs" && t.Contains "AddScoped<global::Contracts.Fares.IFaresController, global::Handlers.Fares.FaresHandler>()")) "registration"

      "skeletons: the gap comment names requirements and acceptance criteria", fun () ->
          let u: HandoverUnit = { Id = "U"; Kind = "requirement"; Order = 1; Jira = None; Requirements = [ "REQ-12" ]; Elements = [ "Fares" ]; InScope = []; Touches = [] }
          let h = { one with Units = [ u ]; AcceptanceCriteria = [ { Id = "AC-3"; Element = "Fares"; Text = "x" } ] }
          let i = (planOf h baseFiles).Items.Head
          check (i.Text.Contains "// GAP Fares_confirmBooking: REQ-12, AC-3") "comment"

      "skeletons: an existing implementation is left alone", fun () ->
          let p = planOf one (baseFiles @ [ "src/Fares/Real.cs", "public class Real : IFaresController { }" ])
          equal [] p.Items "none"
          check (p.Reported |> List.exists (fun r -> r.Reason.Contains "already implements")) "reported"

      "skeletons: a file at the target path is never overwritten", fun () ->
          let p = planOf one (baseFiles @ [ "src/Fares/FaresHandler.cs", "// mine" ])
          equal [] p.Items "none"
          check (p.Reported |> List.exists (fun r -> r.Reason.Contains "already exists")) "reported"

      "skeletons: two elements on one OpenAPI file get no gap file, and the report says why", fun () ->
          let other = { elem "Pricing" [ "src/Pricing/**" ] with Repo = Some "Api" }
          let h = handover [ fares; other ] [ serves "Fares" "a" openApi; serves "Pricing" "b" openApi ]
          let p = planOf h baseFiles
          equal [] p.Items "none"
          check (p.Reported |> List.exists (fun r -> r.Reason.Contains "2 elements")) "reported"

      "skeletons: a code area that names no single production folder is reported, not guessed", fun () ->
          let wide = { fares with CodeAreas = [ "src/Fares/**"; "src/Other/**" ] |> List.map pat }
          let p = planOf (handover [ wide ] [ serves "Fares" "a" openApi ]) baseFiles
          equal [] p.Items "none"
          check (p.Reported |> List.exists (fun r -> r.Reason.Contains "2 production folders")) "reported"
          let testsOnly = { fares with CodeAreas = [ pat "tests/Fares.Tests/**" ] }
          let q = planOf (handover [ testsOnly ] [ serves "Fares" "a" openApi ]) baseFiles
          check (q.Reported |> List.exists (fun r -> r.Reason.Contains "no production folder")) "tests are not production"

      "skeletons: no project yet gives a note, no invented project file", fun () ->
          let p = planOf one [ serverPath, nswag ]
          let i = p.Items.Head
          check i.NewProject.IsSome "note"
          check (i.NewProject.Value.Contains "generated/contracts/csharp/Fares") "names the line"
          check (p.Items |> List.forall (fun i -> not (i.Path.EndsWith ".csproj"))) "no project"

      "skeletons: a project that does not compile generated/ stops with the line to add", fun () ->
          let p = planOf one [ serverPath, nswag; "src/Fares/Fares.csproj", "<Project />" ]
          equal [] p.Items "none"
          let msg = p.Problems |> List.exactlyOne
          check (msg.Contains "<Compile Include=\"../../generated/contracts/csharp/Fares/**/*.cs\" />") msg

      "skeletons: a repo that gets no generated server file gets nothing", fun () ->
          equal Skeletons.emptyPlan (planOf one [ "src/Fares/Fares.csproj", "<Project />" ]) "empty"

      "skeletons: support files a later run's code still uses are written again; a path two elements share is made once", fun () ->
          let withCall = planOf one (baseFiles @ [ "src/Fares/Real.cs", "class R : IFaresController {}"; "src/Fares/Program.cs", "services.AddGeneratedHandlers();" ])
          equal [] withCall.Items "existing"
          check (withCall.Generated |> List.exists (fun (f, _) -> f.EndsWith "GeneratedHandlers.g.cs")) "registration kept"
          let a = elem "A" [ "src/Shared/**" ]
          let b = elem "B" [ "src/Shared/**" ]
          let ev : EventContract = { Pack = "P"; EventName = "E"; EventVersion = "v1"; Publishers = []; Consumers = [ "A"; "B" ]; EventFields = []; Definitions = [] }
          let p = planOf { handover [ a; b ] [] with EventContracts = [ ev ] } [ EventContracts.csharpPath ev, "public record E();"; "src/Shared/S.csproj", "<Project><Compile Include=\"../../generated/x\"/></Project>" ]
          equal 1 p.Items.Length "one file"
          check (p.Reported |> List.exists (fun r -> r.Reason.Contains "already the gap file")) "reported"

      "skeletons: a repo template is used, and one that cannot hold the class is refused", fun () ->
          let t = "// mine\n{{Usings}}\nnamespace {{Namespace}};\npublic sealed class {{Class}} : {{Interface}} {\n{{Members}}\n}\n"
          let p = Skeletons.plan one "Api" { tree baseFiles with Template = Some t }
          check (p.Items.Head.Text.StartsWith "// mine") "custom"
          let bad = Skeletons.plan one "Api" { tree baseFiles with Template = Some "class X {}" }
          check (not bad.Problems.IsEmpty && bad.Items.IsEmpty) "refused"

      "skeletons: a consumed event gets an IEventHandler gap class and the shared interface", fun () ->
          let ev : EventContract =
              { Pack = "Booking"; EventName = "BookingConfirmed"; EventVersion = "v1"; Publishers = [ "Pricing" ]; Consumers = [ "Fares" ]
                EventFields = []; Definitions = [] }
          let h = { handover [ fares ] [] with EventContracts = [ ev ] }
          let p = planOf h [ EventContracts.csharpPath ev, "public record BookingConfirmed();"; "src/Fares/Fares.csproj", "<Project><Compile Include=\"../../generated/x\"/></Project>" ]
          let i = p.Items |> List.exactlyOne
          equal "src/Fares/BookingConfirmedHandler.cs" i.Path "path"
          check (i.Text.Contains "IEventHandler<BookingConfirmed>") "interface"
          check (i.Text.Contains "GAP Booking/BookingConfirmed") "marker"
          check (p.Generated |> List.exists (fun (f, _) -> f.EndsWith "IEventHandler.g.cs")) "interface file"
          let q = planOf h [ EventContracts.csharpPath ev, "public record BookingConfirmed();"; "src/Fares/Fares.csproj", "<Project><Compile Include=\"../../generated/x\"/></Project>"
                             "src/Fares/H.cs", "class H : IEventHandler<BookingConfirmed> {}" ]
          equal [] q.Items "existing handler left alone"

      "skeletons: the task brief lists the gaps; nothing applies gives None so briefs stay identical", fun () ->
          let rows = [ "src/Fares/FaresHandler.cs", "Fares", "IFaresController", [ "Fares_confirmBooking", "REQ-12, AC-3" ], None ]
          let s = (Skeletons.briefSection rows [ "Fares" ]).Value
          check (s.Contains "Fares_confirmBooking") "gap"
          check (s.Contains "REQ-12, AC-3") "refs"
          check (s.Contains "skeleton_gaps") "check"
          equal None (Skeletons.briefSection rows [ "Pricing" ]) "other element"
          equal None (Skeletons.briefSection [] [ "Fares" ]) "no rows"

      "skeletons: a gap still throwing is found by its exact marker and named", fun () ->
          let text = "a() => throw new NotImplementedException(\"GAP x\");\nb() => 1;"
          equal [ "x" ] (Skeletons.openGaps [ "x"; "y" ] text) "open"
          equal [] (Skeletons.openGaps [ "x" ] "a() => 1;") "filled"
          equal [] (Skeletons.openGaps [ "x" ] "// GAP x: REQ-1\nreturn 1;") "comment alone is not open"
          check ((Skeletons.gapMessage "p.cs" [ "x" ]).Contains "GAP x") "named" ]
