namespace Factory.Core

open System
open System.Text.Json
open System.Text.RegularExpressions

/// A scenario test that failed. `Criterion` is the test title, `<scenario id> example <n>`. `Kind` is `body` (a request arrived with a
/// different body), `not_sent` (none arrived), `shows` (a check of what the screen shows failed: see and gone steps) or `could_not_run`
/// (anything else: a locator that never resolved, a render error). `Detail` says in plain words what should have been on the screen for `shows`,
/// and is empty for the other kinds.
type ScenarioFailure = { Criterion: string; Kind: string; Detail: string }

/// Reads the scenario tests of a screen out of a Vitest JSON report: the ones under describe `<screen> scenarios`.
[<RequireQualifiedAccess>]
module UiScenarioReport =
    /// (title, status, message) of this screen's scenario tests.
    let private results (screen: string) (reportJson: string) =
        let start = reportJson.IndexOf '{'
        use d = JsonDocument.Parse(if start > 0 then reportJson.Substring start else reportJson)
        match d.RootElement.TryGetProperty "testResults" with
        | true, files when files.ValueKind = JsonValueKind.Array ->
            [ for f in files.EnumerateArray() do
                  match f.TryGetProperty "assertionResults" with
                  | true, a ->
                      for r in a.EnumerateArray() |> Seq.map (fun x -> x.Clone()) do
                          let ours =
                              match r.TryGetProperty "ancestorTitles" with
                              | true, t when t.ValueKind = JsonValueKind.Array && t.GetArrayLength() > 0 -> t[0].GetString() = screen + " scenarios"
                              | _ -> false
                          if ours then
                              let str (name: string) = match r.TryGetProperty name with | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() | _ -> ""
                              let msg =
                                  match r.TryGetProperty "failureMessages" with
                                  | true, m when m.ValueKind = JsonValueKind.Array -> String.Join("\n", [ for x in m.EnumerateArray() -> x.GetString() ])
                                  | _ -> ""
                              yield str "title", str "status", msg
                  | _ -> () ]
        | _ -> []

    /// How many of this screen's scenario tests ran to a verdict (passed or failed).
    let executed (screen: string) (reportJson: string) : int =
        results screen reportJson |> List.filter (fun (_, st, _) -> st = "passed" || st = "failed") |> List.length

    /// The marker designc puts in the message of every show check: `<scenario id> example <n>: shows: <plain sentence>`. The sentence ends at the
    /// end of the line or where Vitest goes on with its own words (`: expected`, `: element`, `: locator`, `: poll`).
    let private shown = Regex(@"\bexample \d+: shows: (.+?)(?:: (?:expected|element|locator|poll|Expected|Locator|Element)\b.*|\s*$)", RegexOptions.Multiline)

    /// The failed scenario tests of a screen. A failed show check (the marker) is `shows`. A body mismatch is an `expect.poll` toEqual failure;
    /// when the poll's value stayed `undefined` the page never sent the request. Any other failure (a locator that timed out, a throw) is `could_not_run`.
    let failures (screen: string) (reportJson: string) : ScenarioFailure list =
        [ for (title, status, msg) in results screen reportJson do
              if status = "failed" then
                  let m = shown.Match msg
                  let toEqual = msg.Contains "to deeply equal" || msg.Contains "toEqual"
                  let kind, detail =
                      if m.Success then "shows", $"{title}: the screen should have shown: {m.Groups[1].Value.Trim()}"
                      elif not toEqual then "could_not_run", ""
                      elif Regex.IsMatch(msg, @"expected undefined to |^\s*\+\s+undefined\s*$", RegexOptions.Multiline) then "not_sent", ""
                      else "body", ""
                  yield { Criterion = title; Kind = kind; Detail = detail } ]
