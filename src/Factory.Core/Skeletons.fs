namespace Factory.Core

open System
open System.Text
open System.Text.RegularExpressions

/// Skeletons with marked gaps (slice 4b): for a new element the design fixes the structure and leaves only the logic open. The handler
/// is the class that does the work when one request or one event arrives. It is a separate gap file, created once, in the element's own
/// production folder; the generated interface it implements is never written by hand (its members are read from the generated file).
/// Everything here is pure: the caller reads the integration tree into a `Tree` and writes what `plan` returns. C# only.
[<RequireQualifiedAccess>]
module Skeletons =

    /// Where the Factory's own registration files go (protected and drift-checked with the rest of `generated/contracts`).
    let handlersRoot = "generated/contracts/handlers"
    /// A repo's own shape for a gap file; the default is used without it.
    let templatePath = ".factory/templates/handler.cs.txt"

    let marker (id: string) = $"\"GAP {id}\""
    let private throwExpr (id: string) = $"throw new NotImplementedException({marker id})"

    /// One member of the generated interface, as NSwag wrote it.
    type Member = { Returns: string; Name: string; Params: string }

    /// One gap: `Id` is what the marker names (an operationId, or `pack/Event`), `Refs` the requirements and criteria it serves.
    type Gap = { Id: string; Member: Member option; Event: string option; Refs: string }

    /// What the caller read from the integration tree of one repo.
    type Tree = { Files: string list; Read: string -> string option; Template: string option }

    /// A gap file to create. `Register` is (interface type, class), both fully qualified, for the registration method.
    type Item =
        { Path: string
          Text: string
          Element: string
          Interface: string
          Class: string
          Gaps: Gap list
          Register: string * string
          /// Set when the element has no project yet: the first task creates one.
          NewProject: string option }

    type Reported = { Subject: string; Reason: string }

    type Plan =
        { Items: Item list
          /// Generated Factory files (path, text) written with the gap files: the event handler interface and the registration.
          Generated: (string * string) list
          Reported: Reported list
          /// What stops the run: a project that does not compile `generated/`, with the line to add.
          Problems: string list }

    let emptyPlan = { Items = []; Generated = []; Reported = []; Problems = [] }

    // ---------- reading the generated interface ----------

    let private ws = Regex(@"\s+", RegexOptions.Compiled)
    let private memberRe = Regex(@"^(?<ret>.+?)\s+(?<name>[A-Za-z_]\w*)\s*\((?<params>.*)\)$", RegexOptions.Compiled ||| RegexOptions.Singleline)

    /// The body of `interface <name> { ... }`, or None.
    let private body (name: string) (text: string) : string option =
        let m = Regex.Match(text, $@"\binterface\s+{Regex.Escape name}\b[^{{]*\{{")
        if not m.Success then None
        else
            let start = m.Index + m.Length
            let mutable depth = 1
            let mutable i = start
            while depth > 0 && i < text.Length do
                (if text.[i] = '{' then depth <- depth + 1 elif text.[i] = '}' then depth <- depth - 1)
                i <- i + 1
            if depth = 0 then Some(text.Substring(start, i - 1 - start)) else None

    /// The members of the generated server interface `I<stem>Controller` in the order NSwag wrote them. None when the file does not hold it.
    let parseInterface (stem: string) (text: string) : Member list option =
        body $"I{stem}Controller" text
        |> Option.map (fun b ->
            b.Split('\n')
            |> Array.map (fun l -> l.Trim())
            |> Array.filter (fun l -> l <> "" && not (l.StartsWith "//") && not (l.StartsWith "["))
            |> String.concat " "
            |> fun s -> s.Split(';', StringSplitOptions.RemoveEmptyEntries)
            |> Array.choose (fun s ->
                let m = memberRe.Match(s.Trim())
                if m.Success then Some { Returns = ws.Replace(m.Groups.["ret"].Value, " "); Name = m.Groups.["name"].Value; Params = ws.Replace(m.Groups.["params"].Value, " ").Trim() }
                else None)
            |> List.ofArray)

    // ---------- is there already an implementation? ----------

    let private implRe (ifaceExpr: string) =
        Regex($@"\b(class|record|struct)\s+\w+[^{{;=]*:[^{{]*\b{ifaceExpr}", RegexOptions.Singleline)

    /// A class, record or struct that lists `I<stem>Controller` among its bases.
    let implementsController (stem: string) (text: string) =
        (implRe $@"(?:[\w.]*\.)?I{Regex.Escape stem}Controller\b").IsMatch text

    /// A class that lists `IEventHandler<Event>` among its bases.
    let handlesEvent (eventName: string) (text: string) =
        (implRe $@"(?:[\w.]*\.)?IEventHandler\s*<\s*(?:[\w.]*\.)?{Regex.Escape eventName}\s*>").IsMatch text

    // ---------- where the file goes ----------

    let private commas (xs: string list) = String.Join(", ", xs)
    let private ands (xs: string list) = String.Join(" and ", xs)

    let private isTestSeg (s: string) =
        let l = s.ToLowerInvariant()
        l = "test" || l = "tests" || l.EndsWith ".tests" || l.EndsWith ".test"

    /// The one production folder of an element's code areas. Test areas are not production. Several folders, or none, is an error that says so.
    let folderOf (areas: PathPattern list) : Result<string, string> =
        let folder (a: PathPattern) =
            let segs = PathPattern.literalPrefix a
            let segs = if PathPattern.isExact a && segs.Length > 1 && (List.last segs).Contains '.' then List.take (segs.Length - 1) segs else segs
            segs
        let prod = areas |> List.map folder |> List.filter (fun s -> not s.IsEmpty && not (List.exists isTestSeg s)) |> List.map (String.concat "/") |> List.distinct
        match prod with
        | [ f ] -> Ok f
        | [] -> Error $"the element's code areas ({commas (areas |> List.map (fun a -> a.Value))}) name no production folder"
        | fs -> Error $"the element's code areas name {fs.Length} production folders ({commas fs}), so the Factory cannot tell which one holds the handler"

    let private under (folder: string) (path: string) = path.StartsWith(folder + "/", StringComparison.Ordinal)

    /// The project that owns `folder`: the nearest .csproj in it or above it.
    let projectOf (files: string list) (folder: string) : string option =
        let dir (p: string) = match p.LastIndexOf '/' with -1 -> "" | i -> p.Substring(0, i)
        files
        |> List.filter (fun p -> p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        |> List.filter (fun p -> let d = dir p in d = "" || d = folder || under d folder)
        |> List.sortByDescending (fun p -> (dir p).Length)
        |> List.tryHead

    let private compilesGenerated (projectPath: string) (text: string) =
        let atRoot = not (projectPath.Contains '/')
        atRoot || text.Replace('\\', '/').Contains "generated/"

    /// The line that makes a project compile what the gap files need.
    let private compileLines (projectPath: string) (stems: string list) (events: bool) =
        let dir = match projectPath.LastIndexOf '/' with -1 -> "" | i -> projectPath.Substring(0, i)
        let up = if dir = "" then "" else String.replicate (dir.Split('/').Length) "../"
        [ for s in stems -> $"<Compile Include=\"{up}generated/contracts/csharp/{s}/**/*.cs\" />"
          if events then yield $"<Compile Include=\"{up}generated/contracts/events/csharp/**/*.cs\" />"
          yield $"<Compile Include=\"{up}{handlersRoot}/**/*.cs\" />" ]

    // ---------- rendering ----------

    let defaultTemplate =
        String.Join("\n",
            [ "// Gap file. Yours to fill in; the Factory made it once and never overwrites it. Each GAP names what it is for."
              "// The interface it implements is generated and read-only; do not rename the class or change a signature."
              "{{Usings}}"
              ""
              "namespace {{Namespace}};"
              ""
              "public sealed class {{Class}} : {{Interface}}"
              "{"
              "{{Members}}"
              "}"
              "" ])

    let private render (template: string) (ns: string) (cls: string) (iface: string) (usings: string list) (members: string list) =
        template.Replace("{{Usings}}", String.Join("\n", usings |> List.map (fun u -> $"using {u};")))
                .Replace("{{Namespace}}", ns).Replace("{{Class}}", cls).Replace("{{Interface}}", iface)
                .Replace("{{Members}}", String.Join("\n\n", members))

    /// A template is usable only when it can hold the class and its members.
    let templateProblem (template: string) =
        [ "{{Class}}"; "{{Interface}}"; "{{Members}}"; "{{Namespace}}" ] |> List.tryFind (fun t -> not (template.Contains t))
        |> Option.map (fun t -> $"{templatePath} does not contain {t}")

    let private comment (g: Gap) = if g.Refs = "" then $"    // GAP {g.Id}" else $"    // GAP {g.Id}: {g.Refs}"

    let private httpMember (g: Gap) (m: Member) =
        String.Join("\n", [ comment g; $"    public {m.Returns} {m.Name}({m.Params})"; $"        => {throwExpr g.Id};" ])

    let private eventMember (g: Gap) (typeName: string) =
        String.Join("\n", [ comment g; $"    public Task HandleAsync({typeName} message, CancellationToken ct)"; $"        => {throwExpr g.Id};" ])

    /// The shared handler interface for events.
    let eventHandlerInterface =
        String.Join("\n",
            [ "// Generated by the Factory. Do not edit. Receiving from the queue and calling the handler is the code's own work."
              "using System.Threading;"
              "using System.Threading.Tasks;"
              ""
              "namespace Contracts.Events;"
              ""
              "public interface IEventHandler<in TEvent>"
              "{"
              "    Task HandleAsync(TEvent message, CancellationToken ct);"
              "}"
              "" ])

    /// `services.AddGeneratedHandlers()`: every handler the Factory made a gap file for, scoped.
    let registration (pairs: (string * string) list) =
        String.Join("\n",
            [ "// Generated by the Factory. Do not edit. Add one call to Program.cs: builder.Services.AddGeneratedHandlers();"
              "using Microsoft.Extensions.DependencyInjection;"
              ""
              "namespace Contracts.Handlers;"
              ""
              "public static class GeneratedHandlers"
              "{"
              "    public static IServiceCollection AddGeneratedHandlers(this IServiceCollection services)"
              "    {"
              yield! pairs |> List.sort |> List.map (fun (i, c) -> $"        services.AddScoped<{i}, {c}>();")
              "        return services;"
              "    }"
              "}"
              "" ])

    // ---------- the plan ----------

    let private repoOf (e: ElementSpec) = defaultArg e.Repo "."

    let private nameOk (s: string) = s.Length > 0 && Char.IsLetter s.[0] && s |> Seq.forall Char.IsAsciiLetterOrDigit

    /// Requirement and criterion ids for an element: the units that name it, and the frozen criteria about it.
    let refsOf (h: Handover) (e: ElementSpec) : string =
        let reqs =
            h.Units |> List.filter (fun u -> u.Elements |> List.exists (fun x -> x = e.Id.Value || x = e.Name)) |> List.collect (fun u -> u.Requirements)
        let acs =
            h.AcceptanceCriteria |> List.filter (fun c -> c.Element = e.Name || c.Element.EndsWith("/" + e.Name, StringComparison.Ordinal)) |> List.map (fun c -> c.Id)
        String.Join(", ", (List.distinct reqs |> List.sort) @ (List.distinct acs |> List.sort))

    let private camel (s: string) = if s = "" then s else string (Char.ToLowerInvariant s.[0]) + s.Substring 1

    let private ownsImpl (tree: Tree) (e: ElementSpec) (isImpl: string -> bool) =
        tree.Files
        |> List.exists (fun p -> p.EndsWith(".cs", StringComparison.Ordinal) && not (p.StartsWith("generated/", StringComparison.Ordinal))
                                 && e.CodeAreas |> List.exists (fun a -> PathPattern.matches a p)
                                 && (match tree.Read p with Some t -> isImpl t | None -> false))

    type private Decision =
        | Make of Item
        | Skip of Reported option
        | Stop of string

    /// A folder, a class name and a path for one handler of one element; an Error says why there is none.
    let private placement (tree: Tree) (e: ElementSpec) (cls: string) : Result<string * string * string, string> =
        match folderOf e.CodeAreas, EventContracts.pascal e.Name with
        | Error why, _ -> Error why
        | Ok _, ns when not (nameOk ns) -> Error $"the element's name '{e.Name}' cannot make a C# namespace"
        | Ok folder, ns ->
            let path = $"{folder}/{cls}.cs"
            if List.contains path tree.Files then Error $"{path} already exists (never overwritten)" else Ok(folder, path, "Handlers." + ns)

    let private projectNote (tree: Tree) (folder: string) (stems: string list) (events: bool) : Result<string option, string> =
        match projectOf tree.Files folder with
        | None ->
            let lines = compileLines $"{folder}/Project.csproj" stems events
            Ok(Some $"the element has no project yet: the first task creates `{folder}/<Name>.csproj`, which must compile generated/ (add {ands lines})")
        | Some p ->
            let text = defaultArg (tree.Read p) ""
            if compilesGenerated p text then Ok None
            else Error $"{p} does not compile generated/; add {ands (compileLines p stems events)}"

    let private httpItem (h: Handover) (tree: Tree) (e: ElementSpec) (source: string) (opIds: string list) : Decision =
        let stem = Codegen.stem source
        let serverPath = $"{Codegen.root}/{stem}/{stem}.Server.g.cs"
        match tree.Read serverPath with
        | None -> Skip None // this repo gets no generated server side for the file: nothing to implement
        | Some text ->
            match parseInterface stem text with
            | None -> Skip(Some { Subject = $"{e.Id.Value}: {source}"; Reason = $"{serverPath} holds no interface I{stem}Controller" })
            | Some [] -> Skip(Some { Subject = $"{e.Id.Value}: {source}"; Reason = $"I{stem}Controller has no members" })
            | Some members ->
                if ownsImpl tree e (implementsController stem) then
                    Skip(Some { Subject = $"{e.Id.Value}: {source}"; Reason = $"a class in the element's code areas already implements I{stem}Controller" })
                else
                    let cls = stem + "Handler"
                    match placement tree e cls with
                    | Error why -> Skip(Some { Subject = $"{e.Id.Value}: {source}"; Reason = why })
                    | Ok(folder, path, ns) ->
                        match projectNote tree folder [ stem ] false with
                        | Error line -> Stop line
                        | Ok note ->
                            let refs = refsOf h e
                            let gaps =
                                members |> List.map (fun m ->
                                    let id = opIds |> List.tryFind (fun o -> Codegen.clientMethod o = m.Name) |> Option.defaultValue (camel (m.Name.Replace("Async", "")))
                                    { Id = id; Member = Some m; Event = None; Refs = refs })
                            let iface = $"I{stem}Controller"
                            let members = gaps |> List.map (fun g -> httpMember g g.Member.Value)
                            let usings = [ "System"; "System.Threading"; "System.Threading.Tasks"; $"Contracts.{stem}" ]
                            let text = render (defaultArg tree.Template defaultTemplate) ns cls iface usings members
                            Make { Path = path; Text = text; Element = e.Id.Value; Interface = iface; Class = cls; Gaps = gaps
                                   Register = ($"global::Contracts.{stem}.{iface}", $"global::{ns}.{cls}"); NewProject = note }

    let private eventItem (h: Handover) (tree: Tree) (e: ElementSpec) (c: EventContract) : Decision =
        let subject = $"{e.Id.Value}: {c.Pack}/{c.EventName}"
        if not (List.contains (EventContracts.csharpPath c) tree.Files) then Skip None
        elif ownsImpl tree e (handlesEvent c.EventName) then
            Skip(Some { Subject = subject; Reason = $"a class in the element's code areas already handles {c.EventName}" })
        else
            let cls = c.EventName + "Handler"
            match placement tree e cls with
            | Error why -> Skip(Some { Subject = subject; Reason = why })
            | Ok(folder, path, ns) ->
                match projectNote tree folder [] true with
                | Error line -> Stop line
                | Ok note ->
                    let typeName = $"{EventContracts.nsOf c.Pack}.{c.EventName}"
                    let gap = { Id = $"{c.Pack}/{c.EventName}"; Member = None; Event = Some typeName; Refs = refsOf h e }
                    let iface = $"IEventHandler<{c.EventName}>"
                    let usings = [ "System"; "System.Threading"; "System.Threading.Tasks"; "Contracts.Events"; EventContracts.nsOf c.Pack ]
                    let text = render (defaultArg tree.Template defaultTemplate) ns cls iface usings [ eventMember gap c.EventName ]
                    Make { Path = path; Text = text; Element = e.Id.Value; Interface = iface; Class = cls; Gaps = [ gap ]
                           Register = ($"global::Contracts.Events.IEventHandler<global::{typeName}>", $"global::{ns}.{cls}"); NewProject = note }

    /// The gap files for one repo. Nothing is made for a repo the design serves no operation or consumes no event in.
    let plan (h: Handover) (repo: string) (tree: Tree) : Plan =
        match tree.Template |> Option.bind templateProblem with
        | Some why -> { emptyPlan with Problems = [ why ] }
        | None ->
            let mine = h.Elements |> List.filter (fun e -> repoOf e = repo && not e.CodeAreas.IsEmpty)
            let byId = mine |> List.map (fun e -> e.Id.Value, e) |> Map.ofList
            let served =
                h.Interfaces |> List.filter (fun i -> i.Kind = "operation" && i.Role = "serves" && i.File.IsSome && byId.ContainsKey i.Element)
                |> List.groupBy (fun i -> i.File.Value)
                |> List.sortBy fst
            let http =
                [ for (source, ifs) in served do
                      match ifs |> List.map (fun i -> i.Element) |> List.distinct with
                      | [ one ] when byId.[one].InScope -> yield httpItem h tree byId.[one] source (ifs |> List.map (fun i -> i.Id) |> List.distinct)
                      | [ _ ] -> ()
                      | many -> yield Skip(Some { Subject = source; Reason = $"{many.Length} elements ({commas many}) serve operations from this OpenAPI file, and one class cannot sit in two elements" }) ]
            let events =
                [ for c in h.EventContracts |> List.sortBy (fun c -> c.Pack, c.EventName) do
                      for id in c.Consumers |> List.distinct |> List.sort do
                          match Map.tryFind id byId with
                          | Some e when e.InScope -> yield eventItem h tree e c
                          | _ -> () ]
            let dedup (ds: Decision list) =
                let seen = System.Collections.Generic.HashSet<string>()
                ds |> List.map (fun d ->
                    match d with
                    | Make i when not (seen.Add i.Path) -> Skip(Some { Subject = $"{i.Element}: {i.Class}"; Reason = $"{i.Path} is already the gap file of another element with the same code area" })
                    | d -> d)
            let all = dedup (http @ events)
            let items = all |> List.choose (function Make i -> Some i | _ -> None)
            // The seed replaces generated/contracts, so the support files of an earlier run go with it: write them again while code still uses them.
            let uses (needle: string) =
                tree.Files |> List.exists (fun p -> p.EndsWith(".cs", StringComparison.Ordinal) && not (p.StartsWith("generated/", StringComparison.Ordinal))
                                                    && (match tree.Read p with Some t -> t.Contains needle | None -> false))
            let generated =
                [ if items |> List.exists (fun i -> i.Gaps |> List.exists (fun g -> g.Event.IsSome)) || uses "IEventHandler<" then yield $"{handlersRoot}/IEventHandler.g.cs", eventHandlerInterface
                  if not items.IsEmpty || uses "AddGeneratedHandlers" then yield $"{handlersRoot}/GeneratedHandlers.g.cs", registration (items |> List.map (fun i -> i.Register)) ]
            { Items = items
              Generated = generated
              Reported = all |> List.choose (function Skip(Some r) -> Some r | _ -> None)
              Problems = all |> List.choose (function Stop s -> Some s | _ -> None) |> List.distinct }

    // ---------- the task brief and the gate ----------

    /// What the task's brief says: the gap files of its elements, the gaps in each, and what to do. None when there is none.
    let briefSection (rows: (string * string * string * (string * string) list * string option) list) (elements: string list) : string option =
        let mine = rows |> List.filter (fun (_, el, _, _, _) -> List.contains el elements)
        if mine.IsEmpty then None
        else
            let line (path, _, iface, gaps: (string * string) list, note: string option) =
                let names = gaps |> List.map (fun (id, refs) -> if refs = "" then $"`{id}`" else $"`{id}` ({refs})")
                $"- `{path}` implements `{iface}`: gaps {commas names}" + (match note with Some n -> $". Note: {n}" | None -> "")
            Some(
                "## Skeleton handlers (the Factory wrote these gap files; you fill in the gaps)\n\n"
                + "The structure is fixed by the design: the handler class, the interface it implements and every signature. Only the logic is open. "
                + "Replace each `throw new NotImplementedException(\"GAP <id>\")` with the real body; do not rename the class or change a signature, and do not edit the generated interface. "
                + "A gap that still throws when you finish fails the task (`skeleton_gaps`). Handlers are registered by `AddGeneratedHandlers()` (generated); add that one call to `Program.cs`.\n\n"
                + String.Join("\n", mine |> List.sortBy (fun (p, _, _, _, _) -> p) |> List.map line) + "\n")

    /// The gaps of `ids` that the file text still leaves throwing.
    let openGaps (ids: string list) (text: string) : string list =
        ids |> List.filter (fun id -> text.Contains(throwExpr id) || Regex.IsMatch(text, $@"NotImplementedException\(\s*{Regex.Escape(marker id)}"))

    /// The failure text naming each gap still open in `path`.
    let private gapNames (ids: string list) = commas (ids |> List.map (fun i -> "GAP " + i))

    let gapMessage (path: string) (ids: string list) =
        $"The handler skeleton `{path}` still has unfilled gaps: {gapNames ids}. "
        + "Replace each `throw new NotImplementedException(\"GAP <id>\")` with the real implementation, keeping the class and signatures as generated."
