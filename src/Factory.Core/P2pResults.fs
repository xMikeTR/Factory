namespace Factory.Core

open System
open System.Text.RegularExpressions

/// Stop at the first failing test inside a check whose only question is "does it fail" (the red run and the stash check).
/// Only for commands whose runner is recognised, and only when the command says nothing about it already; any other command comes back unchanged.
[<RequireQualifiedAccess>]
module FailFast =

    let private word (name: string) = Regex($@"(?<![\w@/.-]){name}(?![\w-])")
    let private vitest = word "vitest"
    let private playwright = word "playwright"
    let private vitestCall = Regex(@"(?<![\w@/.-])vitest(\s+(?:run|related))?(?=\s|$)")
    let private vitestOther = Regex(@"(?<![\w@/.-])vitest\s+(bench|list|init|typecheck|watch|dev)\b")
    let private playwrightCall = Regex(@"(?<![\w@/.-])playwright\s+test(?=\s|$)")

    /// The command with the runner's stop-after-one flag, or None when the runner is not one of ours or the command already chose.
    let apply (command: string) : string option =
        let one (r: Regex) = r.Matches(command).Count = 1
        if vitest.IsMatch command && not (playwright.IsMatch command) then
            if one vitest && not (vitestOther.IsMatch command) && not (command.Contains "--bail") && not (Regex.IsMatch(command, @"\s--watch\b"))
            then Some(vitestCall.Replace(command, "$0 --bail=1", 1))
            else None
        elif playwright.IsMatch command && not (vitest.IsMatch command) then
            if one playwright && one playwrightCall && not (command.Contains "--max-failures") && not (Regex.IsMatch(command, @"\s-x(\s|$)"))
            then Some(playwrightCall.Replace(command, "$0 --max-failures=1", 1))
            else None
        else None

/// What a vitest run says per test, so the p2p check can tell a test that was already red from one this task broke.
[<RequireQualifiedAccess>]
module P2pResults =

    /// Printed between the run and its JSON report.
    let marker = "@@FACTORY-P2P-RESULTS@@"

    type Reading =
        { /// Tests (and suites that did not load) that failed, as `file :: full name`, files relative to the checkout.
          Failed: Set<string>
          Messages: Map<string, string>
          Total: int }

    let private plainVitest = Regex(@"^(cd\s+\S+\s+&&\s+)?(npx\s+)?vitest(\s+(run|related))?(\s|$)[^|;&]*$")

    /// The command made to write vitest's JSON report to a temp file and print it after `marker`, keeping the command's own exit code.
    /// None for a command that is not a plain `vitest run` / `related` call (other runners, pipes, its own reporter): those keep exit-code-only judging.
    let wrap (command: string) : string option =
        let c = command.Trim()
        if plainVitest.IsMatch c && not (c.Contains "--reporter") && not (c.Contains "--outputFile") && not (c.Contains "--bail")
        then Some("f=$(mktemp); " + c + " --reporter=json --outputFile=\"$f\"; s=$?; echo; echo '" + marker + "'; cat \"$f\" 2>/dev/null; rm -f \"$f\"; exit $s")
        else None

    /// The directory a wrapped command runs vitest in, joined onto `checkout`: the `cd 'dir' &&` prefix, or the checkout itself.
    let rootOf (checkout: string) (command: string) : string =
        let m = Regex.Match(command.Trim(), @"^cd\s+'?([^'\s]+)'?\s+&&")
        if m.Success then checkout.TrimEnd('/') + "/" + m.Groups[1].Value else checkout

    /// The tests a wrapped run names as failed. Error when it printed no readable report (the runner did not start, a timeout, another reporter).
    let parse (root: string) (output: string) : Result<Reading, string> =
        let at = output.LastIndexOf marker
        if at < 0 then Error "the run printed no per-test report"
        else
            let text = output.Substring(at + marker.Length)
            let start = text.IndexOf '{'
            if start < 0 then Error "the run printed no per-test report"
            else
                try
                    use doc = System.Text.Json.JsonDocument.Parse(text.Substring start)
                    let r = doc.RootElement
                    let prefix = root.Replace('\\', '/').TrimEnd '/' + "/"
                    let rel (p: string) =
                        let p = p.Replace('\\', '/')
                        if p.StartsWith(prefix, StringComparison.Ordinal) then p.Substring prefix.Length else p
                    let str (e: System.Text.Json.JsonElement) (name: string) =
                        match e.TryGetProperty name with
                        | true, v when v.ValueKind = System.Text.Json.JsonValueKind.String -> v.GetString()
                        | _ -> ""
                    let failed = ResizeArray<string * string>()
                    let mutable total = 0
                    for file in r.GetProperty("testResults").EnumerateArray() do
                        let name = rel (str file "name")
                        let tests = file.GetProperty("assertionResults").EnumerateArray() |> List.ofSeq
                        total <- total + tests.Length
                        let bad = tests |> List.filter (fun t -> str t "status" = "failed")
                        for t in bad do
                            let message =
                                match t.TryGetProperty "failureMessages" with
                                | true, m when m.ValueKind = System.Text.Json.JsonValueKind.Array ->
                                    m.EnumerateArray() |> Seq.map (fun x -> x.GetString()) |> Seq.tryHead |> Option.defaultValue ""
                                | _ -> ""
                            let title = str t "fullName"
                            failed.Add(name + " :: " + title, message.Split('\n')[0])
                        if bad.IsEmpty && str file "status" = "failed" then failed.Add(name + " :: (suite did not run)", str file "message")
                    Ok { Failed = failed |> Seq.map fst |> Set.ofSeq; Messages = failed |> Seq.map (fun (k, m) -> k, m) |> Seq.distinctBy fst |> Map.ofSeq; Total = total }
                with e -> Error("the per-test report could not be read: " + e.Message)

    /// The failures of this run that were not already failing on the baseline: the ones this task is answerable for.
    let regressions (baselineFailed: Set<string>) (now: Reading) : string list =
        now.Failed |> Set.filter (fun k -> not (baselineFailed.Contains k)) |> Set.toList

    /// The tests red on the baseline that are still red now: ignored, and listed in the ledger.
    let alreadyRed (baselineFailed: Set<string>) (now: Reading) : string list =
        now.Failed |> Set.filter baselineFailed.Contains |> Set.toList
