namespace Factory.Core

/// A rule finding that existed before the task, for the touched-files-leave-clean rule. `Rule` is the id printed to the agent
/// (`EDGE from->to`), `File` where it sits, `Hard` whether it blocks. `Item` carries whatever the caller needs back.
/// The model-invariant findings of IC3 (hard or soft severity) feed in the same way: one finding each, `Hard` from the severity.
type DebtFinding<'a> = { Rule: string; File: string; Hard: bool; ByFolder: bool; Item: 'a }

/// IC7, "touched files leave clean". The ratchet excuses debt: a violation the baseline already had does not fail the task.
/// That keeps debt level but not falling, and agents copy the code they read. So for HARD rules only, debt in a file the task
/// changed is no longer excused: the task's verify needs every file it touched at zero. Debt in files the task leaves alone
/// stays excused, and soft (advisory) findings stay advisory everywhere.
[<RequireQualifiedAccess>]
module TouchedClean =

    /// The most existing findings per file a task can be asked to clear. Over this the item is split into a cleanup change first:
    /// a task that must rewrite a heavily indebted file as well as do its own work is the one that quietly skips the debt.
    [<Literal>]
    let MaxDebtPerFile = 5

    let private isProject (file: string) =
        file.EndsWith(".csproj", System.StringComparison.OrdinalIgnoreCase) || file.EndsWith(".fsproj", System.StringComparison.OrdinalIgnoreCase)

    /// A file counts as touched when the task changed it. With `byFolder` (a finding that only knows its project, such as an edge
    /// read from assemblies) a project file also counts when the task changed any file under its folder. Findings that know their
    /// exact file (a ProjectReference sits in a named .csproj, an import in a named source file) match exactly.
    let isTouched (touched: Set<string>) (byFolder: bool) (file: string) =
        touched.Contains file
        || (byFolder
            && isProject file
            && (let slash = file.LastIndexOf '/'
                let dir = if slash < 0 then "" else file.Substring(0, slash + 1)
                touched |> Set.exists (fun t -> t.StartsWith(dir, System.StringComparison.Ordinal))))

    /// The findings that now block: hard ones in a file the task touched. The one place the rule lives, so a later source of
    /// findings (IC3 model invariants) only has to map its findings to `DebtFinding`.
    let blocking (touched: Set<string>) (findings: DebtFinding<'a> list) : DebtFinding<'a> list =
        findings |> List.filter (fun f -> f.Hard && isTouched touched f.ByFolder f.File)

    /// An existing edge violation as a finding. Every edge violation is hard: AllowedEdges has no advisory kind. Only an assembly-use
    /// edge is matched by folder (it knows its project, not its file).
    let ofEdge (v: AllowViolation) : DebtFinding<AllowViolation> =
        { Rule = $"EDGE {v.FromElement.Value}->{v.ToElement.Value}"; File = v.Edge.Source; Hard = true; ByFolder = v.Kind.IsAssemblyUse; Item = v }

    /// An existing model-invariant finding as a finding: hard when the invariant's severity is hard (soft stays advisory), always matched by its exact file.
    let ofInvariant (f: InvariantFinding) : DebtFinding<InvariantFinding> =
        { Rule = $"INV {f.Invariant.Id}"; File = f.File; Hard = f.Invariant.Severity.IsHard; ByFolder = false; Item = f }

    /// The existing (baselined) edge violations the task must now clear: debt in files it touched.
    let blockingEdges (touched: Set<string>) (debt: AllowViolation list) : AllowViolation list =
        debt |> List.map ofEdge |> blocking touched |> List.map (fun f -> f.Item)

    /// (file, rule, count) for each rule broken in each file, sorted by file then rule.
    let perFile (findings: DebtFinding<'a> list) : (string * string * int) list =
        findings
        |> List.groupBy (fun f -> f.File, f.Rule)
        |> List.map (fun ((file, rule), fs) -> file, rule, List.length fs)
        |> List.sortBy (fun (file, rule, _) -> file, rule)

    /// Files with more existing findings than a task can clear (more than `MaxDebtPerFile`), with their counts.
    let tooBig (findings: DebtFinding<'a> list) : (string * int) list =
        findings
        |> List.countBy (fun f -> f.File)
        |> List.filter (fun (_, n) -> n > MaxDebtPerFile)
        |> List.sortBy fst

    /// What the brief says up front for one rule in one file the task is planned to touch.
    let briefLine (file: string, rule: string, count: int) =
        let noun, pronoun = if count = 1 then "violation", "it" else "violations", "them"
        $"file {file} has {count} existing {noun} of {rule}; this task must clear {pronoun}"

    /// The same line in report mode: nothing is blocked there, so the debt is advice, never a requirement.
    let advisoryLine (file: string, rule: string, count: int) =
        let noun = if count = 1 then "violation" else "violations"
        $"advisory: file {file} has {count} existing {noun} of {rule} (not required in report mode)"

    /// The stop for a file with too much debt for the task: a cleanup change goes first.
    let splitText (files: (string * int) list) =
        let list = files |> List.map (fun (f, n) -> $"{f} ({n})") |> String.concat ", "
        $"Existing hard-rule debt is too large to clear inside this task (more than {MaxDebtPerFile} findings in a file it is planned to touch): {list}. "
        + "Touched files must leave clean, and the agent cannot skip debt silently, so split a cleanup change out first (it clears that debt and nothing else), then run this item on the cleaned files."

    /// The failure text for a blocked finding: says plainly that it is existing debt in a touched file, then the IC1 template.
    let explain (file: string) (template: string) =
        $"Existing debt in a touched file: this task changed {file}, and the file already broke this rule before the task began. "
        + "Debt is excused in files a task leaves alone, not in files it changes: clear it so the file leaves clean.\n" + template
