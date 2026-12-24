namespace Factory.Core

open System
open System.Text.Json
open System.Text.RegularExpressions

/// Whether the frozen acceptance specs can even start in the repo they will run in, decided from text alone before any model call:
/// the runner the acceptance command names, a config for it, and every package the specs and their fixtures import must be declared
/// by the repo's package.json (the restore installs what it declares). It never says a feature is missing: only that a file, config or
/// package the check needs is. Nothing is installed; the issue names the command a person runs.
[<RequireQualifiedAccess>]
module RunnableChecks =

    /// One thing the checks cannot start without. `What` is what is missing, `Checks` what it would check, `Install` the command or edit that fixes it.
    type Issue = { What: string; Checks: string; Install: string }

    let private builtins =
        set [ "assert"; "buffer"; "child_process"; "crypto"; "events"; "fs"; "http"; "https"; "net"; "os"; "path"; "process"; "readline"
              "stream"; "timers"; "tls"; "url"; "util"; "zlib"; "worker_threads"; "module"; "perf_hooks"; "dns"; "querystring"; "string_decoder"; "vm" ]

    let private importPattern =
        Regex("""(?:\bimport|\bexport)\s[^'"`;]*?\sfrom\s*['"]([^'"]+)['"]|\bimport\s*['"]([^'"]+)['"]|\brequire\(\s*['"]([^'"]+)['"]\s*\)|\bimport\(\s*['"]([^'"]+)['"]\s*\)""", RegexOptions.Compiled)

    let private specifiers (text: string) =
        [ for m in importPattern.Matches text do
              for g in 1 .. 4 do
                  if m.Groups.[g].Success then yield m.Groups.[g].Value ]

    /// `@scope/name/sub` is `@scope/name`; `name/sub` is `name`.
    let private packageOf (spec: string) =
        let parts = spec.Split '/'
        if spec.StartsWith "@" && parts.Length >= 2 then parts.[0] + "/" + parts.[1] else parts.[0]

    let private declared (packageJson: string option) : Set<string> =
        match packageJson with
        | None -> Set.empty
        | Some text ->
            try
                use doc = JsonDocument.Parse text
                [ for section in [ "dependencies"; "devDependencies"; "peerDependencies"; "optionalDependencies" ] do
                      match doc.RootElement.TryGetProperty section with
                      | true, o when o.ValueKind = JsonValueKind.Object -> for p in o.EnumerateObject() -> p.Name
                      | _ -> () ]
                |> Set.ofList
            with :? JsonException -> Set.empty

    /// The root-relative config files Playwright's runner looks for (a caller asks whether one exists).
    let configCandidates = [ "playwright.config.ts"; "playwright.config.js"; "playwright.config.mjs"; "playwright.config.cjs"; "playwright.config.mts"; "playwright.config.cts" ]

    /// `playwright` in the command is Playwright's runner; any other command is the user's own and is judged only by the specs' imports.
    let usesPlaywright (command: string) = Regex.IsMatch(command, @"\bplaywright\b")

    let private runnerInstall = "npm install --save-dev @playwright/test"

    /// `specs` are the frozen files (repo-relative path, text); `hasFile` asks the repo's base branch.
    let issues (command: string) (specs: (string * string) list) (packageJson: string option) (hasFile: string -> bool) : Issue list =
        if specs.IsEmpty then []
        else
            let have = declared packageJson
            let frozen = specs |> List.map fst |> Set.ofList
            let named = specs |> List.map fst |> List.filter (fun p -> p.Contains ".spec.") |> List.truncate 3
            let namedText = String.Join(", ", named)
            let checks = if named.IsEmpty then "the frozen acceptance specs" else "the frozen acceptance specs (" + namedText + ")"
            let noPackageJson = if packageJson.IsNone then " (the repo has no package.json)" else ""
            let playwright = usesPlaywright command
            let runner =
                if playwright && not (have.Contains "@playwright/test") then
                    [ { What = $"@playwright/test is not declared in package.json{noPackageJson}, and the acceptance command ({command}) runs it"; Checks = checks; Install = runnerInstall } ]
                else []
            let config =
                if playwright && not (configCandidates |> List.exists hasFile) then
                    [ { What = "there is no playwright.config.* at the repo root, so the runner has no base URL and nothing serves the app"
                        Checks = checks
                        Install = "add playwright.config.ts with a webServer that starts the app and use.baseURL (npm init playwright@latest writes a starting point). If the app is served by Vite, also set optimizeDeps.entries and optimizeDeps.include (runtime packages) in its vite config, so a cold dependency cache in a fresh worktree does not re-optimise and reload the page mid-test" } ]
                else []
            // Every file or package a frozen file imports: a relative import must be another frozen file, a bare one a declared package.
            let imports =
                [ for (path, text) in specs do
                      for spec in specifiers text |> List.distinct do
                          if spec.StartsWith "." then
                              let dir = match IO.Path.GetDirectoryName path with null -> "" | d -> d.Replace('\\', '/')
                              let target = IO.Path.GetFullPath(IO.Path.Combine("/r", dir, spec)).Substring(3).Replace('\\', '/')
                              let found =
                                  [ ""; ".ts"; ".tsx"; ".js"; ".mjs"; ".json"; "/index.ts"; "/index.js" ] |> List.exists (fun ext -> frozen.Contains(target + ext) || hasFile (target + ext))
                              if not found then
                                  yield { What = $"{path} imports {spec}, but {target} is not among the frozen files or in the repo"
                                          Checks = checks
                                          Install = "re-freeze the handover in designc so its fixtures are included" }
                          elif spec.StartsWith "node:" || builtins.Contains(packageOf spec) then ()
                          else
                              let pkg = packageOf spec
                              if not (have.Contains pkg) then
                                  yield { What = $"{pkg} is imported by {path} but not declared in package.json{noPackageJson}"; Checks = checks; Install = $"npm install --save-dev {pkg}" } ]
                |> List.distinctBy (fun i -> i.Install)
                // The runner is one issue, not two.
                |> List.filter (fun i -> runner.IsEmpty || i.Install <> runnerInstall)
            runner @ config @ imports

    /// The whole refusal text the run reports: what is missing, what it would check, the command, and the next step.
    let message (issues: Issue list) : string =
        let lines =
            [ for i in issues do
                  yield $"- missing: {i.What}"
                  yield $"  would check: {i.Checks}"
                  yield $"  to fix: {i.Install}" ]
        "The frozen acceptance checks cannot start in this repository (checked before any model call; nothing was installed):\n"
        + String.Join("\n", lines)
        + "\nRun the command(s) in the repository, commit them to the base branch, then start a fresh run (a new run id)."
