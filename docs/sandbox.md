# Sandbox

Where agent commands run: a container, with podman or docker. Back to the [README](../README.md).

Commands run in a per-team Docker container (`FACTORY_SANDBOX=docker`, the default) built
from `docker/runner` with Podman (default) or Docker (`FACTORY_CONTAINER_ENGINE=docker`): `factory-s2 setup --section sandbox` builds it and tests it (see [Windows with podman](#windows-with-podman)), or run `docker/runner/build.sh` (honours `FACTORY_CONTAINER_ENGINE`; image
`factory-s2-runner`, override with `FACTORY_RUNNER_IMAGE`). On Linux the worktree is mounted at its own
path and the container runs as you (on Windows see [Windows with podman](#windows-with-podman)) with `--network none`, no capabilities, and memory/CPU/pid
limits, and never gets a network. `dotnet restore` runs at start in a separate short-lived container on the bridge that shares the worktree and NuGet cache (ledgered at stage
`restore`), once per project file on disk, from nuget.org only. Before it opens, every restore input
changed since HEAD is checked against an allow-list (packages, project references, compile items,
plain properties); anything else (targets, imports, custom SDKs, nuget.config, .props/.targets)
refuses the restore, which is ledgered as `refused` and goes back to the agent with the reasons. `FACTORY_SANDBOX=local` runs on the host with a scrubbed environment instead. `FACTORY_SANDBOX` is `docker` (unset means the same) or `local`. There is no automatic fallback to the host: if docker cannot start, the run stops with a message that says how to opt in, and a list such as `docker,local` is refused. `local` runs agent-written code on this machine with no isolation, so you choose it yourself (`factory-s2 config set FACTORY_SANDBOX local`) and `doctor` warns while it is set.

Test discipline on a busy machine: a full check and an isolated re-run take one machine-wide slot (a lock file in the user's local app-data folder, `factory/heavy-slot.lock`; the OS frees it if a process dies), so several Factory runs on one machine take turns for them (ordinary per-unit commands only use this run's `FACTORY_HEAVY_SLOTS`), and a run that has to wait says "waiting for the test slot" on stderr and in its ledger (`slot_wait`). When a suite fails, the failing tests alone are re-run once with the machine to themselves (dotnet, pytest and vitest/jest commands are narrowed to those tests; others re-run whole). Passing then means flaky: ledger row `flaky_test`, a "Flaky tests" section in the PR body, and the check does not fail. Failing again is a real failure. A unit's own check is its gates plus the tests the handover names for it; the whole suite and every unit's gates run in the full check (`IntegrationVerifyExecutor.RunFullCheckAsync`) before the PR opens.

Idle handoff: the prompt cache lives five minutes from its last use. If one tool call takes longer than `FACTORY_IDLE_HANDOFF_SECONDS` (default 200, 0 turns it off; a queue wait for a heavy-command slot counts), the turn ends there without being declared done, its turn row says `handoff: idle`, and the next turn starts a fresh agent from the brief with a note that the edits are on the worktree. That costs one small brief instead of resending the whole conversation cold. Turn rows also say `cold: true` when a turn that should have read the cache did not.
An agent's `run_command` gets at most 3 minutes in total (`ScopedWorkspace.DefaultCommandCap`), waiting for a free heavy-command slot and a flaky re-run included. Anthropic's prompt cache lasts 5 minutes from the last model call, and a longer tool call would make the next call pay for the whole conversation again. Longer checks belong to the verify gate, which runs between agent turns.
Docker contract tests are opt-in: `FACTORY_TEST_DOCKER=1 dotnet test --filter DockerSandbox`.

## Private npm feed

By default npm restores from npmjs.org only. If your packages live on a private feed (Azure Artifacts, Artifactory), point `FACTORY_NPMRC` at your own npmrc file: `factory-s2 config set FACTORY_NPMRC ~/factory.npmrc` (or `factory-s2 setup --section npm`). Only the path is stored; with it unset nothing changes. Use `FACTORY_SANDBOX=docker` only with it: the `local` sandbox has no filesystem isolation, so code the agents write can read that file there (`local` never uses the login itself; `doctor` and `run` warn when both are set).

```
# ~/factory.npmrc   (chmod 600; a read-only token, never your personal full-access one)
@acme:registry=https://pkgs.dev.azure.com/acme-org/_packaging/acme-feed/npm/registry/
//pkgs.dev.azure.com/acme-org/_packaging/acme-feed/npm/registry/:_authToken=<read-only-token>
# Artifactory
@acme:registry=https://acme.jfrog.io/artifactory/api/npm/acme-npm/
//acme.jfrog.io/artifactory/api/npm/acme-npm/:_authToken=<read-only-token>
```

Where the login goes: mounted read-only (`/run/factory/npmrc`) into a separate short-lived container that runs only `npm i --ignore-scripts`, for at most the 10-minute restore limit. Not the dotnet restore container, not the team container, not the offline rebuild. With the setting on, dotnet and npm restore in two containers. It is never an argument, environment variable, ledger row, brief, log or error: the file's token, password and auth values and their base64 forms are removed from restore output before anything stores or prints it, and the ledger row says only `npm_login: true`.

It is refused, before any container starts, when the file is missing; is inside the repo, the worktree or the registry (symlinks are resolved); contains `${VAR}` (the variable is named); or names a registry that is not https. npm reads the project's `.npmrc` over yours, so a task cannot add or change a `.npmrc` at any level, or delete HEAD's, and the restore uses HEAD's. In the npm container only, each `.npmrc` HEAD has is replaced by a read-only copy without its login lines (`_authToken`, `_auth`, `_password`, `username`, `email`, `always-auth`, `certfile`, `keyfile`, host-keyed or not), so a committed `_authToken=${NPM_TOKEN}` cannot hide your login; its registry lines stay, and one with a `${VAR}` or without https is refused, naming the file. The copies live outside the worktree and are deleted afterwards; the worktree's file is never written. A repo `.npmrc` with `FACTORY_NPMRC` unset is refused (the restore never uses it); `factory-s2 check --repo` warns about it before a run. A new or changed lockfile entry may resolve from npmjs.org or from an https registry named in HEAD's `.npmrc` or your file (scheme, host and path prefix on a segment boundary); a `@scope` whose registry is set may resolve only from that one. A restore that fails with 401, 403 or E404 on a scoped package says so in one line and points here. Docker case: `FACTORY_TEST_DOCKER=1 FACTORY_CONTAINER_ENGINE=docker dotnet test --filter PrivateNpmFeedDocker`.

## Windows with podman

**Native Windows (podman, no WSL distro needed).** Not tested on Windows yet: it was written and unit-tested on Linux, and the first real run on Windows is the first test. Podman on Windows runs containers in a small Linux VM (a "podman machine"), so a path like `C:\work\x` does not exist inside the container. The Factory mounts the worktree at `/work` there and translates paths in both directions (`PathMap`); on Linux nothing changes. Steps from PowerShell:

```
git pull
factory-s2 setup --section sandbox     # finds podman, offers to create/start the machine, builds the 5 GB image, tests the sandbox
factory-s2 doctor
```

If podman says the machine is "already running" but `podman info` fails (its socket went stale after sleep, a VPN change or a WSL restart), setup notices it and offers to restart the machine for you (`podman machine stop`, then `start`; this stops every container in it, a Langfuse stack included). If another running machine is not podman's default connection, it offers `podman system connection default <name>` instead. `preview`, `replay`, `check` and `run` only report the problem and point at `factory-s2 setup --section sandbox`.

`setup --section sandbox` is safe to run again and prints one line per step with its time. It asks before `podman machine init` or `podman machine start` (under `--yes` it takes the default, start yes and init no, and says so), never installs anything, and announces the image build (about 5 GB, several minutes) before it starts. It needs designc's app folder for the image (`FACTORY_DESIGNC_DIR`, or `--designc-dir`). It then runs a real sandbox on a scratch folder (write, chmod, read back on the host, symlink, an offline run, delete from the host), trying the container users `0:0`, `1000:1000` and `keep-id` in turn and saving the first that works as `FACTORY_CONTAINER_USER`. npm is checked once afterwards with that user (the bridge network reaches the public registry, a restore runs, what it wrote can be deleted from the host); if your company blocks the public registry that check only prints a WARN and setup still succeeds, because a repo with a private feed uses its own `.npmrc` and login, which this check does not test (`uid:gid` or `keep-id`; on Linux the default is your own `id`).
The image sets `CHROME_PATH=/opt/playwright/chromium-bin`, the browser baked into it, so task checks and agent commands (a Playwright or vitest browser run) find it without being told. An image built before that line has no browser location and the browser tests fail with "Executable doesn't exist"; `preview`, `replay`, `run` and `doctor` read the image's environment and say "rebuild the image" when `CHROME_PATH` is missing. Only a run whose handover binds UI pages is refused for it (exit 2, before any model call, new or resumed); for every other run, `preview` and `replay` it is a warning, and `doctor` reports it as a note, not a problem. A run whose task check cannot start the browser is `Unrunnable` (the sandbox could not run it), never a failing task. A failure prints a cause and a fix and no paths, names or tokens, so it can be pasted; a certificate error is named as the likely company proxy re-signing TLS. `preview`, `replay`, `check` and `run` ask the engine first and say if the machine is stopped, the image is missing or the VM has less than the 4 GB the sandbox asks for. A WSL-based machine takes its memory from WSL, not from podman: the fix printed is `memory=6GB` under `[wsl2]` in `%UserProfile%\.wslconfig`, then `wsl --shutdown` (this stops every running WSL distro), then `podman machine start`; `podman machine set --memory` is for a Hyper-V machine only. Setup creates the machine with plain `podman machine init`. Python for designc is found as `python3`, then `python`, then `py -3` (the Microsoft Store stub is skipped); `doctor` says which and whether PyYAML loads. Factory worktrees are checked out with `core.autocrlf=false` and `core.longpaths=true`; your own checkout keeps its settings. `.gitattributes` keeps LF in the files that go into the image. `FACTORY_SANDBOX=local` still works everywhere. Not built: `node_modules` in a named volume (a very large `npm install` over the VM's file share may be slow).

## Behind a corporate proxy (TLS re-signing)

A proxy such as Zscaler re-signs HTTPS with its own root CA, so the image build (git, gradle, apt, nuget, npm, pip) fails with certificate errors unless the image trusts that CA. The Dockerfile trusts every `.crt` in `docker/runner/certs/` (both stages, plus the gradle stage's own Java store; the final image also points Node and pip at the system store). The folder is empty in the repo, which changes nothing.

1. Export the proxy root CA as a Base-64 (PEM) `.crt` into `docker/runner/certs/`. Never commit it (`*.crt` there is gitignored).
   - Windows: `certmgr.msc` -> Trusted Root Certification Authorities -> Certificates -> the proxy's root -> All Tasks -> Export -> Base-64 encoded X.509 (.CER), saved with a `.crt` name. Or `certutil -encode root.cer docker\runner\certs\proxy-root.crt`.
2. Rerun `factory-s2 setup --section sandbox`. This is the supported way to build the image, and it labels the image with a hash of its inputs. The `*.crt` files in the certs folder are part of that hash, so adding or changing a cert rebuilds the image. Only `*.crt` files are copied in (`docker/runner/.dockerignore`), so a stray key or `.pfx` in that folder never reaches the image or the hash. An image built by hand with `docker/runner/build.sh` carries no label; setup rebuilds it once when the folder holds a `.crt`. To rebuild by hand instead, remove the old image first (`podman rmi factory-s2-runner:latest` or `docker rmi factory-s2-runner:latest`).

The restore window (the only step with network) runs in this same image, so it trusts the same CA; no other setting is needed.

## Cgroup limits on rootless podman (WSL)

Every sandbox container is started with `--memory`, `--cpus` and `--pids-limit`. They are part of the sandbox and are never dropped. A rootless podman machine on WSL often has no delegated cgroup controllers for the user, so crun refuses to start the container with `controller 'cpu' is not available` (or `pids`, `memory`) or `open memory.max ... No such file or directory`. `factory-s2 setup --section sandbox` and the preflight before `preview`, `replay`, `check` and `run` run a trivial container with the same flags and name this cause before anything else fails. The choice is yours; the tool changes neither.

**(a) Rootful machine.** Stop the machine, switch it, start it again: `podman machine stop`, then `podman machine set --rootful`, then `podman machine start`. Root owns the cgroup tree, so the limits apply. Rootful podman has separate storage from rootless: images and containers you made rootless (for example a Langfuse stack) are not visible until you switch back with `podman machine set --rootful=false`, and the runner image has to be built again in the rootful store (`factory-s2 setup --section sandbox`).

**(b) Delegate the controllers.** Inside the machine (`podman machine ssh`) run `sudo systemctl edit user@.service` and add:

```
[Service]
Delegate=cpu cpuset io memory pids
```

Then restart the machine (`podman machine stop`, `podman machine start`). Storage stays rootless, so nothing disappears.

The probe user order (`0:0`, then `1000:1000`, then `keep-id`) is unrelated: with `--cap-drop ALL` root loses the powers that let it chmod files or enter folders it does not own, so `0:0` failing there is expected, and setup prints the engine's message for each candidate.
