module Factory.Core.Tests.EventContractsTests

open Factory.Core
open Factory.Core.Tests.Support

let private prim n t = { FieldName = n; Kind = Primitive t }
let private money = { DefinitionName = "Money"; DefinitionFields = [ prim "amount" "decimal"; { FieldName = "currency"; Kind = OneOf [ "GBP"; "USD" ] } ] }
let private line = { DefinitionName = "Line"; DefinitionFields = [ { FieldName = "price"; Kind = Object "Money" }; prim "rate_on_line" "percent" ] }
let private placed: EventContract =
    { Pack = "orders"; EventName = "OrderPlaced"; EventVersion = "ae43a841a13c9c9d"; Publishers = [ "Shop/Api" ]; Consumers = [ "Shop/Mail" ]
      EventFields =
        [ prim "orderId" "id"; { FieldName = "total"; Kind = Object "Money" }; { FieldName = "lines"; Kind = Object "Line" }
          prim "count" "int"; prim "placed" "datetime"; prim "day" "date"; prim "paid" "bool"; prim "note" "string"
          { FieldName = "status"; Kind = OneOf [ "new"; "paid" ] }; { FieldName = "customer"; Kind = Ref "Order" } ]
      Definitions = [ line; money ] }

let private csharp types c = EventContracts.csharp types c
let private record' types c = match csharp types c with Ok(f :: _) -> f.Text | other -> failwithf "%A" other
let private errors types c = match csharp types c with Error es -> es | Ok _ -> []

let private repoOf (_: string) = "."
/// The seeded files of repo "." : the C# record, and the TS type when the repo also gets TS contracts.
let private files cs ts =
    [ if cs then yield ".", "generated/contracts/events/csharp/Orders/OrderPlaced.g.cs"
      if ts then yield ".", "generated/contracts/events/ts/orders/order-placed.ts" ]

let tests: (string * (unit -> unit)) list =
    [ "event contracts: the C# record keeps the pack's exact names and the brief's type table", fun () ->
          let t = record' Map.empty placed
          check (t.Contains "[property: JsonPropertyName(\"orderId\")] string OrderId,") "id is a string"
          check (t.Contains "[property: JsonPropertyName(\"count\")] int Count,") "int"
          check (t.Contains "DateTimeOffset Placed") "datetime"
          check (t.Contains "DateOnly Day") "date"
          check (t.Contains "bool Paid") "bool"
          check (t.Contains "[property: JsonPropertyName(\"customer\")] string Customer)") "ref is a string"
          check (t.Contains "[property: JsonPropertyName(\"rate_on_line\")] decimal RateOnLine") "rate_on_line keeps its name; percent is decimal"
          check (t.Contains "Money Total") "a value object is a nested record"
          check (t.Contains "public sealed record Money(") "nested record"
          check (t.Contains "public const string EventVersion = \"ae43a841a13c9c9d\";") "version constant"
          check (t.Contains "public const string EventName = \"OrderPlaced\";") "name constant"
          check (t.Contains "namespace Contracts.Events.Orders;") "namespace"
          check (t.Contains "public enum CurrencyValue { GBP, USD }") "oneOf is a string-valued enum"
      "event contracts: every event also gets a round-trip test under the generated tests folder", fun () ->
          match csharp Map.empty placed with
          | Ok [ r; t ] ->
              equal "generated/contracts/events/csharp/Orders/OrderPlaced.g.cs" r.Path "record path"
              equal "generated/contracts/event-tests/Orders/OrderPlaced.RoundTrip.g.cs" t.Path "test path"
              check (t.Text.Contains "JsonSerializer.Deserialize<OrderPlaced>") "reads back"
              check (t.Text.Contains "Assert.Equal(sent, back)") "compares"
              check (t.Text.Contains "\"rate_on_line\"" |> not) "the names checked are the event's own fields"
              check (t.Text.Contains "\"orderId\"") "checks the wire names"
          | other -> failwithf "%A" other
      "event contracts: the policy may re-map id and money; anything else is refused", fun () ->
          let t = record' (Map.ofList [ "id", "Guid"; "money", "string" ]) { placed with EventFields = [ prim "orderId" "id"; prim "fee" "money" ] }
          check (t.Contains "Guid OrderId") "id as Guid"
          check (t.Contains "string Fee") "money as string"
          equal [] (EventContracts.checkOverrides (Map.ofList [ "id", "Guid"; "money", "string"; "int", "long" ])) "allowed"
          check ((EventContracts.checkOverrides (Map.ofList [ "id", "Uri" ])).Length = 1) "a CLR type outside the list"
          check ((EventContracts.checkOverrides (Map.ofList [ "date", "string" ])).Length = 1) "a key that cannot be re-mapped"
      "event contracts: nested types are written out in full, in the record and in its round-trip test", fun () ->
          match csharp Map.empty placed with
          | Ok [ r; t ] ->
              check (r.Text.Contains "OrderPlaced.Money Total,") "the event's own parameter list"
              check (r.Text.Contains "OrderPlaced.StatusValue Status,") "the event's own enum"
              check (r.Text.Contains "OrderPlaced.Money Price,") "a value object inside a value object"
              check (r.Text.Contains "OrderPlaced.Money.CurrencyValue Currency)") "an enum inside a value object"
              check (t.Text.Contains "new OrderPlaced.Money(") "the sample builds the nested record"
              check (t.Text.Contains "OrderPlaced.StatusValue.New") "the sample names the enum in full"
              check (t.Text.Contains "OrderPlaced.Money.CurrencyValue.GBP") "the sample names a nested enum in full"
          | other -> failwithf "%A" other
      "event contracts: an event with no payload still compiles, and its test names the empty property list as strings", fun () ->
          match csharp Map.empty { placed with EventName = "Pinged"; EventFields = []; Definitions = [] } with
          | Ok [ r; t ] ->
              check (r.Text.Contains "public sealed record Pinged()") "no parameters"
              check (t.Text.Contains "new Pinged()") "built without arguments"
              check (t.Text.Contains "new string[] {  }") "a typed, empty array"
          | other -> failwithf "%A" other
      "event contracts: a hand-written type is a finding only in the language the event was generated for", fun () ->
          let added (file: string) = [ file, [ 1, (if file.EndsWith ".cs" then "public record Pinged(string X);" else "export interface Pinged { x: string }") ] ]
          let kinds ev file = GeneratedBoundary.eventFindings ev (added file) |> List.length
          equal 1 (kinds [ "orders", "Pinged", "cs" ] "src/A.cs") "C# generated, C# declaration"
          equal 0 (kinds [ "orders", "Pinged", "ts" ] "src/A.cs") "only TS generated: a C# declaration is its own"
          equal 1 (kinds [ "orders", "Pinged", "ts" ] "src/a.ts") "TS generated, TS declaration"
      "event contracts: an unknown type fails and names the field", fun () ->
          let es = errors Map.empty { placed with EventFields = [ prim "orderId" "id"; prim "blob" "bytes" ] }
          check (es |> List.exists (fun e -> e.StartsWith "orders/OrderPlaced.blob:")) $"names the field, got {es}"
      "event contracts: names that cannot be C#, or collide, fail and name the field", fun () ->
          let es1 = errors Map.empty { placed with EventFields = [ prim "a_b" "string"; prim "aB" "string" ] }
          check (es1 |> List.exists (fun e -> e.Contains "two fields become the property 'AB'")) $"{es1}"
          let es2 = errors Map.empty { placed with EventFields = [ prim "eventName" "string" ] }
          check (es2 |> List.exists (fun e -> e.StartsWith "orders/OrderPlaced.eventName:")) $"{es2}"
          let es3 = errors Map.empty { placed with EventFields = [ { FieldName = "s"; Kind = OneOf [ "a-b"; "a_b" ] } ] }
          check (es3 |> List.exists (fun e -> e.Contains "two values become the enum member 'AB'")) $"{es3}"
          let es4 = errors Map.empty { placed with EventFields = [ prim "Money" "string" ] }
          check (es4 |> List.exists (fun e -> e.Contains "'Money' and a property of the same name")) $"{es4}"
          let es5 = errors Map.empty { placed with EventFields = [ { FieldName = "s"; Kind = OneOf [ "1st" ] } ] }
          check (es5 |> List.exists (fun e -> e.Contains "orders/OrderPlaced.s")) $"{es5}"
      "event contracts: a value object with no definition, or that contains itself, fails", fun () ->
          let missing = errors Map.empty { placed with Definitions = [ line ] }
          check (missing |> List.exists (fun e -> e.Contains "'Money' has no definition")) $"{missing}"
          let loop = { DefinitionName = "Node"; DefinitionFields = [ { FieldName = "next"; Kind = Object "Node" } ] }
          let es = errors Map.empty { placed with EventFields = [ { FieldName = "n"; Kind = Object "Node" } ]; Definitions = [ loop ] }
          check (es |> List.exists (fun e -> e.Contains "contains itself")) $"{es}"
      "event contracts: two runs give byte-identical files", fun () ->
          equal (csharp Map.empty placed) (csharp Map.empty placed) "csharp"
          equal (EventContracts.typescript Map.empty placed) (EventContracts.typescript Map.empty placed) "ts"
      "event contracts: the TypeScript form has the exact names, named types and string unions", fun () ->
          match EventContracts.typescript Map.empty placed with
          | Ok f ->
              equal "generated/contracts/events/ts/orders/order-placed.ts" f.Path "path"
              check (f.Text.Contains "export interface Money {") "named type"
              check (f.Text.Contains "  currency: \"GBP\" | \"USD\";") "union"
              check (f.Text.Contains "  rate_on_line: number;") "exact name, number"
              check (f.Text.Contains "  placed: string;") "datetime is a string"
              check (f.Text.Contains "  total: Money;") "reference to the named type"
              check (f.Text.Contains "version: \"ae43a841a13c9c9d\"") "version"
          | Error es -> failwithf "%A" es
      "event contracts: the TypeScript form follows the policy (Guid is a string, long a number)", fun () ->
          match EventContracts.typescript (Map.ofList [ "id", "Guid"; "int", "long" ]) { placed with EventFields = [ prim "orderId" "id"; prim "n" "int" ]; Definitions = [] } with
          | Ok f -> check (f.Text.Contains "orderId: string;" && f.Text.Contains "n: number;") f.Text
          | Error es -> failwithf "%A" es
      "event contracts: the brief names the generated files for a publisher and a consumer, and nothing for others", fun () ->
          let pub = EventContracts.section [ placed ] [ "Shop/Api" ] repoOf (files true false) |> Option.defaultWith (fun () -> failwith "none")
          check (pub.Contains "You publish `orders/OrderPlaced` (version ae43a841a13c9c9d)") pub
          check (pub.Contains "`generated/contracts/events/csharp/Orders/OrderPlaced.g.cs` (`Contracts.Events.Orders.OrderPlaced`)") pub
          check (pub.Contains "TypeScript" |> not) "no TS when the repo has none"
          let con = EventContracts.section [ placed ] [ "Shop/Mail" ] repoOf (files true true) |> Option.defaultWith (fun () -> failwith "none")
          check (con.Contains "You consume") con
          check (con.Contains "generated/contracts/events/ts/orders/order-placed.ts") con
          equal None (EventContracts.section [ placed ] [ "Shop/Web" ] repoOf (files true true)) "unrelated"
          equal None (EventContracts.section [] [ "Shop/Api" ] repoOf (files true true)) "no events"
      "event contracts: contracts round-trip through the handover JSON, and absent means none", fun () ->
          let node = System.Text.Json.Nodes.JsonObject()
          for (k, v) in EventContractsJson.write [ placed ] do node.[k] <- v
          equal (Ok [ placed ]) (EventContractsJson.read node.["eventContracts"]) "round trip"
          equal (Ok []) (EventContractsJson.read null) "absent"
          equal [] (EventContractsJson.write []) "nothing written" ]
