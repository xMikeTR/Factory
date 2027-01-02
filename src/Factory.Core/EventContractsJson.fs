namespace Factory.Core

open System.Text.Json.Nodes

/// `eventContracts` in a frozen handover's JSON: the same shape as designc's events.json entries (designc.handover.events/1).
/// Written only when there are some, so a handover without events writes as before.
[<RequireQualifiedAccess>]
module EventContractsJson =

    let private text (o: JsonObject) (key: string) =
        match o.[key] with
        | null -> Error $"{key}: required"
        | v -> (try Ok(v.GetValue<string>()) with _ -> Error $"{key}: expected a string")

    let private strings (o: JsonObject) (key: string) =
        match o.[key] with
        | :? JsonArray as a -> (try Ok(a |> Seq.map (fun n -> n.GetValue<string>()) |> List.ofSeq) with _ -> Error $"{key}: expected strings")
        | _ -> Error $"{key}: expected an array"

    let private all (rs: Result<'a, string> list) : Result<'a list, string> =
        match rs |> List.tryPick (function Error e -> Some e | Ok _ -> None) with
        | Some e -> Error e
        | None -> Ok(rs |> List.choose (function Ok v -> Some v | Error _ -> None))

    let private field (n: JsonNode) : Result<EventField, string> =
        match n with
        | :? JsonObject as o ->
            text o "name"
            |> Result.bind (fun name ->
                let kind =
                    if not (isNull o.["type"]) then text o "type" |> Result.map Primitive
                    elif not (isNull o.["ref"]) then text o "ref" |> Result.map Ref
                    elif not (isNull o.["oneOf"]) then strings o "oneOf" |> Result.map OneOf
                    elif not (isNull o.["object"]) then text o "object" |> Result.map Object
                    else Error "needs type, ref, oneOf or object"
                kind |> Result.map (fun k -> { FieldName = name; Kind = k })
                     |> Result.mapError (fun e -> $"field '{name}': {e}"))
        | _ -> Error "field: expected an object"

    let private fields (o: JsonObject) (key: string) =
        match o.[key] with
        | :? JsonArray as a -> a |> Seq.map field |> List.ofSeq |> all
        | _ -> Error $"{key}: expected an array"

    let private definition (n: JsonNode) =
        match n with
        | :? JsonObject as o ->
            Result.bind (fun name -> fields o "fields" |> Result.map (fun fs -> { DefinitionName = name; DefinitionFields = fs })) (text o "name")
        | _ -> Error "definition: expected an object"

    let private contract (n: JsonNode) : Result<EventContract, string> =
        match n with
        | :? JsonObject as o ->
            let defs = match o.["definitions"] with :? JsonArray as a -> a |> Seq.map definition |> List.ofSeq |> all | _ -> Ok []
            match text o "pack", text o "name", text o "version", strings o "publishers", strings o "consumers", fields o "fields", defs with
            | Ok p, Ok n, Ok v, Ok pu, Ok co, Ok fs, Ok ds ->
                Ok { Pack = p; EventName = n; EventVersion = v; Publishers = pu; Consumers = co; EventFields = fs; Definitions = ds }
            | _ ->
                [ text o "pack"; text o "name" ] |> List.tryPick (function Error e -> Some e | _ -> None)
                |> Option.defaultValue "invalid event"
                |> Error
        | _ -> Error "event: expected an object"

    /// The handover JSON's `eventContracts` (absent: none), or the first problem.
    let read (n: JsonNode) : Result<EventContract list, string> =
        match n with
        | null -> Ok []
        | :? JsonArray as a -> a |> Seq.mapi (fun i e -> contract e |> Result.mapError (fun m -> $"$.eventContracts[{i}]: {m}")) |> List.ofSeq |> all
        | _ -> Error "$.eventContracts: expected an array"

    let private fieldNode (f: EventField) : JsonNode =
        let o = JsonObject()
        o.["name"] <- JsonValue.Create f.FieldName
        match f.Kind with
        | Primitive t -> o.["type"] <- JsonValue.Create t
        | Ref r -> o.["ref"] <- JsonValue.Create r
        | OneOf vs -> o.["oneOf"] <- JsonArray(vs |> List.map (fun v -> JsonValue.Create v :> JsonNode) |> Array.ofList)
        | Object d -> o.["object"] <- JsonValue.Create d
        o :> JsonNode

    let private strs (xs: string list) : JsonNode = JsonArray(xs |> List.map (fun v -> JsonValue.Create v :> JsonNode) |> Array.ofList) :> JsonNode

    let private contractNode (c: EventContract) : JsonNode =
        let o = JsonObject()
        o.["pack"] <- JsonValue.Create c.Pack
        o.["name"] <- JsonValue.Create c.EventName
        o.["version"] <- JsonValue.Create c.EventVersion
        o.["publishers"] <- strs c.Publishers
        o.["consumers"] <- strs c.Consumers
        o.["fields"] <- JsonArray(c.EventFields |> List.map fieldNode |> Array.ofList)
        let d (x: EventDefinition) =
            let dn = JsonObject()
            dn.["name"] <- JsonValue.Create x.DefinitionName
            dn.["fields"] <- JsonArray(x.DefinitionFields |> List.map fieldNode |> Array.ofList)
            dn :> JsonNode
        o.["definitions"] <- JsonArray(c.Definitions |> List.map d |> Array.ofList)
        o :> JsonNode

    /// `eventContracts`, only when there are some.
    let write (cs: EventContract list) : (string * JsonNode) list =
        if cs.IsEmpty then [] else [ "eventContracts", JsonArray(cs |> List.map contractNode |> Array.ofList) :> JsonNode ]
