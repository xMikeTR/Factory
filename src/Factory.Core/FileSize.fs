namespace Factory.Core

/// One source file as the gate saw it: its line count now, and at the baseline (None when it is new there).
type FileSize = { Path: string; Lines: int; Base: int option }

type FileSizeKind =
    /// New file, born over the limit.
    | NewOver
    /// Was at or under the limit at the baseline, is over it now.
    | Crossed
    /// Already over the limit at the baseline, and bigger now.
    | Grew

type FileSizeViolation = { File: FileSize; Kind: FileSizeKind; Limit: int }

/// The file-size ratchet: the same shape as the function ratchet, per file. Pure; the gate measures.
[<RequireQualifiedAccess>]
module FileSize =

    let defaultLimit = 1000

    let private covered =
        [ ".cs"; ".fs"; ".fsi"; ".ts"; ".tsx"; ".mts"; ".cts"; ".js"; ".jsx"; ".mjs"; ".cjs" ]

    let private skippedFolders =
        [ "node_modules"; "vendor"; "third_party"; "dist"; "build"; "bin"; "obj"; ".git"; ".factory"
          "fixtures"; "__fixtures__"; "testdata"; "generated"; "ui-contract" ]

    let private skippedSuffixes = [ ".g.cs"; ".designer.cs"; ".d.ts"; ".min.js"; ".min.mjs"; ".machine.g.ts" ]

    /// Lines of a text: one per newline, plus one for a last line with no newline. Empty text is 0.
    let countLines (text: string) : int =
        if System.String.IsNullOrEmpty text then 0
        else
            let n = text |> Seq.sumBy (fun c -> if c = '\n' then 1 else 0)
            if text.EndsWith '\n' then n else n + 1

    /// The name alone says "not hand-written": a skipped folder (vendor, build output, fixtures) or a skipped suffix (.d.ts, .g.cs).
    let private exemptByName (path: string) : bool =
        let p = path.Replace('\\', '/')
        let lower = p.ToLowerInvariant()
        let segments = p.Split('/') |> Array.toList
        let folders = if segments.IsEmpty then [] else List.take (segments.Length - 1) segments
        (skippedSuffixes |> List.exists lower.EndsWith) || (folders |> List.exists (fun f -> List.contains f skippedFolders))

    /// Code in a language the gate covers, not generated (the codegen manifest paths come in as `generated`).
    let isCovered (generated: string list) (path: string) : bool =
        let p = path.Replace('\\', '/')
        covered |> List.exists (p.ToLowerInvariant().EndsWith)
        && not (generated |> List.exists (fun g -> g.Replace('\\', '/') = p))

    /// Hand-written source or test code the brief should warn about: covered, not generated, and not exempt by name.
    let isMeasured (generated: string list) (path: string) : bool =
        isCovered generated path && not (exemptByName path)

    /// What the gate measures for a file the task changed. `basePath` is where the file was at the baseline (its own
    /// path, or the path it was renamed from), None when it is new. A name is only an exemption for a file that was
    /// already there under an exempt name: a file the task creates, or moves into a folder called `vendor`, `fixtures`
    /// or `generated` (or names `.d.ts`), is measured, so the name is no way round the limit.
    let isMeasuredChange (generated: string list) (path: string) (basePath: string option) : bool =
        isCovered generated path
        && (not (exemptByName path) || (match basePath with Some b -> not (exemptByName b) | None -> true))

    /// Where a sibling of `path` would be written: beside it in its folder, under a stem-glob name (`Foo*.cs`) or a free one.
    let siblingProbes (path: string) : string list =
        let p = path.Replace('\\', '/')
        let i = p.LastIndexOf '/'
        let dir = if i >= 0 then p.Substring(0, i + 1) else ""
        let name = p.Substring(i + 1)
        let dot = name.LastIndexOf '.'
        let stem, ext = if dot > 0 then name.Substring(0, dot), name.Substring dot else name, ""
        [ dir + "split-part" + ext; dir + stem + "Part" + ext ]

    /// The ratchet. At or under the limit is always fine. Over it: a new file or a file that was under
    /// the limit fails; a file already over it may stay the same size or shrink.
    let check (limit: int) (files: FileSize list) : FileSizeViolation list =
        [ for f in files do
            if f.Lines > limit then
                match f.Base with
                | None -> yield { File = f; Kind = NewOver; Limit = limit }
                | Some b when b <= limit -> yield { File = f; Kind = Crossed; Limit = limit }
                | Some b when f.Lines > b -> yield { File = f; Kind = Grew; Limit = limit }
                | Some _ -> () ]

    /// What the agent reads when the gate blocks. `canSplitBeside` is whether a sibling file is inside
    /// the task's write scope (false: ask for a decision instead of writing outside scope).
    let message (canSplitBeside: bool) (v: FileSizeViolation) : string =
        let f = v.File
        let was =
            match f.Base with
            | Some b -> $"it was {b} lines at base"
            | None -> "it is a new file"
        let what =
            match v.Kind with
            | NewOver -> "A new file may not start over the limit."
            | Crossed -> "A file under the limit may not cross it."
            | Grew -> "A file already over the limit may not grow; it may shrink or stay the same."
        let fix =
            "Move a cohesive part (a class, a group of related functions, one component or one test group) into its own file next to this one, and keep the original's public names. Do not squeeze lines together and do not delete tests to get under the limit."
        let scope =
            if canSplitBeside then ""
            else " No path in this task's writes covers a sibling file: call raise_needs_decision to ask for one; do not write outside the task's scope."
        $"- {f.Path}: {f.Lines} lines, limit {v.Limit}, {was}. {what} {fix}{scope}"

    /// Files the agent's scope can reach that are already near or over the limit (at least 90% of it),
    /// biggest first, as brief lines. Empty when none.
    let nearLimit (limit: int) (files: (string * int) list) : string list =
        files
        |> List.filter (fun (_, n) -> n * 10 >= limit * 9)
        |> List.sortByDescending snd
        |> List.truncate 20
        |> List.map (fun (p, n) ->
            if n > limit then $"- {p}: {n} lines, over the limit already; it may not grow, so put new code in a new file"
            else $"- {p}: {n} lines, {limit - n} left before the limit")

    /// The limit, told to the agent before it writes (the stable part of the task brief).
    let briefLine (limit: int) : string =
        $"File size: a source or test file may not be over {limit} lines. A new file may not start over it, a file under it may not cross it, and a file already over it may not grow. When a file would get too big, put the new code (or a cohesive part of the old) in its own file beside it. Never squeeze lines or delete tests to fit. Generated files are exempt."
