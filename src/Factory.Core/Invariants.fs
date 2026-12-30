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
    let private dotnetReceiver = """\b(?:_?[Ll]ogger|_?[Ll]og)\s*\.\s*(?:Log(?:Trace|Debug|Information|Warning|Error|Critical)?|Trace|Debug|Info|Information|Warn|Warning|Error|Fatal|Verbose)\s*(?:\(\s*|\s+)(?:LogLevel\.\w+\s*,\s*)?(?:(?:\d+|(?:new\s+)?EventId\s*\([^()]*\)|\w*EventId\w*)\s*,\s*)?(?:(?:\w*[Ee]xception|\w*Ex|ex|exc|e)\s*,\s*)?"""
    let private dotnetBuilt = """(?:(?:\$@?|@\$)"(?:[^"{]|\{\{)*\{(?!\{)|@?"(?:[^"\\]|\\.)*"\s*\+|(?:\$@?|@\$)"(?:[^"]|"")*"\s*\+|[A-Za-z_][\w.]*\s*\+\s*"|[Ss]tring\.Format\s*\()"""
    let private csharp = Regex(dotnetReceiver + dotnetBuilt, opts)
    let private fsharp = Regex(dotnetReceiver + """(?:sprintf\b|""" + dotnetBuilt.Substring 3, opts)

    // console / logger / log with a level method; a template literal with `${`, a quoted literal followed by `+`, or a name followed by `+ "..."`.
    let private ts =
        Regex("""\b(?:console|_?logger|_?log)\s*\.\s*(?:log|debug|info|warn|error|trace|fatal)\s*\(\s*(?:`(?:[^`\\\n]|\\.)*\$\{|"(?:[^"\\]|\\.)*"\s*\+|'(?:[^'\\]|\\.)*'\s*\+|`(?:[^`\\\n]|\\.)*`\s*\+|[A-Za-z_$][\w.$]*\s*\+\s*["'`])""", opts)

    let private tsExtensions = set [ ".ts"; ".tsx"; ".mts"; ".cts"; ".js"; ".jsx"; ".mjs"; ".cjs" ]

    let private patternFor (file: string) : Regex option =
        match Path.GetExtension(file).ToLowerInvariant() with
        | ".cs" -> Some csharp
        | ".fs" | ".fsx" -> Some fsharp
        | e when tsExtensions.Contains e -> Some ts
        | _ -> None

    /// Is there a rule for this file's language?
    let supports (file: string) = (patternFor file).IsSome

    // Does a `/` at `i` start a regex literal (not a division)? Yes after an operator or opening punctuation, at the start of the line, or after return/typeof.
    let private regexMayStart (line: string) (i: int) : bool =
        let mutable j = i - 1
        while j >= 0 && line.[j] = ' ' do j <- j - 1
        if j < 0 then true
        // `count! / d`: a `!` straight after a name or a closing bracket is TypeScript's non-null assertion, so the `/` is a division.
        elif line.[j] = '!' && j > 0 && (System.Char.IsLetterOrDigit line.[j - 1] || "_)]".IndexOf line.[j - 1] >= 0) then false
        elif "(,=:[!&|?{};".IndexOf line.[j] >= 0 then true
        else
            let mutable k = j
            while k >= 0 && System.Char.IsLetter line.[k] do k <- k - 1
            let word = line.Substring(k + 1, j - k)
            word = "return" || word = "typeof"

    /// What a line leaves open for the next: inside a block comment (`/* */`, F# `(* *)`), or inside a string that may span lines
    /// (C# verbatim, a JS template literal, an F# string): (in comment, quote, verbatim, interpolated).
    type private Carry = bool * char * bool * bool

    /// A simple lexer: the line without its trailing `//` comment (block comments, on one line or opened on an earlier one, blanked), and for each
    /// character whether it sits inside a string literal. A call named inside a string or a comment is not a call. Takes what the previous
    /// line left open and returns what this one leaves open.
    let private lex (ext: string) ((inComment0, quote0, verbatim0, interp0): Carry) (line: string) : string * bool[] * Carry =
        let fs = ext = ".fs" || ext = ".fsx"
        let ts = tsExtensions.Contains ext
        let buf = line.ToCharArray()
        let inStr = Array.zeroCreate<bool> line.Length
        let mutable quote = quote0
        let mutable verbatim = verbatim0
        let mutable interp = interp0
        let mutable inComment = inComment0
        let closer = if fs then "*)" else "*/"
        // an interpolation hole suspends the string around it: (quote, verbatim, interp, brace depth of the code before the hole)
        let mutable holes: (char * bool * bool * int) list = []
        let mutable depth = 0
        let mutable cut = line.Length
        let mutable i = 0
        while i < cut do
            let c = line.[i]
            let next = if i + 1 < line.Length then line.[i + 1] else '\000'
            if inComment then
                match line.IndexOf(closer, i, System.StringComparison.Ordinal) with
                | -1 ->
                    for k in i .. line.Length - 1 do buf.[k] <- ' '
                    cut <- i
                | j ->
                    for k in i .. j + 1 do buf.[k] <- ' '
                    inComment <- false
                    i <- j + 2
            elif quote <> '\000' then
                inStr.[i] <- true
                if c = '\\' && not verbatim && i + 1 < line.Length then
                    inStr.[i + 1] <- true
                    i <- i + 2
                elif c = quote && verbatim && next = quote then
                    inStr.[i + 1] <- true
                    i <- i + 2
                elif interp && c = '{' && quote = '"' && next = '{' then
                    inStr.[i + 1] <- true
                    i <- i + 2
                elif interp && ((quote = '"' && c = '{') || (quote = '`' && c = '$' && next = '{')) then
                    holes <- (quote, verbatim, interp, depth) :: holes
                    quote <- '\000'
                    depth <- 0
                    i <- (if c = '$' then i + 2 else i + 1)
                else
                    if c = quote then quote <- '\000'
                    i <- i + 1
            elif c = '/' && next = '/' then cut <- i
            elif not fs && c = '/' && next = '*' then
                match line.IndexOf("*/", i + 2, System.StringComparison.Ordinal) with
                | -1 ->
                    inComment <- true
                    for k in i .. line.Length - 1 do buf.[k] <- ' '
                    cut <- i
                | j ->
                    for k in i .. j + 1 do buf.[k] <- ' '
                    i <- j + 2
            elif ts && c = '/' && regexMayStart line i then
                // a regex literal: its quotes are not strings. Skip to the closing unescaped `/`, outside a [...] class.
                let mutable j = i + 1
                let mutable inClass = false
                while j < line.Length && (inClass || line.[j] <> '/') do
                    if line.[j] = '\\' then j <- j + 1
                    elif line.[j] = '[' then inClass <- true
                    elif line.[j] = ']' then inClass <- false
                    j <- j + 1
                if j < line.Length then
                    for k in i .. j do inStr.[k] <- true
                    i <- j + 1
                else i <- i + 1
            elif not holes.IsEmpty && c = '{' then
                depth <- depth + 1
                i <- i + 1
            elif not holes.IsEmpty && c = '}' then
                if depth = 0 then
                    let (q, v, ip, d) = holes.Head
                    holes <- holes.Tail
                    quote <- q
                    verbatim <- v
                    interp <- ip
                    depth <- d
                    inStr.[i] <- true
                else depth <- depth - 1
                i <- i + 1
            elif fs && c = '(' && next = '*' && not (i + 2 < line.Length && line.[i + 2] = ')') then
                match line.IndexOf("*)", i + 2, System.StringComparison.Ordinal) with
                | -1 ->
                    inComment <- true
                    for k in i .. line.Length - 1 do buf.[k] <- ' '
                    cut <- i
                | j ->
                    for k in i .. j + 1 do buf.[k] <- ' '
                    i <- j + 2
            elif c = '"' || (c = '\'' && not fs) || (c = '`' && ts) then
                quote <- c
                verbatim <- c = '"' && not ts && i > 0 && (line.[i - 1] = '@' || (line.[i - 1] = '$' && i > 1 && line.[i - 2] = '@'))
                interp <- (c = '`' && ts) || (c = '"' && not ts && i > 0 && (line.[i - 1] = '$' || (line.[i - 1] = '@' && i > 1 && line.[i - 2] = '$')))
                inStr.[i] <- true
                i <- i + 1
            elif fs && c = '\'' && i + 2 < line.Length && line.[i + 2] = '\'' then i <- i + 3 // a char literal such as '"'
            else i <- i + 1
        // a string left open by the line's end carries over only when its language lets it span lines, and not from inside an interpolation hole
        let spans = holes.IsEmpty && quote <> '\000' && (verbatim || quote = '`' || (fs && quote = '"'))
        System.String(buf, 0, cut).TrimEnd(), inStr, (inComment, (if spans then quote else '\000'), spans && verbatim, spans && interp)

    /// The lines of `text` (file name picks the language) that break the rule: (1-based line, trimmed text). Comments and other languages find nothing.
    let scan (rule: InvariantRule) (file: string) (text: string) : (int * string) list =
        match rule, patternFor file with
        | StructuredLogging, Some re ->
            let ext = Path.GetExtension(file).ToLowerInvariant()
            let mutable carry: Carry = (false, '\000', false, false)
            [ for n, l in text.Split('\n') |> Array.mapi (fun i l -> i + 1, l.Trim()) do
                let code, inStr, next = lex ext carry l
                carry <- next
                if l <> "" && re.Matches(code) |> Seq.exists (fun m -> m.Index < inStr.Length && not inStr.[m.Index]) then yield n, Regex.Replace(code, @"\s+", " ") ]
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
