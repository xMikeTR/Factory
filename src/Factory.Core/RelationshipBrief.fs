namespace Factory.Core

open System
open System.Text
open System.Text.Json.Nodes

/// The task brief's "Relationships the design has already decided" (handover `RelationshipDesigns`, from designc relationships.json):
/// the retry, timeout, delivery and other values the design states on the arrows that touch a task's elements, so an agent does not
/// stop a run to ask for a value the design already gives. Pure text; None when no arrow applies, so the brief is byte-identical to
/// what it was before relationships were carried.
[<RequireQualifiedAccess>]
module RelationshipBrief =

    /// `a` is `b`, or one contains the other, comparing whole `/` segments: `Shop/Api` matches `Shop/Api/Orders`, never `Shop/ApiGateway`.
    let related (a: string) (b: string) =
        a = b || b.StartsWith(a + "/", StringComparison.Ordinal) || a.StartsWith(b + "/", StringComparison.Ordinal)

    /// A carried value (JSON text) as the brief shows it: a string bare, a list comma-separated, anything else as written.
    let private show (json: string) =
        let rec text (n: JsonNode) =
            match n with
            | null -> "null"
            | :? JsonArray as a -> a |> Seq.map text |> String.concat ", "
            | :? JsonValue as v ->
                match v.TryGetValue<string>() with
                | true, s -> s
                | _ -> v.ToJsonString()
            | other -> other.ToJsonString()
        try text (JsonNode.Parse json) with _ -> json

    /// One property as a phrase. The units are the metamodel's: `d.retry.max` counts retries after the first attempt, `d.timeout` is
    /// milliseconds, `d.poll.interval` seconds. Any other name (one this Factory does not know included) reads as `name value`.
    let phrase (name: string) (json: string) =
        let v = show json
        match name with
        | "d.retry.max" -> $"at most {v} retries after the first attempt"
        | "d.timeout" -> $"timeout {v} ms"
        | "d.poll.interval" -> $"poll every {v} s"
        | _ ->
            let bare = (if name.StartsWith("d.", StringComparison.Ordinal) then name.Substring 2 else name).Replace('.', ' ')
            bare + " " + v

    let section (h: Handover) (elements: string list) : string option =
        let matching (id: string) = elements |> List.tryFind (related id)
        let single = List.length elements = 1
        // The end as the brief names it: "This element" only when it is the task's one element itself.
        let name (id: string) = if single && id = List.head elements then "This element" else $"`{id}`"
        let lower (s: string) = if s = "This element" then "this element" else s
        let entry (r: RelationshipDesign) =
            match matching r.From, matching r.To with
            | None, None -> None
            | f, t ->
                let who =
                    match f, t with
                    | Some _, Some _ -> name r.From + " calls " + lower (name r.To)
                    | Some _, None -> name r.From + " calls `" + r.To + "`"
                    | _ -> "`" + r.From + "` calls " + lower (name r.To)
                let label = if String.IsNullOrWhiteSpace r.Label then "" else " (\"" + r.Label + "\")"
                let values = r.Properties |> List.filter (fun (k, _) -> k <> "d.why") |> List.map (fun (k, v) -> phrase k v)
                let head = "- " + who + label + (if values.IsEmpty then "" else ": " + String.Join("; ", values))
                let why = r.Properties |> List.tryFind (fun (k, _) -> k = "d.why") |> Option.map (fun (_, w) -> "  Why: " + show w)
                Some(head :: Option.toList why)
        match List.choose entry h.RelationshipDesigns with
        | [] -> None
        | entries ->
            let sb = StringBuilder()
            sb.AppendLine("## Relationships the design has already decided")
              .AppendLine("Honour these values. They are design decisions, so do not ask for them or choose others. If the code cannot meet one, call raise_needs_decision.") |> ignore
            for l in List.concat entries do sb.AppendLine(l) |> ignore
            Some(sb.ToString())
