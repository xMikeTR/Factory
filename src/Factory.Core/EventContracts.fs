namespace Factory.Core

open System
open System.Text

/// The shared types of the events on the design's arrows (designc events.json, designc.handover.events/1), rendered from the
/// handover alone: no model, no tool, so two runs give the same bytes. A publisher and a consumer compile against the same
/// generated record. A type this module does not know, a name that is not a legal identifier, or two names that collide fail
/// the whole event and say which field: nothing is guessed.
///
/// The pack reader drops min, max, minLength, maxLength and pattern, so the generated types do not enforce them.
[<RequireQualifiedAccess>]
module EventContracts =

    type File = { Path: string; Text: string }

    let private joined (xs: string seq) = String.Join(", ", xs)

    /// Where the generated files go, relative to the repo root: inside the protected, drift-checked `generated/contracts`.
    let csharpRoot = "generated/contracts/events/csharp"
    let testRoot = "generated/contracts/event-tests"
    let tsRoot = "generated/contracts/events/ts"

    /// The pack types a policy may re-map (`codegen.events.types`), and the CLR types it may map them to.
    let overridable = [ "id"; "ref"; "int"; "decimal"; "percent"; "money" ]
    let allowedClr = [ "string"; "int"; "long"; "decimal"; "Guid" ]

    /// Problems with a `codegen.events.types` map; empty when it is usable.
    let checkOverrides (types: Map<string, string>) : string list =
        types
        |> Map.toList
        |> List.collect (fun (k, v) ->
            [ if not (List.contains k overridable) then $"codegen.events.types: '{k}' is not a type that can be re-mapped ({joined overridable})"
              if not (List.contains v allowedClr) then $"codegen.events.types.{k}: '{v}' is not allowed ({joined allowedClr})" ])

    let private isIdent (s: string) =
        s.Length > 0 && Char.IsLetter s.[0] && s |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c)

    /// `rate_on_line` -> `RateOnLine`, `orderId` -> `OrderId`: segments split on anything that is not a letter or digit.
    let pascal (s: string) =
        s.Split([| for c in s |> Seq.distinct do if not (Char.IsAsciiLetterOrDigit c) then c |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun seg -> string (Char.ToUpperInvariant seg.[0]) + seg.Substring 1)
        |> String.concat ""

    let private kebab (s: string) =
        let sb = StringBuilder()
        s |> Seq.iteri (fun i c -> (if Char.IsUpper c && i > 0 && not (Char.IsUpper s.[i - 1]) then sb.Append '-' |> ignore); sb.Append(Char.ToLowerInvariant c) |> ignore)
        sb.ToString()

    let private quote (s: string) = "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""

    /// The CLR type a primitive becomes, or None when it is not one this Factory knows (generation then fails naming the field).
    let private clr (types: Map<string, string>) (prim: string) =
        match Map.tryFind prim types with
        | Some t -> Some t
        | None ->
            match prim with
            | "string" | "id" | "ref" -> Some "string"
            | "int" -> Some "int"
            | "decimal" | "percent" | "money" -> Some "decimal"
            | "bool" -> Some "bool"
            | "date" -> Some "DateOnly"
            | "datetime" -> Some "DateTimeOffset"
            | _ -> None

    let private tsOf (clrType: string) =
        match clrType with
        | "int" | "long" | "decimal" -> "number"
        | "bool" -> "boolean"
        | _ -> "string"

    let private primitiveName (f: EventField) =
        match f.Kind with
        | Primitive t -> t
        | Ref _ -> "ref"
        | _ -> ""

    /// What a field is as a CLR/TS scalar; OneOf and Object are handled by the renderers.
    let private scalar (types: Map<string, string>) (where: string) (f: EventField) : Result<string, string> =
        let p = primitiveName f
        match clr types p with
        | Some t -> Ok t
        | None -> Error $"{where}.{f.FieldName}: the type '{p}' has no generated form (string, id, ref, int, decimal, percent, money, bool, date, datetime, oneOf and value objects do)"

    let private collect (rs: Result<'a, string> list) : Result<'a list, string list> =
        match rs |> List.choose (function Error e -> Some e | Ok _ -> None) with
        | [] -> Ok(rs |> List.choose (function Ok v -> Some v | Error _ -> None))
        | es -> Error es

    let private dupes (xs: string list) = xs |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst

    /// Definitions by name, or an error when one is missing, repeated, or contains itself.
    let private resolve (c: EventContract) (where: string) : Result<Map<string, EventDefinition>, string list> =
        let names = c.Definitions |> List.map (fun d -> d.DefinitionName)
        let defs = c.Definitions |> List.map (fun d -> d.DefinitionName, d) |> Map.ofList
        let objs (fs: EventField list) = fs |> List.choose (fun f -> match f.Kind with Object n -> Some n | _ -> None)
        let rec reaches (seen: string list) (n: string) : string option =
            if List.contains n seen then Some n
            else
                match Map.tryFind n defs with
                | None -> None
                | Some d -> objs d.DefinitionFields |> List.tryPick (reaches (n :: seen))
        let errs =
            [ for d in dupes names -> $"{where}: the value object '{d}' is defined twice"
              for n in objs c.EventFields @ (c.Definitions |> List.collect (fun d -> objs d.DefinitionFields)) |> List.distinct do
                  if not (Map.containsKey n defs) then yield $"{where}: the value object '{n}' has no definition"
              for d in c.Definitions do
                  match objs d.DefinitionFields |> List.tryPick (reaches [ d.DefinitionName ]) with
                  | Some loop -> yield $"{where}.{d.DefinitionName}: the value object contains itself (through '{loop}'), which no type can hold"
                  | None -> () ]
        if errs.IsEmpty then Ok defs else Error errs

    // ---------- C# ----------

    let private enumMember (where: string) (fname: string) (v: string) =
        let m = pascal v
        if isIdent m then Ok m else Error $"{where}.{fname}: the value '{v}' cannot be a C# enum member name"

    /// The scope a record declares: property names, nested value-object types and enum types must all differ from each other,
    /// from the record's own name and from its constants, or the C# would not compile.
    let private scopeErrors (where: string) (owner: string) (reserved: string list) (fields: EventField list) (nested: string list) =
        let props = fields |> List.map (fun f -> f.FieldName, pascal f.FieldName)
        let enums = fields |> List.choose (fun f -> match f.Kind with OneOf _ -> Some(f.FieldName, pascal f.FieldName + "Value") | _ -> None)
        [ for (n, p) in props do
              if not (isIdent p) then yield $"{where}.{n}: '{n}' cannot be a C# property name"
              elif p = owner then yield $"{where}.{n}: the property name '{p}' equals its type's name"
              elif List.contains p reserved then yield $"{where}.{n}: the property name '{p}' is used by a generated constant"
          for d in dupes (props |> List.map snd) -> $"{where}: two fields become the property '{d}'"
          for (n, e) in enums do
              if List.contains e (props |> List.map snd) || List.contains e nested then yield $"{where}.{n}: the enum name '{e}' collides with another name"
          for d in nested do
              if List.contains d (props |> List.map snd) then yield $"{where}: the value object '{d}' and a property of the same name cannot both be members of one type" ]

    /// Nested types are written out in full (Event.Money, Event.Money.StatusValue): a record's parameter list does not see its own members by their bare names.
    let private clrField (types: Map<string, string>) (evType: string) (path: string) (where: string) (f: EventField) : Result<string, string> =
        match f.Kind with
        | OneOf _ -> Ok(path + "." + pascal f.FieldName + "Value")
        | Object n -> Ok(evType + "." + pascal n)
        | _ -> scalar types where f

    let private enumBlock (where: string) (indent: string) (f: EventField) : Result<string list, string> =
        match f.Kind with
        | OneOf vs ->
            let name = pascal f.FieldName + "Value"
            let members = vs |> List.map (enumMember where f.FieldName)
            match members |> List.tryPick (function Error e -> Some e | _ -> None) with
            | Some e -> Error e
            | None ->
                let ms = members |> List.choose (function Ok m -> Some m | _ -> None)
                match dupes ms with
                | d :: _ -> Error $"{where}.{f.FieldName}: two values become the enum member '{d}'"
                | [] ->
                    let conv = name + "Converter"
                    let pairs = List.zip vs ms
                    Ok [ yield $"{indent}[JsonConverter(typeof({conv}))]"
                         yield $"{indent}public enum {name} {{ {joined ms} }}"
                         yield $"{indent}public sealed class {conv} : JsonConverter<{name}>"
                         yield $"{indent}{{"
                         yield $"{indent}    public override {name} Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() switch"
                         yield $"{indent}    {{"
                         for (v, m) in pairs do yield $"{indent}        {quote v} => {name}.{m},"
                         yield $"{indent}        var other => throw new JsonException($\"'{{other}}' is not a value of {f.FieldName}\")"
                         yield $"{indent}    }};"
                         yield $"{indent}    public override void Write(Utf8JsonWriter writer, {name} value, JsonSerializerOptions options) => writer.WriteStringValue(value switch"
                         yield $"{indent}    {{"
                         for (v, m) in pairs do yield $"{indent}        {name}.{m} => {quote v},"
                         yield $"{indent}        _ => throw new JsonException(\"unknown {name}\")"
                         yield $"{indent}    }});"
                         yield $"{indent}}}" ]
        | _ -> Ok []

    let private recordBlock (types: Map<string, string>) (evType: string) (path: string) (where: string) (indent: string) (name: string) (fields: EventField list) (body: string list) : Result<string list, string list> =
        let parts = fields |> List.map (fun f -> clrField types evType path where f |> Result.map (fun t -> f, t))
        let enums = fields |> List.map (enumBlock where (indent + "    "))
        match collect (parts |> List.map id), collect enums with
        | Ok ps, Ok es ->
            let last = ps.Length - 1
            let args =
                ps |> List.mapi (fun i (f, t) ->
                    let tail = if i = last then ")" else ","
                    $"{indent}    [property: JsonPropertyName({quote f.FieldName})] {t} {pascal f.FieldName}{tail}")
            let head = if ps.IsEmpty then [ $"{indent}public sealed record {name}()" ] else $"{indent}public sealed record {name}(" :: args
            let inner = (List.concat es) @ body
            Ok(if inner.IsEmpty then (head |> List.mapi (fun i l -> if i = head.Length - 1 then l + ";" else l)) else head @ [ $"{indent}{{" ] @ inner @ [ $"{indent}}}" ])
        | a, b -> Error((match a with Error e -> e | _ -> []) @ (match b with Error e -> e | _ -> []))

    /// A value for each field, the same every time: the round-trip test builds and reads back this.
    let rec private sample (defs: Map<string, EventDefinition>) (types: Map<string, string>) (evType: string) (path: string) (f: EventField) : string =
        match f.Kind with
        | OneOf(v :: _) -> path + "." + pascal f.FieldName + "Value." + pascal v
        | OneOf [] -> "default"
        | Object n ->
            let d = defs.[n]
            let args = String.Join(", ", d.DefinitionFields |> List.map (sample defs types evType (evType + "." + pascal n)))
            $"new {evType}.{pascal n}({args})"
        | _ ->
            match clr types (primitiveName f) with
            | Some "string" -> quote ("sample-" + f.FieldName)
            | Some "int" -> "1"
            | Some "long" -> "1L"
            | Some "decimal" -> "1.5m"
            | Some "bool" -> "true"
            | Some "DateOnly" -> "new DateOnly(2027, 1, 1)"
            | Some "DateTimeOffset" -> "new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)"
            | Some "Guid" -> "new Guid(\"00000000-0000-0000-0000-000000000001\")"
            | _ -> "default"

    let private header = [ "// <auto-generated>"; "// Generated by the Factory from the design's event contract. Do not edit: change the design and regenerate."; "// </auto-generated>"; "#nullable enable" ]

    let nsOf (pack: string) = "Contracts.Events." + (if pack = "" then "Default" else pascal pack)
    let private folder (pack: string) = if pack = "" then "Default" else pascal pack

    /// The event record and its round-trip test, or every problem found (each names pack/Event.field).
    let csharp (types: Map<string, string>) (c: EventContract) : Result<File list, string list> =
        let where = $"{c.Pack}/{c.EventName}"
        let evType = c.EventName
        let reserved = [ "EventName"; "EventVersion"; "PackId" ]
        let problems =
            [ if not (isIdent c.EventName) then yield $"{where}: the event name is not a C# identifier"
              if c.Pack <> "" && not (isIdent (pascal c.Pack)) then yield $"{where}: the pack id is not usable as a C# namespace"
              yield! scopeErrors where evType reserved c.EventFields (c.Definitions |> List.map (fun d -> pascal d.DefinitionName))
              for d in c.Definitions do
                  if pascal d.DefinitionName = evType then yield $"{where}: the value object '{d.DefinitionName}' has the event's name"
                  yield! scopeErrors $"{where}.{d.DefinitionName}" (pascal d.DefinitionName) [] d.DefinitionFields [] ]
        match problems, resolve c where with
        | [], Ok defs ->
            let nested =
                c.Definitions
                |> List.map (fun d -> recordBlock types evType (evType + "." + pascal d.DefinitionName) $"{where}.{d.DefinitionName}" "    " (pascal d.DefinitionName) d.DefinitionFields [])
            let constants =
                [ $"    public const string EventName = {quote c.EventName};"
                  $"    public const string PackId = {quote c.Pack};"
                  $"    public const string EventVersion = {quote c.EventVersion};" ]
            let nestedErrors = nested |> List.collect (function Error e -> e | Ok _ -> [])
            match nestedErrors with
            | _ :: _ -> Error nestedErrors
            | [] ->
                let blocks = nested |> List.choose (function Ok ls -> Some ls | Error _ -> None)
                let body = constants @ (blocks |> List.collect (fun b -> "" :: b))
                match recordBlock types evType evType where "" evType c.EventFields body with
                | Error es -> Error es
                | Ok lines ->
                    let ns = nsOf c.Pack
                    let rec' =
                        String.Join("\n", header @ [ "using System;"; "using System.Text.Json;"; "using System.Text.Json.Serialization;"; ""; $"namespace {ns};"; "" ] @ lines) + "\n"
                    let sampleArgs = String.Join(", ", c.EventFields |> List.map (sample defs types evType evType))
                    let names = c.EventFields |> List.map (fun f -> quote f.FieldName)
                    let test =
                        String.Join("\n",
                            [ yield! header
                              yield "using System;"
                              yield "using System.Linq;"
                              yield "using System.Text.Json;"
                              yield "using Xunit;"
                              yield $"using {ns};"
                              yield ""
                              yield $"namespace Contracts.EventTests.{folder c.Pack};"
                              yield ""
                              yield $"public sealed class {c.EventName}RoundTrip"
                              yield "{"
                              yield "    [Fact]"
                              yield "    public void The_event_reads_back_as_it_was_written_under_the_names_of_the_design()"
                              yield "    {"
                              yield $"        var sent = new {evType}({sampleArgs});"
                              yield "        var json = JsonSerializer.Serialize(sent);"
                              yield $"        var back = JsonSerializer.Deserialize<{evType}>(json);"
                              yield "        Assert.Equal(sent, back);"
                              yield "        using var doc = JsonDocument.Parse(json);"
                              yield $"        Assert.Equal(new string[] {{ {joined names} }}, doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());"
                              yield "    }"
                              yield "}" ]) + "\n"
                    Ok [ { Path = $"{csharpRoot}/{folder c.Pack}/{c.EventName}.g.cs"; Text = rec' }
                         { Path = $"{testRoot}/{folder c.Pack}/{c.EventName}.RoundTrip.g.cs"; Text = test } ]
        | ps, Error es -> Error(ps @ es)
        | ps, Ok _ -> Error ps

    // ---------- TypeScript ----------

    let private tsKey (n: string) = if n.Length > 0 && (Char.IsLetter n.[0] || n.[0] = '_') && n |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') then n else quote n

    let private tsType (types: Map<string, string>) (where: string) (f: EventField) : Result<string, string> =
        match f.Kind with
        | OneOf vs -> Ok(String.Join(" | ", vs |> List.map quote))
        | Object n -> Ok n
        | _ -> scalar types where f |> Result.map tsOf

    let private tsInterface (types: Map<string, string>) (where: string) (name: string) (fields: EventField list) : Result<string list, string> =
        fields
        |> List.map (fun f -> tsType types where f |> Result.map (fun t -> $"  {tsKey f.FieldName}: {t};"))
        |> collect
        |> Result.map (fun ls -> [ $"export interface {name} {{" ] @ ls @ [ "}" ])
        |> Result.mapError (String.concat "; ")

    /// The TypeScript form of an event: interfaces with the exact JSON names, string unions for oneOf, and the name and version.
    let typescript (types: Map<string, string>) (c: EventContract) : Result<File, string list> =
        let where = $"{c.Pack}/{c.EventName}"
        let safePack = c.Pack <> "" && c.Pack |> Seq.forall (fun ch -> Char.IsAsciiLetterOrDigit ch || ch = '-' || ch = '_')
        let problems =
            [ if not (isIdent c.EventName) then yield $"{where}: the event name is not a TypeScript identifier"
              if not safePack then yield $"{where}: the pack id '{c.Pack}' cannot be a folder name"
              for d in c.Definitions do if d.DefinitionName = c.EventName then yield $"{where}: the value object '{d.DefinitionName}' has the event's name"
              for d in dupes (c.EventFields |> List.map (fun f -> f.FieldName)) -> $"{where}: the field '{d}' is declared twice" ]
        match problems, resolve c where with
        | [], Ok _ ->
            let defs = c.Definitions |> List.map (fun d -> tsInterface types $"{where}.{d.DefinitionName}" d.DefinitionName d.DefinitionFields)
            match collect (defs |> List.map (Result.mapError id)), tsInterface types where c.EventName c.EventFields with
            | Ok ds, Ok ev ->
                let text =
                    String.Join("\n",
                        [ "// Generated by the Factory from the design's event contract. Do not edit: change the design and regenerate."
                          ""
                          yield! ds |> List.collect (fun d -> d @ [ "" ])
                          yield! ev
                          ""
                          $"export const {c.EventName}Event = {{ name: {quote c.EventName}, pack: {quote c.Pack}, version: {quote c.EventVersion} }} as const;" ]) + "\n"
                Ok { Path = $"{tsRoot}/{c.Pack}/{kebab c.EventName}.ts"; Text = text }
            | a, b -> Error((match a with Error e -> e | _ -> []) @ (match b with Error e -> [ e ] | _ -> []))
        | ps, Error es -> Error(ps @ es)
        | ps, Ok _ -> Error ps

    // ---------- the task brief ----------

    let csharpPath (c: EventContract) = $"{csharpRoot}/{folder c.Pack}/{c.EventName}.g.cs"
    let tsPath (c: EventContract) = $"{tsRoot}/{c.Pack}/{kebab c.EventName}.ts"

    /// "Event contracts generated for this design": the events the task's elements publish or consume, with the generated files that exist
    /// (`files` are the seeded (repo, path) pairs) in the repos of the task's elements (`repoOf`). None when none applies, so a brief
    /// without events is byte-identical to what it was.
    let section (contracts: EventContract list) (elements: string list) (repoOf: string -> string) (files: (string * string) list) : string option =
        let mine (ids: string list) = ids |> List.exists (fun e -> elements |> List.exists (RelationshipBrief.related e))
        let repos = elements |> List.map repoOf |> List.distinct
        let has (path: string) = files |> List.exists (fun (r, p) -> p = path && List.contains r repos)
        let line (c: EventContract) =
            let role = if mine c.Publishers && mine c.Consumers then "publish and consume" elif mine c.Publishers then "publish" else "consume"
            let where =
                [ if has (csharpPath c) then yield $"C# `{csharpPath c}` (`{nsOf c.Pack}.{c.EventName}`)"
                  if has (tsPath c) then yield $"TypeScript `{tsPath c}`" ]
            let files = if where.IsEmpty then "no generated file for this repo" else String.Join("; ", where)
            $"- You {role} `{c.Pack}/{c.EventName}` (version {c.EventVersion}): {files}"
        match contracts |> List.filter (fun c -> mine c.Publishers || mine c.Consumers) with
        | [] -> None
        | cs ->
            let lines = cs |> List.sortBy (fun c -> c.Pack, c.EventName) |> List.map line
            Some(
                "## Event contracts generated for this design\n\n"
                + "These types are generated from the design and are the one definition of each event: the publisher and the consumer use the same type. "
                + "Use them; do not declare another type for the event, do not edit the generated files (they are protected) and do not change a field. "
                + "If the event has to change, call raise_needs_decision: that is a design change.\n\n"
                + String.Join("\n", lines) + "\n")
