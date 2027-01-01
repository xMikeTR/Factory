namespace Factory.Core

/// A source file frozen over the size limit: its line count in the baseline.
type SelfSize = { FilePath: string; LineCount: int }

/// One function as the self-ratchet sees it. `Key` is file + type + member name (never a line number).
/// `CrapValue` is None when no coverage data reached the function.
type SelfFn = { FnFile: string; FnName: string; FnKey: string; Cc: int; CrapValue: float option }

/// What is committed: the frozen files (over the limit) and every function that could be over the CRAP limit.
type SelfBaseline = { FrozenFiles: SelfSize list; Functions: SelfFn list }

/// One failure, written for a person: names the file, the rule and the numbers.
type SelfViolation = { Where: string; Rule: string; Text: string }

/// Factory's own ratchet on its own source: a file-size rule and a per-function CRAP rule, judged on growth only.
/// Pure: the command measures (Roslyn, the F# parser, Cobertura) and reads and writes the baseline.
[<RequireQualifiedAccess>]
module SelfRatchet =

    let crapLimit = 30.0

    let private round2 (x: float) = System.Math.Round(x, 2)

    /// For messages only: 2 decimals, or full round-trip precision when 2 would make a real rise look like no change.
    /// Stored values are exact.
    let private show (x: float) (other: float) =
        if round2 x = round2 other && x <> other then x.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
        else string (round2 x)

    /// CRAP with no coverage at all: the worst a function of this complexity can score.
    let private crapAtZero (cc: int) = float cc * float cc + float cc

    /// A function with a complexity below this can never pass the limit, even uncovered: it is not tracked.
    let private atRisk (f: SelfFn) = crapAtZero f.Cc > crapLimit

    /// Floating-point error only: an exact 30 computes as 30.000000000000004 and must pass.
    let private eps = 1e-9

    /// Keys functions by file, qualified name and their order among same-named ones (overloads): a function that moves
    /// down its file keeps its key. CRAP stays unrounded here, and in the baseline, so it is judged exactly.
    /// Known limit: the `#n` suffix on overloads is source order, so adding or removing an overload shifts the keys of the
    /// ones after it (they are then judged against a neighbour's baseline, or as new).
    let functions (ms: FunctionMetrics list) : SelfFn list =
        ms
        |> List.sortBy (fun m -> m.Line)
        |> List.groupBy (fun m -> m.File, m.Name)
        |> List.collect (fun ((file, name), group) ->
            group
            |> List.mapi (fun i m ->
                { FnFile = file
                  FnName = name
                  FnKey = if i = 0 then $"{file}::{name}" else $"{file}::{name}#{i}"
                  Cc = m.Cyclomatic
                  CrapValue = m.Coverage |> Option.map (fun _ -> Quality.crap m) }))
        |> List.filter atRisk

    /// What the baseline says the function scored: its CRAP, or the worst case when the baseline had no coverage for it.
    let private baselineValue (b: SelfFn) = defaultArg b.CrapValue (crapAtZero b.Cc)

    /// The files over the limit, for the size rule (paths already filtered to hand-written source by the caller).
    let private sizeViolations (baseline: SelfBaseline) (sizes: SelfSize list) =
        let frozen = baseline.FrozenFiles |> List.map (fun s -> s.FilePath, s.LineCount) |> Map.ofList
        let limit = FileSize.defaultLimit
        [ for s in sizes do
            let files = [ { Path = s.FilePath; Lines = s.LineCount; Base = Map.tryFind s.FilePath frozen } ]
            for v in FileSize.check limit files do
                let text =
                    match v.File.Base with
                    | Some b when b > limit -> $"{s.FilePath}: {s.LineCount} lines > baseline {b} (size ratchet)"
                    | Some b -> $"{s.FilePath}: {s.LineCount} lines > limit {limit}, crossed it from {b} (size ratchet)"
                    | None -> $"{s.FilePath}: {s.LineCount} lines > limit {limit}, a new file or one not in the baseline (size ratchet)"
                yield { Where = s.FilePath; Rule = "size"; Text = text } ]

    /// The value a function is judged at. An existing function with no coverage data is judged at its complexity: CRAP is
    /// never below it (100% covered), so that is a lower bound on what it scores now.
    let private judged (before: Map<string, SelfFn>) (f: SelfFn) : (float * SelfFn option) =
        match Map.tryFind f.FnKey before, f.CrapValue with
        | None, Some c -> c, None
        | None, None -> crapAtZero f.Cc, None // new and uncovered: judged as 0% covered
        | Some b, Some c -> c, Some b
        | Some b, None -> float f.Cc, Some b

    let private functionViolations (baseline: SelfBaseline) (current: SelfFn list) =
        let before = baseline.Functions |> List.map (fun f -> f.FnKey, f) |> Map.ofList
        let cov (f: SelfFn) = match f.CrapValue with Some _ -> "" | None -> ", no coverage data, judged at 0%"
        let each =
            [ for f in current do
                match judged before f with
                | c, None when c > crapLimit + eps ->
                    yield { Where = f.FnFile; Rule = "crap"
                            Text = $"{f.FnFile}: new function {f.FnName} CRAP {show c crapLimit} > limit {crapLimit} (CRAP ratchet; complexity {f.Cc}{cov f})" }
                | c, Some b when c > max crapLimit (baselineValue b) + eps ->
                    let now = if f.CrapValue.IsSome then show c (baselineValue b) else $"at least {c} (no coverage data, complexity as lower bound)"
                    yield { Where = f.FnFile; Rule = "crap"
                            Text = $"{f.FnFile}: {f.FnName} CRAP {now} > baseline {show (baselineValue b) c} (CRAP ratchet; complexity {f.Cc}, was {b.Cc})" }
                | _ -> () ]
        // The count of over-limit functions per file may not rise. An uncovered existing function counts at the larger of its baseline value and its complexity.
        let valueNow (f: SelfFn) =
            match Map.tryFind f.FnKey before, f.CrapValue with
            | Some b, None -> max (baselineValue b) (float f.Cc)
            | _, Some c -> c
            | None, None -> crapAtZero f.Cc
        let over (fs: (SelfFn * float) list) = fs |> List.filter (fun (_, v) -> v > crapLimit + eps) |> List.groupBy (fun (f, _) -> f.FnFile) |> Map.ofList |> Map.map (fun _ l -> l.Length)
        let now = over (current |> List.map (fun f -> f, valueNow f))
        let was = over (baseline.Functions |> List.map (fun f -> f, baselineValue f))
        let counts =
            [ for KeyValue(file, n) in now do
                let w = Map.tryFind file was |> Option.defaultValue 0
                if n > w then
                    yield { Where = file; Rule = "crap-count"
                            Text = $"{file}: {n} functions over CRAP {crapLimit} > baseline {w} (CRAP ratchet)" } ]
        each @ counts

    /// The ratchet. Empty list: nothing grew.
    let check (baseline: SelfBaseline) (sizes: SelfSize list) (current: SelfFn list) : SelfViolation list =
        sizeViolations baseline sizes @ functionViolations baseline current

    /// The baseline after an update, values exact. Without `allowRaise` it only lowers: an existing function keeps
    /// min(now, stored), so float noise or growth under the limit never raises a stored value. A function with no coverage
    /// data keeps its baseline entry (a run without coverage never forgets a debt); with `allowRaise` it is raised to its
    /// complexity when that is higher (an agreed raise is recorded). A frozen file that shrank below the limit drops out.
    let update (allowRaise: bool) (baseline: SelfBaseline) (sizes: SelfSize list) (current: SelfFn list) : SelfBaseline =
        let before = baseline.Functions |> List.map (fun f -> f.FnKey, f) |> Map.ofList
        let fns =
            current
            |> List.map (fun f ->
                match Map.tryFind f.FnKey before, f.CrapValue with
                | Some b, None when allowRaise && float f.Cc > baselineValue b -> { f with CrapValue = Some(float f.Cc) }
                | Some b, None -> b
                | Some b, Some c when not allowRaise && c > baselineValue b -> { f with CrapValue = Some(baselineValue b) }
                | _ -> f)
            |> List.sortBy (fun f -> f.FnKey)
        { FrozenFiles = sizes |> List.filter (fun s -> s.LineCount > FileSize.defaultLimit) |> List.sortBy (fun s -> s.FilePath)
          Functions = fns }
