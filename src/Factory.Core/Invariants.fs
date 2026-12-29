namespace Factory.Core

open System.IO
open System.Text.RegularExpressions

/// One place the code breaks a model invariant: the rule, the file, the 1-based line and the line's text (trimmed, whitespace collapsed).
type InvariantFinding = { Invariant: ModelInvariant; File: string; Line: int; Text: string }

/// The design's own taste rules (designc invariants.json), judged over source text. The menu of rule kinds is closed (`InvariantRule`):
/// a new kind is a code change here, never a string a model can invent. Judged with the same ratchet as `AllowedEdges`: a finding the
/// baseline already had is debt, a new one is the task's. `Hard` findings fail the gate, `Soft` ones are advisory.
[<RequireQualifiedAccess>]
module Invariants =

    /// The rule kinds the menu offers, as written in invariants.json.
    let ruleNames = [ "structured-logging" ]

    let ruleName = function StructuredLogging -> "structured-logging"

    let private opts = RegexOptions.CultureInvariant ||| RegexOptions.Compiled

    // A log call is `logger`/`_logger`/`log`/`_log` (any case of the first letter) with a level method. The first argument, after an optional
    // level or exception, is the message: it is "string-built" when it is an interpolated string with a hole, a literal followed by `+`,
    // a name followed by `+ "..."`, or string.Format. Message templates (`"x {Id}", id`) never match, so a correct call is never flagged.
    let private dotnetReceiver = """\b(?:_?[Ll]ogger|_?[Ll]og)\s*\.\s*(?:Log(?:Trace|Debug|Information|Warning|Error|Critical)?|Trace|Debug|Info|Information|Warn|Warning|Error|Fatal|Verbose)\s*(?:\(\s*|\s+)(?:(?:LogLevel\.\w+|\w*(?:[eE]x|[eE]xception)\w*|e)\s*,\s*)?"""
    let private dotnetBuilt = """(?:(?:\$@?|@\$)"[^"]*\{|"(?:[^"\\]|\\.)*"\s*\+|[A-Za-z_][\w.]*\s*\+\s*"|[Ss]tring\.Format\s*\()"""
    let private csharp = Regex(dotnetReceiver + dotnetBuilt, opts)
    let private fsharp = Regex(dotnetReceiver + """(?:sprintf\b|""" + dotnetBuilt.Substring 3, opts)

    // console / logger / log with a level method; a template literal with `${`, a quoted literal followed by `+`, or a name followed by `+ "..."`.
    let private ts =
        Regex("""\b(?:console|_?logger|_?log)\s*\.\s*(?:log|debug|info|warn|error|trace|fatal)\s*\(\s*(?:`[^`\n]*\$\{|"(?:[^"\\]|\\.)*"\s*\+|'(?:[^'\\]|\\.)*'\s*\+|[A-Za-z_$][\w.$]*\s*\+\s*["'`])""", opts)

    let private tsExtensions = set [ ".ts"; ".tsx"; ".mts"; ".cts"; ".js"; ".jsx"; ".mjs"; ".cjs" ]

    let private patternFor (file: string) : Regex option =
        match Path.GetExtension(file).ToLowerInvariant() with
        | ".cs" -> Some csharp
        | ".fs" | ".fsx" -> Some fsharp
        | e when tsExtensions.Contains e -> Some ts
        | _ -> None

    let private isComment (trimmed: string) = trimmed.StartsWith "//" || trimmed.StartsWith "/*" || trimmed.StartsWith "*"

    /// The lines of `text` (file name picks the language) that break the rule: (1-based line, trimmed text). Comments and other languages find nothing.
    let scan (rule: InvariantRule) (file: string) (text: string) : (int * string) list =
        match rule, patternFor file with
        | StructuredLogging, Some re ->
            text.Split('\n')
            |> Array.mapi (fun i l -> i + 1, l.Trim())
            |> Array.filter (fun (_, l) -> l <> "" && not (isComment l) && re.IsMatch l)
            |> Array.map (fun (n, l) -> n, Regex.Replace(l, @"\s+", " "))
            |> List.ofArray
        | StructuredLogging, None -> []

    /// Does the invariant cover this file? Empty scope covers all code; otherwise the file must belong to one of the named elements.
    let applies (h: Handover) (repo: string option) (inv: ModelInvariant) (file: string) : bool =
        inv.Scope.IsEmpty
        || (match AllowedEdges.owner h.Elements repo file with
            | Some e -> List.contains e.Id inv.Scope
            | None -> false)

    /// Every finding of the handover's invariants over the given (path, text) files, in invariant then file then line order.
    let findings (h: Handover) (repo: string option) (files: (string * string) list) : InvariantFinding list =
        [ for inv in h.Invariants do
            for file, text in files do
                if applies h repo inv file then
                    for line, t in scan inv.Rule file text do
                        yield { Invariant = inv; File = file; Line = line; Text = t } ]

    // A finding is the same one when the invariant, file and line text agree: line numbers move as the file is edited.
    let private key (f: InvariantFinding) = f.Invariant.Id, f.File, f.Text

    /// The ratchet: findings beyond what the baseline already had (counted per invariant, file and line text) are the task's.
    let newSince (baseline: InvariantFinding list) (current: InvariantFinding list) : InvariantFinding list =
        let allowed = baseline |> List.countBy key |> Map.ofList
        current
        |> List.fold
            (fun (seen: Map<_, int>, acc) f ->
                let k = key f
                let n = seen |> Map.tryFind k |> Option.defaultValue 0
                let ok = allowed |> Map.tryFind k |> Option.defaultValue 0
                Map.add k (n + 1) seen, (if n < ok then acc else f :: acc))
            (Map.empty, [])
        |> snd
        |> List.rev

    /// Debt: findings the baseline already had and the code still has.
    let debt (baseline: InvariantFinding list) (current: InvariantFinding list) : InvariantFinding list =
        let fresh = newSince baseline current
        current |> List.filter (fun f -> not (List.exists (fun n -> obj.ReferenceEquals(n, f)) fresh))

    let hard (fs: InvariantFinding list) = fs |> List.filter (fun f -> f.Invariant.Severity = Hard)
    let soft (fs: InvariantFinding list) = fs |> List.filter (fun f -> f.Invariant.Severity = Soft)

    let severityName = function Hard -> "hard" | Soft -> "soft"

    /// The IC1 template for one finding: where, why, fix and the model reference it came from.
    let explain (f: InvariantFinding) : string =
        let i = f.Invariant
        let scope = if i.Scope.IsEmpty then "all code" else "elements " + (i.Scope |> List.map (fun e -> e.Value) |> String.concat ", ")
        String.concat "\n"
            [ $"[INV {i.Id}] {f.File}:{f.Line} ({severityName i.Severity}) {f.Text}"
              $"Why: {i.Why}"
              $"Fix: {i.Fix}"
              $"Model: invariants.json {i.Id}; rule {ruleName i.Rule}; scope {scope}" ]
