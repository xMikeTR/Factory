namespace Factory.Core

/// Retry and timeout proofs in code (Slice 3a), pure. Idempotency is about the element being called; retry and timeout are about the
/// caller, so each handover `property_tests` entry with `property: retry | timeout` and a `rel` (the arrow) renders one xUnit test that
/// points the service at a fake upstream on a loopback port and asserts what the caller does. The request that makes the service make the
/// call is the first example of an API scenario the element serves (the scenario `d.exercised.by` names, found by operation), exactly
/// as `PropertyTests` sends it. HTTP only; a timeout above 30 s, an async arrow and a missing adapter are reported, never passed.
/// Nothing here touches a disk or a tool; running them is `Factory.S2.Verify.ApiScenarioCheck`. No model writes these tests.
[<RequireQualifiedAccess>]
module UpstreamProofs =

    let runtimeFile = $"{PropertyTests.folder}/UpstreamRuntime.g.cs"

    /// The longest timeout a generated test will wait out.
    let maxTimeoutMs = 30000

    /// What a test's failure message carries when it did not exercise the arrow (no request arrived, no adapter): a could_not_run, not a fail.
    let couldNotRunMarker = "could_not_run: "

    let isUpstream (t: PropertyTest) = (t.Property = "retry" || t.Property = "timeout") && t.Rel.IsSome

    /// The DisplayName of a generated test (also its name in the JUnit results): `retry: refreshForecast of <from> -> <to>`.
    let displayName (t: PropertyTest) : string =
        let _, target = defaultArg t.Rel ("", "")
        $"{t.Property}: {t.Operation} of {t.Element} -> {target}"

    /// What a planned test's reason text says when a result says it could not run: the text after the marker, if there is one.
    let couldNotRunReason (message: string) : string option =
        let i = message.IndexOf couldNotRunMarker
        if i < 0 then None else Some(message.Substring(i + couldNotRunMarker.Length).Trim())

    let private isAsync (h: Handover) (from: string, target: string) =
        h.RelationshipDesigns |> List.exists (fun r -> r.From = from && r.To = target && r.Properties |> List.exists (fun (k, v) -> k = "d.interaction" && v = "\"async\""))
        || h.Interfaces |> List.exists (fun i -> i.Kind = "event" && i.From = from && i.To = target)

    /// The problem that stops one retry or timeout entry being generated, if any (an entry the design does not state is never guessed).
    let private problem (h: Handover) (t: PropertyTest) : string option =
        match t.Rel, t.Property with
        | None, _ -> Some "the entry names no arrow (rel)"
        | Some rel, _ when isAsync h rel -> Some "the arrow is async (events or queues): only HTTP calls are proved"
        | _, "retry" when t.Retries.IsNone -> Some "the entry carries no retry count"
        | _, "timeout" when t.TimeoutMs.IsNone -> Some "the entry carries no timeout"
        | _, "timeout" when t.TimeoutMs.Value > maxTimeoutMs -> Some $"a timeout of {t.TimeoutMs.Value} ms is above 30 s, so the test would wait too long"
        | _ -> None

    /// What a handover's retry and timeout entries come to: the tests that can be rendered, and (entry, reason) for the ones that cannot.
    let plan (h: Handover) : PropertyTests.Planned list * (PropertyTest * string) list =
        let specs = h.Elements |> List.map (fun e -> e.Id.Value, e) |> Map.ofList
        let serving (t: PropertyTest) =
            [ for a in h.ApiScenarios do
                  if a.OperationId = t.Operation && Codegen.hasGeneratedExamples a then
                      match Codegen.apiServing h a with
                      | Ok i when i.Element = t.Element ->
                          match a.Examples |> List.filter (fun e -> e.Request.IsSome) |> List.sortBy (fun e -> e.Index) with
                          | e :: _ -> yield a, e
                          | [] -> ()
                      | _ -> () ]
        let one (t: PropertyTest) =
            match problem h t, serving t, Map.tryFind t.Element specs with
            | Some why, _, _ -> Error(t, why)
            | _, _, None -> Error(t, $"the element {t.Element} is not in the handover")
            | _, [], _ -> Error(t, $"no API scenario example with a request exercises {t.Operation} on {t.Element}")
            | _, (a, e) :: _, Some el -> Ok ({ Test = t; Scenario = a; Example = e; Repo = defaultArg el.Repo "." }: PropertyTests.Planned)
        let results = h.PropertyTests |> List.filter isUpstream |> List.map one
        (results |> List.choose (function Ok p -> Some p | Error _ -> None)),
        (results |> List.choose (function Error e -> Some e | Ok _ -> None))

    let runtimeText : string = UpstreamRuntimeText.text

    let private factText (p: PropertyTests.Planned) : string list =
        let t, cs = p.Test, ApiScenarios.csString
        let req = p.Example.Request.Value
        let _, target = t.Rel.Value
        let mode = if t.Property = "retry" then "Fail503" else "Hang"
        let run = if t.Property = "retry" then "RetryAsync" else "TimeoutAsync"
        let num (n: int option) = match n with Some v -> string v | None -> "null"
        let body = match req.Body with Some b -> cs b | None -> "null"
        let send = $"PropertyRuntime.SendAsync(http, {cs (p.Scenario.Method.ToUpperInvariant())}, {cs p.Scenario.OpPath}, {PropertyTests.dictLiteral req.Path}, {PropertyTests.dictLiteral req.Query}, {body}, null, null)"
        let name = $"{ApiScenarios.idPascal t.Property}{ApiScenarios.idPascal t.Operation}To{ApiScenarios.idPascal target}"
        [ $"    [Fact(DisplayName = {cs (displayName t)})]"
          $"    public async Task {name}()"
          "    {"
          "        await using var a = ScenarioRuntime.Adapter();"
          $"        await using var upstream = new FakeUpstream(FakeUpstream.Mode.{mode});"
          $"        var http = await UpstreamRuntime.StartAsync(a, {cs target}, upstream);"
          for (entity, rows) in p.Example.Given do
              $"        await a.SeedAsync({cs entity}, {PropertyTests.rowsLiteral rows});"
          $"        var call = new UpstreamCall({cs t.Property}, {cs t.Operation}, {cs t.Element}, {cs target}, {num t.Retries}, {num t.TimeoutMs});"
          $"        await UpstreamRuntime.{run}(call, upstream, () => {send});"
          "    }" ]

    /// The text of one element's `UpstreamTests.cs`: its planned tests in (operation, property, target) order.
    let render (element: string) (tests: PropertyTests.Planned list) : string =
        let key (p: PropertyTests.Planned) = p.Test.Operation, p.Test.Property, snd p.Test.Rel.Value
        let sorted = tests |> List.sortWith (fun a b -> compare (key a) (key b))
        let facts = sorted |> List.map factText |> List.reduce (fun a b -> a @ [ "" ] @ b)
        String.concat "\n"
            ([ "// <auto-generated> Factory Slice 3a " + $"upstream tests of {element}. Do not edit."
               "#nullable enable"
               "using System.Collections.Generic;"
               "using System.Threading.Tasks;"
               "using Contracts.ApiScenarios;"
               "using Xunit;"
               ""
               $"namespace Contracts.Properties.{ApiScenarios.idPascal (PropertyTests.slug element)}.Upstream;"
               ""
               "public sealed class UpstreamTests"
               "{" ]
             @ facts
             @ [ "}"; "" ])

    let pathOf (element: string) = $"{PropertyTests.folder}/{PropertyTests.slug element}/UpstreamTests.cs"

    /// Every generated file as (repo, repo-relative path, text), sorted by repo then path; empty when the handover has no retry or timeout entry.
    let files (h: Handover) : (string * string * string) list =
        let planned, _ = plan h
        let tests =
            planned
            |> List.groupBy (fun p -> p.Repo, p.Test.Element)
            |> List.map (fun ((repo, element), ps) -> repo, pathOf element, render element ps)
        let repos = tests |> List.map (fun (r, _, _) -> r) |> List.distinct
        // PropertyRuntime (send, PropertyMismatch) is shared with the idempotent tests: the same bytes, so the caller keeps one copy per repo.
        let runtime = repos |> List.collect (fun r -> [ r, runtimeFile, runtimeText; r, PropertyTests.runtimeFile, PropertyTests.runtimeText ])
        (runtime @ tests)
        |> List.sortWith (fun (r1, p1, _) (r2, p2, _) ->
            match System.String.CompareOrdinal(r1, r2) with
            | 0 -> System.String.CompareOrdinal(p1, p2)
            | c -> c)
