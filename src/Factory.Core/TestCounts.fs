namespace Factory.Core

/// What a test run did, counted by test. A skipped test (Playwright `test.fixme`, `test.skip`) ran nothing: it is never a pass.
type TestCounts = { Passed: int; Failed: int; Skipped: int }

[<RequireQualifiedAccess>]
module TestCounts =
    let empty = { Passed = 0; Failed = 0; Skipped = 0 }

    let add a b = { Passed = a.Passed + b.Passed; Failed = a.Failed + b.Failed; Skipped = a.Skipped + b.Skipped }

    /// A run that skipped tests and passed none: whatever its exit code, it proved nothing.
    let provedNothing c = c.Passed = 0 && c.Failed = 0 && c.Skipped > 0

    /// The ledger outcome of an acceptance run: `failed` on a non-zero exit, `unproven` (not a block, not a pass) when every test was skipped,
    /// `passed` otherwise. No counts (no readable report) leaves the exit code to decide, as before.
    let acceptanceOutcome (exitCode: int) (counts: TestCounts option) : string =
        if exitCode <> 0 then "failed"
        else
            match counts with
            | Some c when provedNothing c -> "unproven"
            | _ -> "passed"

/// The outcome recorded for a p2p row. A row whose only results are `unproven` (each red command could not be told from a regression)
/// proved nothing: it is `unproven`, not `passed`. It still never blocks. Any command that passed, or a per-test result that passed, keeps `passed`.
[<RequireQualifiedAccess>]
module P2pOutcome =
    let decide (timedOut: bool) (greenCommands: int) (greenFailed: bool) (perTest: string list) : string =
        if timedOut then "timed_out"
        elif greenFailed || List.contains "failed" perTest then "failed"
        elif greenCommands = 0 && not perTest.IsEmpty && perTest |> List.forall (fun o -> o = "unproven") then "unproven"
        else "passed"
