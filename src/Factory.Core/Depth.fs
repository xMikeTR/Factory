namespace Factory.Core

/// A function whose whole body forwards its own parameters to one call and adds nothing.
type PassThrough = { Name: string; Line: int }

/// One file as an adapter measured it, in a neutral format (the same for every language).
/// `Surface` = public/exported members (all of them), `ContractSurface` = those of them that sit in an interface or a record (a contract or
/// a data shape: no hidden implementation, so never shallow on the ratio alone), `ContractBodyLines` = the body lines that only an interface or
/// a record declaration holds (left out of the ratio's numerator, so both sides of it cover the same, non-contract code), `BodyLines` = non-blank, non-comment lines, `Functions` = functions with a body.
type DepthMetrics =
    { File: string
      Surface: int
      ContractSurface: int
      BodyLines: int
      ContractBodyLines: int
      Functions: int
      PassThroughs: PassThrough list }

/// `Ratio`: a file with at least `MinSurface` public members is shallow when body lines per public member fall below it.
type DepthThresholds = { Ratio: float; MinSurface: int }

type DepthReason =
    /// The file has this many pass-through functions.
    | HasPassThroughs of int
    /// body / surface, under the ratio, with enough surface.
    | LowRatio of float
    /// This share (0..1) of the file's functions are pass-throughs.
    | WrapperFile of float

/// A flagged file. `Baseline` is the file on the integration branch (None when new).
type DepthFinding =
    { Metrics: DepthMetrics
      Reasons: DepthReason list
      Baseline: DepthMetrics option }

/// `New`: what the task made worse (or introduced). `Debt`: flagged on the integration branch already and no worse.
type DepthReport = { New: DepthFinding list; Debt: DepthFinding list }

/// The depth report (shallow modules, classitis). Heuristic and report-only: nothing here blocks.
[<RequireQualifiedAccess>]
module Depth =

    let defaults = { Ratio = 8.0; MinSurface = 5 }

    let private wrapperShare = 0.6

    /// The members the ratio judges: interface and record members are contracts and data shapes, left out.
    let private judged (m: DepthMetrics) = m.Surface - m.ContractSurface

    let private ratio (m: DepthMetrics) = float (m.BodyLines - m.ContractBodyLines) / float (judged m)

    /// Why a file is flagged; empty when it is fine.
    let reasons (t: DepthThresholds) (m: DepthMetrics) : DepthReason list =
        let shallow = judged m >= t.MinSurface && judged m > 0 && ratio m < t.Ratio
        [ // one pass-through alone is normal (an overload, an adapter); it counts when the file is also shallow, or when there are two or more
          if m.PassThroughs.Length >= 2 || (m.PassThroughs.Length = 1 && shallow) then yield HasPassThroughs m.PassThroughs.Length
          if shallow then yield LowRatio(ratio m)
          if m.Functions > 0 && float m.PassThroughs.Length / float m.Functions >= wrapperShare then
              yield WrapperFile(float m.PassThroughs.Length / float m.Functions) ]

    /// Is this reason worse than the same kind of reason at the baseline (or absent there)?
    let private worse (before: DepthReason list) (r: DepthReason) =
        match r with
        | HasPassThroughs n -> before |> List.forall (function HasPassThroughs b -> n > b | _ -> true)
        | LowRatio v -> before |> List.forall (function LowRatio b -> v < b | _ -> true)
        | WrapperFile v -> before |> List.forall (function WrapperFile b -> v > b | _ -> true)

    /// The ratchet over the files a task changed. A flagged file is new when a reason is absent at the baseline or has
    /// got worse; a flagged file that is no worse than it was is debt. Unflagged files are not listed.
    let check (t: DepthThresholds) (files: (DepthMetrics * DepthMetrics option) list) : DepthReport =
        let found =
            [ for m, b in files do
                  match reasons t m with
                  | [] -> ()
                  | rs ->
                      let before = b |> Option.map (reasons t) |> Option.defaultValue []
                      yield { Metrics = m; Reasons = rs; Baseline = b }, rs |> List.exists (worse before) ]
        { New = found |> List.filter snd |> List.map fst
          Debt = found |> List.filter (snd >> not) |> List.map fst }

    let private reasonText (r: DepthReason) =
        match r with
        | HasPassThroughs n -> $"{n} pass-through function(s)"
        | LowRatio v -> sprintf "shallow: %.1f body lines per public member" v
        | WrapperFile v -> sprintf "wrapper file: %d%% of functions only forward their arguments" (int (v * 100.0))

    /// One line for the PR: the file, why, and each pass-through it can point at.
    let message (f: DepthFinding) : string =
        let passes =
            match f.Metrics.PassThroughs with
            | [] -> ""
            | ps -> " [" + String.concat ", " (ps |> List.map (fun p -> $"{p.Name}:{p.Line}")) + "]"
        let why = f.Reasons |> List.map reasonText |> String.concat "; "
        $"- {f.Metrics.File}: {why}{passes}"
