#!/usr/bin/env bash
# self-ratchet: Factory's own size and CRAP ratchet on its own src/ (docs/cli.md: `factory-s2 self-ratchet`).
#   scripts/self-ratchet.sh                  check: collect coverage, fail when a file or function grew
#   scripts/self-ratchet.sh --update         lower quality/self-ratchet-baseline.json to the current numbers (refuses to raise one)
#   scripts/self-ratchet.sh --update --allow-raise   write the baseline as it is now (first run, or an agreed raise)
#   scripts/self-ratchet.sh --no-restore     pass --no-restore to dotnet (offline; the packages must already be restored)
#   scripts/self-ratchet.sh --coverage <dir> use Cobertura reports already in <dir> instead of running the tests
#   scripts/self-ratchet.sh --no-coverage    size rule only, functions all uncovered (existing ones skipped, new ones at 0%)
# Rules (growth only): a new file over 1000 lines fails, a file over it is frozen at its line count; a new function over
# CRAP 30 fails (uncovered counts as 0%), an existing one may not get worse, an existing uncovered one is judged at its complexity.
# Coverage: Core.Tests (plain runner) and the non-Docker Integration tests run under coverlet.console. It is used from
# PATH, else installed once into .factory/self-ratchet/tools (needs nuget.org that one time). No container, no model call.
# Needs: the .NET 9 SDK and bash. Exit 0 pass, 1 a file or function grew, 2 could not run.
set -u
cd "$(dirname "$0")/.." || exit 2
command -v dotnet >/dev/null || { echo "self-ratchet: dotnet is not on PATH" >&2; exit 2; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
nr=""; cov=""; collect=1; pass=()
while [ $# -gt 0 ]; do
  case "$1" in
    --update|--allow-raise) pass+=("$1") ;;
    --no-restore) nr="--no-restore" ;;
    --coverage) [ $# -ge 2 ] || { echo "self-ratchet: --coverage needs a folder" >&2; exit 2; }; cov="$2"; collect=0; shift ;;
    --no-coverage) collect=0; cov="" ;;
    *) echo "self-ratchet: unknown argument: $1" >&2; exit 2 ;;
  esac; shift
done
work=".factory/self-ratchet"; bflags=(-p:FactoryAnalyzers=false -v:q -nologo -clp:NoSummary $nr)
if [ "$collect" = 1 ]; then
  cov="$work/coverage"; rm -rf "$cov"; mkdir -p "$cov"
  if command -v coverlet >/dev/null; then coverlet=coverlet
  else
    coverlet="$work/tools/coverlet"
    [ -x "$coverlet" ] || dotnet tool install coverlet.console --tool-path "$work/tools" --version 10.1.0 >&2 \
      || { echo "self-ratchet: could not install coverlet.console (needs nuget.org once, or put coverlet on PATH)" >&2; exit 2; }
  fi
  t0=$(date +%s)
  # Core.Tests is a plain runner exe: run the dll itself. Integration.Tests is xUnit: vstest, Docker tests off (selfcheck covers them).
  # Built into their normal bin folders: some tests find the repo relative to where the test dll sits.
  # A failing test does not fail this step (coverlet then exits 1): tests-core and tests-integration own test results. A missing report does.
  core=tests/Factory.Core.Tests/bin/Debug/net9.0; int=tests/Factory.Integration.Tests/bin/Debug/net9.0
  dotnet build tests/Factory.Core.Tests -c Debug "${bflags[@]}" || { echo "self-ratchet: Core.Tests did not build" >&2; exit 2; }
  "$coverlet" "$core/Factory.Core.Tests.dll" --target dotnet --targetargs "$core/Factory.Core.Tests.dll" \
    --format cobertura -o "$cov/core/" >/dev/null || echo "self-ratchet: warning: Core.Tests did not pass; coverage may be lower than usual (see tests-core)" >&2
  [ -s "$cov/core/coverage.cobertura.xml" ] || { echo "self-ratchet: no coverage report from Core.Tests" >&2; exit 2; }
  dotnet build tests/Factory.Integration.Tests -c Debug "${bflags[@]}" || { echo "self-ratchet: Integration.Tests did not build" >&2; exit 2; }
  "$coverlet" "$int/Factory.Integration.Tests.dll" --target dotnet \
    --targetargs "vstest $int/Factory.Integration.Tests.dll --TestCaseFilter:FullyQualifiedName!~Docker" \
    --format cobertura -o "$cov/int/" >/dev/null || echo "self-ratchet: warning: Integration.Tests did not pass; coverage may be lower than usual (see tests-integration)" >&2
  [ -s "$cov/int/coverage.cobertura.xml" ] || { echo "self-ratchet: no coverage report from Integration.Tests" >&2; exit 2; }
  echo "self-ratchet: coverage collected in $(( $(date +%s) - t0 )) s" >&2
fi
args=(self-ratchet --repo .)
[ -n "$cov" ] && args+=(--coverage "$cov")
exec dotnet run --project src/Factory.S2 -p:FactoryAnalyzers=false -v:q $nr -- "${args[@]}" ${pass[@]+"${pass[@]}"}
