module Factory.Core.Tests.UpstreamProofsTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es

let private elem (id: string) (repo: string option) : ElementSpec =
    { baseHandover.Elements.Head with Id = ElementId id; Name = id; Repo = repo }

let private scenario : ApiScenario =
    { Id = "BKG-1-ts-01"
      Path = "test-scenarios/BKG-1-ts-01.yaml"
      Sha256 = "0801fb767b1f662d9a80e2b2ab9e77cb1fe37333f1abcc1b360ea0f3a92e2f29"
      OperationId = "createBooking"
      Method = "POST"
      OpPath = "/bookings"
      Examples =
        [ { Index = 1
            Title = "a booking"
            Given = []
            Then = []
            Request = Some { Body = Some """{"booking":1}"""; Path = []; Query = [] } } ] }

let private retry : PropertyTest =
    { Element = "Fares Platform/Api"; Property = "retry"; Operation = "createBooking"; Key = None
      Rel = Some("Fares Platform/Api", "Fares Platform/Rates"); Retries = Some 2; TimeoutMs = None }

let private timeout = { retry with Property = "timeout"; Retries = None; TimeoutMs = Some 300 }

let private handover =
    { baseHandover with
        Elements = [ elem "Fares Platform/Api" (Some "Api"); elem "Fares Platform/Rates" (Some "Rates") ]
        Interfaces = [ { Element = "Fares Platform/Api"; Role = "serves"; From = "Api"; To = "Ui"; Kind = "operation"; Id = "createBooking"
                         Method = Some "post"; Path = Some "/bookings"; File = Some "contracts/openapi/bookings.yaml"; Version = "v1" } ]
        ApiScenarios = [ scenario ]
        PropertyTests = [ retry; timeout ]; Change = None; Units = []; UiUnchecked = []; UiRequired = false; PObserve = []; AcceptanceChecks = None; Invariants = []; RelationshipDesigns = [] }

let private design (value: string) : RelationshipDesign =
    { From = "Fares Platform/Api"; To = "Fares Platform/Rates"; Label = "asks for rates"; Properties = [ "d.interaction", value ] }

let tests: (string * (unit -> unit)) list =
    [ "upstream proofs: one UpstreamTests.cs per element in its repo, with both runtimes once, byte-stable", fun () ->
          let a = UpstreamProofs.files handover
          equal a (UpstreamProofs.files handover) "stable"
          equal
              [ "Api", "generated/contracts/properties/PropertyRuntime.g.cs"
                "Api", "generated/contracts/properties/UpstreamRuntime.g.cs"
                "Api", "generated/contracts/properties/fares-platform-api/UpstreamTests.cs" ]
              (a |> List.map (fun (r, p, _) -> r, p))
              "paths"
          check (a |> List.forall (fun (_, _, t) -> t.EndsWith "\n" && not (t.Contains "\r"))) "lf and trailing newline"
      "upstream proofs: the tests name the arrow and carry the declared values", fun () ->
          let (_, _, text) = UpstreamProofs.files handover |> List.find (fun (_, p, _) -> p.EndsWith "UpstreamTests.cs")
          check (text.Contains "DisplayName = \"retry: createBooking of Fares Platform/Api -> Fares Platform/Rates\"") "retry name"
          check (text.Contains "DisplayName = \"timeout: createBooking of Fares Platform/Api -> Fares Platform/Rates\"") "timeout name"
          check (text.Contains "new FakeUpstream(FakeUpstream.Mode.Fail503)") "retry fake answers 503"
          check (text.Contains "new FakeUpstream(FakeUpstream.Mode.Hang)") "timeout fake hangs"
          check (text.Contains "\"Fares Platform/Rates\", 2, null);") "retries"
          check (text.Contains "\"Fares Platform/Rates\", null, 300);") "timeout"
      "upstream proofs: the runtime names the optional interface and does not claim backoff shape", fun () ->
          check (UpstreamProofs.runtimeText.Contains "Task<HttpClient> StartAsync(IReadOnlyDictionary<string, Uri> upstreams)") "interface"
          check (UpstreamProofs.runtimeText.Contains "Contracts.Properties.IUpstreamAdapter") "named when missing"
          check (UpstreamProofs.runtimeText.Contains "backoff shape and jitter are not checked") "no shape claim"
      "upstream proofs: an async arrow is skipped with that reason", fun () ->
          let h = { handover with RelationshipDesigns = [ design "\"async\"" ] }
          equal [] (UpstreamProofs.files h) "nothing generated"
          let _, skipped = UpstreamProofs.plan h
          equal 2 skipped.Length "both skipped"
          check ((snd skipped.Head).Contains "async") "reason names async"
          let sync = { handover with RelationshipDesigns = [ design "\"sync\"" ] }
          equal 2 (fst (UpstreamProofs.plan sync)).Length "a sync arrow is planned"
      "upstream proofs: a timeout above 30 s is skipped with the reason, and a missing count is never guessed", fun () ->
          let h = { handover with PropertyTests = [ { timeout with TimeoutMs = Some 31000 }; { retry with Retries = None } ] }
          let planned, skipped = UpstreamProofs.plan h
          equal 0 planned.Length "none planned"
          check (skipped |> List.exists (fun (_, r) -> r.Contains "30 s")) "names 30 s"
          check (skipped |> List.exists (fun (_, r) -> r.Contains "no retry count")) "names the missing count"
      "upstream proofs: no scenario request means no file", fun () ->
          let bare = { handover with ApiScenarios = [ { scenario with Examples = scenario.Examples |> List.map (fun e -> { e with Request = None }) } ] }
          equal [] (UpstreamProofs.files bare) "nothing generated"
      "upstream proofs: the idempotent planner ignores them and they round trip the handover JSON", fun () ->
          equal 0 (fst (PropertyTests.plan handover)).Length "not idempotent"
          match Json.parseHandover (Json.writeHandover handover) with
          | Ok back -> equal handover.PropertyTests back.PropertyTests "round trip"
          | Error es -> failwithf "%A" es
      "upstream proofs: a could_not_run message is read back after the exception type name", fun () ->
          equal (Some "no request reached x") (UpstreamProofs.couldNotRunReason "Contracts.Properties.CouldNotRunException : could_not_run: no request reached x") "reason"
          equal None (UpstreamProofs.couldNotRunReason "declared 2 retries") "ordinary failure" ]
