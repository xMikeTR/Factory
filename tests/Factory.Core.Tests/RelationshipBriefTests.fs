module Factory.Core.Tests.RelationshipBriefTests

open Factory.Core
open Factory.Core.Tests.Support

let private examples = System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "examples", "fares-v3")
let private baseHandover =
    match Json.parseHandover (System.IO.File.ReadAllText(System.IO.Path.Combine(examples, "handover.json"))) with
    | Ok h -> h
    | Error es -> failwithf "%A" es

let private adapter = "Fares Platform/Weather Feed Adapter"
let private weather: RelationshipDesign =
    { From = adapter; To = "Weather Vendor"; Label = "Fetches forecasts"
      Properties = [ "d.interaction", "\"sync\""; "d.retry", "\"backoff\""; "d.retry.max", "3"; "d.timeout", "2000" ] }
let private with' designs = { baseHandover with RelationshipDesigns = designs }
let private section designs elements = RelationshipBrief.section (with' designs) elements

let tests: (string * (unit -> unit)) list =
    [ "relationship brief: a call to an external system shows the declared values in the caller's brief", fun () ->
          let text = section [ weather ] [ adapter ] |> Option.defaultWith (fun () -> failwith "no section")
          check (text.StartsWith "## Relationships the design has already decided") "heading"
          check (text.Contains "call raise_needs_decision") "says what to do when the code cannot meet one"
          check (text.Contains "- This element calls `Weather Vendor` (\"Fetches forecasts\"): interaction sync; retry backoff; at most 3 retries after the first attempt; timeout 2000 ms")
              $"the line the brief specifies, got:\n{text}"
      "relationship brief: no arrow at the task's elements gives no section (the brief stays byte-identical)", fun () ->
          equal None (section [] [ adapter ]) "no designs"
          equal None (section [ weather ] [ "Fares Platform/Pricing" ]) "an unrelated element"
      "relationship brief: ends compare whole path segments, in both directions of nesting", fun () ->
          check (RelationshipBrief.related "Shop/Api" "Shop/Api") "same"
          check (RelationshipBrief.related "Shop/Api" "Shop/Api/Orders") "ancestor"
          check (RelationshipBrief.related "Shop/Api/Orders" "Shop/Api") "descendant"
          check (not (RelationshipBrief.related "Shop/Api" "Shop/ApiGateway")) "a longer name is not a child"
          check (not (RelationshipBrief.related "Shop/ApiGateway" "Shop/Api")) "nor the other way"
          let inner = { weather with From = adapter + "/Client" }
          let text = section [ inner ] [ adapter ] |> Option.get
          check (text.Contains $"- `{adapter}/Client` calls `Weather Vendor`") "a component of the task's element is named"
          equal None (section [ { weather with From = "Fares Platform/Weather Feed AdapterV2" } ] [ adapter ]) "no prefix match"
      "relationship brief: the receiving end is told too, so an at-least-once receiver knows to cope with duplicates", fun () ->
          let queue: RelationshipDesign =
              { From = "Fares Platform/Pricing"; To = adapter; Label = ""; Properties = [ "d.interaction", "\"async\""; "d.delivery", "\"at-least-once\"" ] }
          let text = section [ queue ] [ adapter ] |> Option.get
          check (text.Contains "- `Fares Platform/Pricing` calls this element: interaction async; delivery at-least-once") $"receiver line, got:\n{text}"
      "relationship brief: d.why goes on its own line, lists read comma-separated, unknown d.* names are shown as declared", fun () ->
          let r = { weather with Properties = [ "d.writes", "[\"Quote\",\"Fare\"]"; "d.why", "\"The vendor is slow at peak\""; "d.future.thing", "\"x\"" ] }
          let text = section [ r ] [ adapter ] |> Option.get
          let lines = text.Replace("\r", "").Split('\n')
          check (lines |> Array.exists (fun l -> l = "- This element calls `Weather Vendor` (\"Fetches forecasts\"): writes Quote, Fare; future thing x")) $"values, got:\n{text}"
          check (lines |> Array.exists (fun l -> l = "  Why: The vendor is slow at peak")) "why on its own line"
      "relationship brief: a task with several elements names the element on each line", fun () ->
          let text = section [ weather ] [ "Fares Platform/Pricing"; adapter ] |> Option.get
          check (text.Contains $"- `{adapter}` calls `Weather Vendor`") $"named, got:\n{text}"
          check (not (text.Contains "This element")) "never 'This element' with several"
      "relationship brief: several arrows between one pair are separate lines", fun () ->
          let second = { weather with Label = "Fetches warnings"; Properties = [ "d.timeout", "500" ] }
          let text = section [ weather; second ] [ adapter ] |> Option.get
          check (text.Contains "(\"Fetches forecasts\")" && text.Contains "(\"Fetches warnings\"): timeout 500 ms") "both"
      "relationship designs: handover JSON round-trips them, numbers stay numbers, and an empty list writes no key", fun () ->
          let h = with' [ weather ]
          let json = Json.writeHandover h
          check (json.Contains "\"relationshipDesigns\"") "written"
          check (json.Contains "\"d.retry.max\": 3") $"a number stays a number"
          match Json.parseHandover json with
          | Ok back -> equal h.RelationshipDesigns back.RelationshipDesigns "round trip"
          | Error es -> failwithf "%A" es
          check (not ((Json.writeHandover (with' [])).Contains "relationshipDesigns")) "absent when empty"
          equal [] baseHandover.RelationshipDesigns "older handover JSON reads as empty" ]
