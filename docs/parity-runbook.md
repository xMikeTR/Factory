# Legacy parity on the work VM

The recorder runs on the work VM only, never in CI. Legacy is always live **dev** with real data, never mocks.
designc owns the comparison and the rules ([designc `docs/parity-contract.md`](../../../Designc/app/docs/parity-contract.md)).
S2 only runs designc's recorder for a work item and turns failures into decisions.

The `factory-s2` command comes from `bash scripts/install.sh` in the factory-s2 repo (a wrapper in `~/.local/bin`; on Windows `powershell -ExecutionPolicy Bypass -File scripts\install.ps1`); without it, use `dotnet run --project src/Factory.S2 -- <cmd>`.

The same holds for `done_when: - feature: <id>`: it is met only by a recorded `feature_result` for that feature at the done commit (`pass`; `could_not_run` leaves it unmet), judged exactly like parity. The runner that records those rows comes later.

```mermaid
flowchart LR
  B["designc: --side legacy<br/>(once per scenario)"] -->|parity/baselines| N
  R["factory-s2 run<br/>(gates pass)"] --> N["factory-s2 parity<br/>--side next at HEAD"]
  N -->|parity_result rows| L[(ledger/pipeline.jsonl)]
  N -->|fail| D["needs_decision<br/>A like legacy / B ask PO"]
  L --> Done["item_done at that commit<br/>(done_when: parity)"]
```

## One-time setup

```sh
cd ~/Desktop/Coding/Designc/app   # wherever designc is checked out on the VM
npm i
npx playwright install chromium
export FACTORY_DESIGNC_DIR=$PWD
```

The two URLs are given on the work VM. S2 holds none. Today, pass them per run with `--base-url`: the legacy dev URL
to designc's recorder for baselines, and the new app's test environment to `factory-s2 parity`. designc also reads
`parity.legacy.baseUrl` / `parity.next.baseUrl` from the registry's `designc.json`, but leave them out: that file is
committed, and the new app's address belongs to whoever deploys it.

The new app's test environment is the only place where `--allow-writes` would ever be acceptable. `factory-s2 parity`
never passes it, and nothing passes it against legacy. (`factory-s2 features` does pass it, see Features: it starts the app
itself, in dev.)

## Baselines (designc, a person)

Record legacy once per scenario, and again when legacy changes:

```sh
node scripts/parity-record.js --registry <registry> --scenario all --side legacy --base-url <legacy dev URL>
```

S2 never writes `parity/scenarios/` or `parity/baselines/`.

## Per work item (after its gates pass)

1. Deploy the item's commit to the new app's test environment, or serve it locally and pass `--base-url`.
2. Run, from a clean checkout at that commit:

   ```sh
   factory-s2 parity --registry <registry> --item W-1 --repo <new app repo> --base-url <new app test env URL>
   ```

| Exit | Meaning | Next |
|---|---|---|
| 0 | every scenario passed | record `item_done` at the same commit (it must be reachable from main) |
| 1 | a scenario failed | a `needs_decision` is open: A build it like legacy, or B ask the PO for a business decision |
| 3 | could not run (for example, no row matched) | fix the data or the scenario params; nothing to decide |
| 2 | recorder error, or the worktree is dirty | infrastructure: nothing was judged |

Merge with `--no-ff` (S2's integration already does). After a squash merge, re-run parity at the commit that landed,
because Done needs a pass at the done commit.

A dry run without a browser: `--adapter fixture:<designc>/fixtures/parity-registry/apps/next.json` against a copy of
that fixture registry.

## Features (journeys)

`factory-s2 features` proves a feature's journeys (designc's `features/*.yaml`) the way `parity` proves a scenario, and
records one `feature_result` per feature at the repo's HEAD, which `done_when: feature: <id>` reads.

```
factory-s2 features --registry <registry> --repo <app repo> --designc <designc app dir> \
    --start "<command that starts the app>" --base-url <url the app will answer on> [--param name=value]...
```

**Save the options once.** `factory-s2 setup profile <name>` asks for the registry, repo, designc dir, start commands, base URL,
API base URL, auth file, API scope and extra params, and `factory-s2 features --profile <name> [--feature id] [--item W-1]`
then runs with them. The command line still wins (and `--param`s merge per name), so `--profile portal --feature f1` is the
normal day-to-day call. `factory-s2 config show --profile <name>` prints it. The examples below spell the options out.

- **Journeys may write.** Every call to designc's `feature-run.js` carries `--allow-writes`, because the Factory started the
  app itself, in dev, and refuses a base URL that is already served. The effect read-back stays GET/HEAD only.
- **Only an app it started.** `--start` (repeatable) runs with the repo as working directory; if anything already answers
  at `--base-url` the Factory refuses (exit 3, no row). The app is stopped afterwards, also on error and Ctrl+C.
- **`--handover <dir>`** (designc >= f7ca6d0) runs the journeys a frozen handover carries (hashes checked, a tampered file is refused, exit 2). `--registry` still supplies `designc.json` (ready) and is where results are recorded; with `--handover` alone nothing is recorded and journeys are `could_not_run` (exit 3).
- **Ready is designc's.** "Up" only means the port answers; designc runs `verify.ready` before each journey run. A failed
  ready check is `could_not_run`, never `fail`.
- **Effect read-back.** After a passed run, `proves.effect` is read once with a GET/HEAD (never a body, never a write);
  `:name` path segments come from `--param`. The shape check is structural (keys, kinds, first array element); formats
  are not compared and the row never holds a value. The response is kept in `<out>/effects/` (it may hold data).
- **Signed-in apps.** Pass the auth file saved by designc's `scripts/auth-save.js` as `--param auth=<absolute path>
  --param apiScope=<scope>` (absolute, because the Factory launches designc's node with its own working directory). With a
  profile that has an auth file and scope, the Factory fetches the bearer itself just before the run (the same command, its output kept in
  memory; if it fails the run is `could_not_run`, exit 3, with auth-save's reason) unless `FACTORY_FEATURES_TOKEN` is already set. Without a profile, for
  the effect read-back export a bearer just before the run, because tokens last about an hour:
  `export FACTORY_FEATURES_TOKEN=$(node <designc>/scripts/auth-save.js token --base-url <url> --file <auth file> --api-scope <scope>)`.
  It is sent only on requests to the origin the effect is read from (`--base-url`, or `--api-base-url` when set) and never logged. A 401/403 the journey did not expect is `could_not_run`
  ("unauthorised (status 401); set FACTORY_FEATURES_TOKEN"), never `fail`; a journey that expects 401/403 is judged normally.
- **UI and API on different ports.** When the UI's dev server does not forward API calls, add `--api-base-url <url>`: the effect
  read-back GETs `<api-base-url><path>` (and the bearer goes there only), and it is forwarded to designc as
  `--param apiBaseUrl=<url>` unless you pass that param yourself (yours wins). Any number of `--start` can start both processes; the
  "already served" refusal and the start wait still look at `--base-url` only:
  `--start "<api cmd>" --start "<ui cmd>" --base-url http://localhost:5174 --api-base-url http://localhost:5000 --param auth=<abs path> --param apiScope=<scope>`.
- **`proves.ui.state` is not judged** (it has no visible signature yet; same in designc).
- **Exit.** 0 every recorded feature passed, 1 any failed, 3 could not run (or the app did not come up), 2 an error with
  nothing recorded (a dirty repo, an unknown feature, designc refusing the rows). `--out` must be outside the repo and registry.
