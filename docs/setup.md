# Install and set up

Get `factory-s2` on your PATH and write its config. Back to the [README](../README.md).

## Install the command

The `factory-s2 ...` commands below need a `factory-s2` on your PATH. Install a small wrapper that runs this clone from source (so `git pull` updates it):

```bash
bash scripts/install.sh        # writes ~/.local/bin/factory-s2 ($XDG_BIN_HOME, or --bin-dir <dir>); safe to re-run
```

On Windows (PowerShell), it writes `factory-s2.cmd` to `%LOCALAPPDATA%\Programs\factory-s2` (or `-BinDir <dir>`), adds that folder to your user PATH if needed, and asks you to open a new terminal:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1
```

On Windows the container sandbox needs podman (and its machine): after installing, run `factory-s2 setup --section sandbox` (see [Sandbox](sandbox.md)). Windows is untested until its first real run.

It prints the `export PATH=...` line for `~/.profile` if the directory is not on your PATH. Without installing, run any command as `dotnet run --project src/Factory.S2 -- <cmd>` (Windows: `dotnet run --project src\Factory.S2 -- <cmd>`) from the repo root, for example `-- setup`. The config file is `~/.config/factory/factory.json` on every OS (on Windows `%USERPROFILE%\.config\factory\factory.json`); Application Default Credentials on Windows are looked up in `%APPDATA%\gcloud`.

## Set up

For a real run, do not read the env tables first. Run the wizard, then the check:

```bash
factory-s2 setup     # one question at a time, Enter accepts the [default]
factory-s2 doctor    # checks it; each problem is one line plus the exact fix
```

`setup` asks for the provider (`vertex` is the default when Application Default Credentials are found), the Vertex project
(from `gcloud config get-value project` when gcloud is installed) and region, the three model tiers, and the reviewer
(`another` family: a Gemini id, whose family the Factory infers on Vertex, or `same` family: `FACTORY_REVIEWER_SAME_FAMILY=allow`,
dry-run merges only). It shows the change as a diff against the current file and asks before writing. It makes no model call
unless you answer yes to "Test the connection now? (makes one small paid call)" (the default is no).

| Where | What |
|---|---|
| `~/.config/factory/factory.json` (`FACTORY_CONFIG` moves it), mode 600 | `{ "kind": "factory.config/1", "env": { "FACTORY_PROVIDER": "vertex", ... }, "profiles": { ... } }` |
| Precedence | a real environment variable, then the file, then the built-in default. The file only fills in FACTORY_* variables that are unset, at start-up |
| Secrets | never in the file. `FACTORY_GATEWAY_KEY`, `FACTORY_REVIEWER_GATEWAY_KEY`, `ANTHROPIC_API_KEY`, `FACTORY_FEATURES_TOKEN` and any name with `KEY`, `TOKEN` or `SECRET` are refused by `config set`; the wizard prints the `export` line for `~/.profile` instead |

```bash
factory-s2 config show                       # every setting with a value and its source (env / file / default); secrets only as set / unset
factory-s2 config set FACTORY_VERTEX_REGION europe-west1   # unknown names are refused with the closest match; enum values are checked
factory-s2 config unset FACTORY_VERTEX_REGION
factory-s2 doctor                            # exit 0 all fine, 1 problems; never makes a model call
```

`doctor` runs the Factory's own start-up validation (provider, Vertex project, key, reviewer independence) on the effective
configuration, and checks Application Default Credentials, `FACTORY_DESIGNC_DIR` (has `scripts/feature-run.js`), `node` on the PATH and
the container engine the sandbox needs.

## Run profiles for `features`

`features` needs the same eight options every run. Save them once per app:

```bash
factory-s2 setup profile portal        # registry, repo, designc dir, start commands, base URL, API base URL, auth file, API scope, extra --param
factory-s2 config show --profile portal
factory-s2 features --profile portal [--feature id] [--item W-1]
```

The profile fills in every option you do not give; the command line wins, and `--param`s merge per name (the command line wins).
The auth file (an absolute path, which must exist) and the scope are forwarded as `--param auth=` and `--param apiScope=`.
With both set and `FACTORY_FEATURES_TOKEN` unset, the Factory runs `node <designc>/scripts/auth-save.js token --base-url <base> --file <auth> --api-scope <scope>`
just before the run and keeps its output in memory only: no token to export by hand. If that fails the run is `could_not_run` (exit 3) with auth-save's reason.
A profile holds paths and URLs only; a `--param` whose name looks like a secret is refused.

Scripts and CI skip the questions with flags: `factory-s2 setup --provider vertex --project <p> [--region global] [--gateway-url <u>] [--gateway-timeout <seconds>] [--model-frontier m] [--model-standard m] [--model-small m] [--reviewer-model <gemini id> | --reviewer-same-family] --yes`.
The same command also sets up the sandbox, the contracts check and Langfuse tracing (asked after the models; answer `y`). Re-run one part with `factory-s2 setup --section models|sandbox|contracts|pobserve|langfuse|file-size` (flags: `--file-size-mode off|report|block` and `--max-file-lines <n>` (asked only when named; see `quality.fileSize` in `docs/reference.md`), `--sandbox`, `--section sandbox` also offers docker as the container engine when podman is missing, `--contracts`, `--pobserve-logs` (asked only when named; `factory-s2 doctor` names the folder in use), `--langfuse-host`, `--capture-content`). Langfuse keys are secrets: the wizard prints the `export` lines and never stores them. The config file is `$FACTORY_CONFIG`, else `$XDG_CONFIG_HOME/factory/factory.json`, else `~/.config/factory/factory.json`. The old `scripts/setup-wizard.sh` and its `~/.config/factory-s2/env` file are gone; nothing in the code read that file.

## Quick start (no model needed)

No agents or network needed:

```bash
# 1. The rules, tested
dotnet run --project tests/Factory.Core.Tests            # all passed

# 2. Validate and dispatch the example handover
dotnet run --project src/Factory.S2 -- validate --handover examples/fares-v3/handover.json --plan examples/fares-v3/plan.json
dotnet run --project src/Factory.S2 -- dispatch --handover examples/fares-v3/handover.json --plan examples/fares-v3/plan.json
#   wave 0: team-T-001 [T-001, T-004]      (both write under src/Bookings.Data)
#   wave 1: team-T-002 [T-002], team-T-003 [T-003]   (parallel)
```
