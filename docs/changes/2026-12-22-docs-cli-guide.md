# README rewrite, CLI guide and `factory-s2 help`

Date: 2026-12-22

## What changed

- README.md is now short: what the Factory does, a flow picture, install, set up, first run, and what to do when a run fails. The reference material moved to docs/setup.md, configuration.md, running.md, target-repo.md, sandbox.md, selfcheck.md and reference.md. The README ends with a table of where each old section went.
- docs/cli.md lists every command, grouped by goal, with flags, one example and exit codes.
- `factory-s2 help` groups the commands; `factory-s2 help <command>` (and `<command> --help`) shows usage, flags, an example and exit codes. Both come from one table in `src/Factory.S2/CliHelp.cs`. A bare `factory-s2` now prints the overview and exits 0 (it used to print a usage line and exit 2); an unknown command prints the overview, a suggestion, and exits 2.
- `CliHelpTests` fail when a command in `Program.cs` is missing from the help table or from docs/cli.md.
- docs/guide.html gained the claude-code (subscription) provider, containers (podman, docker, Windows) and checkpoints and resume.
- Stale test counts were removed. Messages that said "see README" now point at docs/sandbox.md.

## Why

The README had grown into a long reference that a new engineer could not follow. The old usage line did not list every command, and there was no per-command help.
