# Selfcheck (local CI)

The checks CI would run, on a commit, locally. Back to the [README](../README.md).

## Selfcheck (local CI)

Checks what is **committed**, in a clean worktree and a container with no network, and records the result on the commit as a git note. It calls no model.

```mermaid
flowchart LR
  C[commit] --> W[clean git worktree]
  W -->|dotnet restore, nuget.org only| R[restore]
  R -->|--network none| B[build]
  B --> T1[tests-core] --> T2[tests-integration] --> S[sabotage] --> W[warnings] --> R[self-ratchet] --> K[contracts] --> D[docs]
  D --> N[git note refs/notes/selfcheck + JSON on stdout]
  N --> H[pre-push hook gates main and release/*]
```

## Use it

1. Build the runner image once: `FACTORY_CONTAINER_ENGINE=docker docker/runner/build.sh` (Podman is the default engine).
2. Check HEAD: `FACTORY_CONTAINER_ENGINE=docker scripts/selfcheck.sh`. Progress goes to stderr, one JSON record to stdout. Commit first; uncommitted changes are not checked.
3. The `contracts` stage compares the fixtures under `tests/Factory.Integration.Tests/Fixtures/designc` with designc. Point it at a checkout with `--designc <dir>` (else `FACTORY_DESIGNC_DIR`, else `../designc`). A fixture behind designc HEAD is a warning; `--strict-contracts` makes it a failure.
4. Other forms: `--commit <sha>`, `--stage build|tests-core|tests-integration|sabotage|warnings|self-ratchet|contracts|docs` for one stage, `--local` to run on the host. A `--stage` or `--local` pass is printed but exits 1, because it never counts as a pass.
5. See the last result: `scripts/selfcheck.sh --status [sha]`. It exits 0 only for a full, container, passing record.
6. Gate pushes: `scripts/selfcheck.sh --install-hook`. A push to `main` or `release/*` is refused unless the tip commit has a current container pass (tip only; `--no-verify` skips it). An existing hook that is not ours is never overwritten.

Exit codes: 0 pass, 1 a check failed, 2 could not run, 3 no record (`--status` only). A failed stage does not stop the later ones. A record is current only while `checks_hash` matches (`scripts/selfcheck.sh` and `scripts/selfcheck/**`; `--checks-hash [sha]` prints it).

The `warnings` stage is the analyzer ratchet ([analyzers.md](analyzers.md)): it fails when a rule's warning count rises above the committed baseline. The build stage runs with `-warnaserror -p:FactoryAnalyzers=false`, so analyzer findings stay warnings.

The `self-ratchet` stage is Factory's own size and CRAP ratchet on its `src/` (`scripts/self-ratchet.sh`, baseline `quality/self-ratchet-baseline.json`; [cli.md](cli.md#self-ratchet)). It fails when a file over 1000 lines grows, a new file starts over it, a new function is over CRAP 30, or an existing function over 30 gets worse. It runs the Core and non-Docker Integration tests once more under coverlet (about 3 minutes), so it is the slowest stage after tests-integration. To lower the baseline after a refactor: `scripts/self-ratchet.sh --update`.

The `docs` stage fails when a doc line is over its length limit, when the README test counts differ from the run, or when an old system name is still used. It is the reason a test-count change belongs in the same commit as the tests.

## Fast loop

`scripts/fast-check.sh [path ...]` (Windows: `scripts\fast-check.ps1`) builds and tests the **working tree**: no commit, no container, no docker or podman, no model call. Use it while editing; use `selfcheck` before you push.

- No argument: the files changed vs `origin/main` (committed, staged, unstaged, untracked) are mapped to projects. With arguments: a `.csproj`/`.fsproj`, a directory or a file is mapped the same way.
- `src/Factory.Core/**` or `tests/Factory.Core.Tests/**`: builds Core and `Factory.S2` (so a break in a C# dependent shows), then runs the Core tests (one runner, no filter, about 3 s).
- `src/Factory.Harness|S2|Quality.FSharp/**` or an Integration test file: `dotnet test` of the Integration project with `--filter` on the file's name (`CliHelp.cs` runs `FullyQualifiedName~CliHelp`). A project file, a lock file or `Fixtures/**` runs every non-Docker test.
- Tests with `Docker` in their name are always skipped. Output names each step and its seconds; it stops at the first failure. Warnings are not errors here.
- Measured warm: about 35 s for a Core change, 5 to 10 s for one CLI or Harness file. Cold (first build after a clone): about 70 s.
- Slow: the whole Integration project (about 70 s, 2,700 tests, many real `git` runs in `Git/*`, `Workspace/*`, `BaselineProbeSplit`, `AcceptanceBaseline`). Keep to a file filter while iterating.

It is not a pass: it does not run `-warnaserror`, the ratchet, sabotage, contracts, docs or the Docker tests, and it records nothing. `selfcheck` stays the gate.
