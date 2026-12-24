module Factory.Core.Tests.RunnableChecksTests

open Factory.Core
open Factory.Core.Tests.Support

let private cmd = "npx playwright test --reporter=json"
let private fixture = "import { test as base } from '@playwright/test';\nimport AxeBuilder from '@axe-core/playwright';\nimport fs from 'node:fs';\nexport const test = base;"
let private spec = "import { test, expect } from '../fixture';\ntest('x', async ({ page }) => { await page.goto('/'); });"
let private specs = [ "tests/acceptance/fixture.ts", fixture; "tests/acceptance/a/AC-1.spec.ts", spec ]
let private pkg deps = $"""{{"devDependencies":{{{deps}}}}}"""
let private full = pkg "\"@playwright/test\":\"1.5.0\",\"@axe-core/playwright\":\"4.0.0\""
let private config f = f = "playwright.config.ts"

let tests: (string * (unit -> unit)) list =
    [ "runnable checks: a repo with the runner, the config and every import declared has no issue", fun () ->
          equal [] (RunnableChecks.issues cmd specs (Some full) config) "ok"
      "runnable checks: the missing-config hint names the Vite options as advice, and still says what any app needs", fun () ->
          let i = RunnableChecks.issues cmd specs (Some full) (fun _ -> false)
          let hint = (i |> List.find (fun x -> x.What.Contains "playwright.config")).Install
          check (hint.Contains "webServer" && hint.Contains "use.baseURL") "generic part"
          check (hint.Contains "If the app is served by Vite" && hint.Contains "optimizeDeps.entries" && hint.Contains "optimizeDeps.include") "vite advice"
      "runnable checks: no specs, nothing to check", fun () ->
          equal [] (RunnableChecks.issues cmd [] None (fun _ -> false)) "none"
      "runnable checks: a missing runner, config and package each say what, what it checks and the command", fun () ->
          let i = RunnableChecks.issues cmd specs (Some(pkg "")) (fun _ -> false)
          equal 3 i.Length "runner, config, axe"
          check (i |> List.exists (fun x -> x.Install = "npm install --save-dev @playwright/test" && x.What.Contains "@playwright/test")) "runner"
          check (i |> List.exists (fun x -> x.What.Contains "playwright.config")) "config"
          check (i |> List.exists (fun x -> x.Install = "npm install --save-dev @axe-core/playwright")) "axe"
          check (i |> List.forall (fun x -> x.Checks.Contains "AC-1.spec.ts")) "names the checks"
          check ((RunnableChecks.message i).Contains "nothing was installed") "never installs"
      "runnable checks: no package.json is named as such", fun () ->
          let i = RunnableChecks.issues cmd specs None config
          check (i |> List.forall (fun x -> x.What.Contains "no package.json")) "named"
      "runnable checks: a custom command is not judged for playwright, only for what the specs import", fun () ->
          let i = RunnableChecks.issues "npm run acceptance" specs (Some(pkg "\"@playwright/test\":\"1\"")) (fun _ -> false)
          equal 1 i.Length "only axe"
          check (i.Head.Install.Contains "@axe-core/playwright") "axe"
      "runnable checks: a relative import must be a frozen file", fun () ->
          let i = RunnableChecks.issues "npm run acceptance" [ "tests/acceptance/a/AC-1.spec.ts", spec ] (Some full) (fun _ -> false)
          equal 1 i.Length "fixture"
          check (i.Head.What.Contains "../fixture") "names the import"
]
