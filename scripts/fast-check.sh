#!/usr/bin/env bash
# fast-check: the quick inner loop for agents and humans. Builds and tests the WORKING TREE (no commit, no
# container, no docker/podman, no model call). It is not a pass: selfcheck (committed, in a container) still is.
#
#   scripts/fast-check.sh                 files changed vs origin/main (committed, staged, unstaged, untracked)
#   scripts/fast-check.sh <path>...       a .csproj/.fsproj, a directory, or a source/test file
#
# Mapping (first match wins, per changed file):
#   src/Factory.Core/**, tests/Factory.Core.Tests/**   build Factory.Core + its dependents, run Core.Tests (runner; no filter)
#   src/Factory.{Harness,S2,Quality.FSharp}/**         build that project, run the matching Integration tests:
#                                                      --filter on the file's name (Foo.cs -> FullyQualifiedName~Foo)
#   tests/Factory.Integration.Tests/**                 build it, run the tests of the changed file(s); Fixtures/** run the whole project
#   anything else (docs, scripts, ...)                 nothing to build or test
# Tests that need docker/podman (names containing "Docker") are always skipped: selfcheck covers them.
# Slow by nature: Integration tests that run a real `git` (Git/*, Workspace/*, BaselineProbeSplit, AcceptanceBaseline)
# and the whole Integration project; a filter keeps those out unless the changed file is one of them.
# Exit: 0 pass, 1 a build or test failed, 2 could not run. Stops at the first failure.
set -u
cd "$(dirname "$0")/.." || exit 2
command -v dotnet >/dev/null || { echo "fast-check: dotnet is not on PATH" >&2; exit 2; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

core_tests=tests/Factory.Core.Tests/Factory.Core.Tests.fsproj
int_tests=tests/Factory.Integration.Tests/Factory.Integration.Tests.csproj
bflags=(-p:FactoryAnalyzers=false -v:q -nologo -clp:NoSummary)

if [ $# -gt 0 ]; then
  files=$(printf '%s\n' "$@")
else
  base=$(git rev-parse --verify --quiet origin/main) || base=$(git rev-parse --verify --quiet main) || { echo "fast-check: no origin/main to diff against; pass paths" >&2; exit 2; }
  files=$( { git diff --name-only "$base"...HEAD; git diff --name-only HEAD; git ls-files --others --exclude-standard; } | sort -u)
fi
# Normalise to repo-relative paths (an argument may be absolute or start with ./).
root=$(pwd)
files=$(printf '%s\n' "$files" | sed -e "s#^$root/##" -e 's#^\./##' | grep -v '^$')
[ -n "$files" ] || { echo "fast-check: nothing changed vs origin/main; nothing to check"; exit 0; }

do_core=0; do_int=0; int_all=0; builds=(); tokens=()
while IFS= read -r f; do
  case "$f" in
    src/Factory.Core|tests/Factory.Core.Tests|src/Factory.Core/*|tests/Factory.Core.Tests/*|*Factory.Core.fsproj|*Factory.Core.Tests.fsproj) do_core=1; builds+=(src/Factory.S2/Factory.S2.csproj) ;;
    src/Factory.Harness|src/Factory.Harness/*|src/Factory.S2|src/Factory.S2/*|src/Factory.Quality.FSharp|src/Factory.Quality.FSharp/*)
      do_int=1
      case "$f" in *.csproj|*.fsproj|*.props|packages.lock.json|*/packages.lock.json|*/) int_all=1 ;;
        *) if [ -f "$f" ]; then b=$(basename "$f"); b=${b%%.*}; tokens+=("$b"); else int_all=1; fi ;; esac ;;
    tests/Factory.Integration.Tests|tests/Factory.Integration.Tests/Fixtures/*|tests/fixtures/*|tests/Factory.Integration.Tests/*.csproj|tests/Factory.Integration.Tests/packages.lock.json) do_int=1; int_all=1 ;;
    tests/Factory.Integration.Tests/*.cs) do_int=1; b=$(basename "$f"); b=${b%%.*}; tokens+=("${b%Tests}") ;;
    Directory.Build.props|Directory.Packages.props) do_core=1; do_int=1; int_all=1 ;;
    *) ;;
  esac
done <<<"$files"
[ $do_core = 0 ] && [ $do_int = 0 ] && { echo "fast-check: no build or test project is affected by:"; printf '  %s\n' $files; exit 0; }

echo "fast-check: changed files:" >&2; printf '  %s\n' $files >&2
t_all=$(date +%s)
step() { # <label> <cmd...>
  local label=$1; shift; local t0; t0=$(date +%s)
  echo "fast-check: >>> $label" >&2; echo "fast-check:     $*" >&2
  "$@"; local rc=$?; echo "fast-check: <<< $label: $([ $rc = 0 ] && echo pass || echo FAIL) ($(( $(date +%s) - t0 )) s)" >&2
  [ $rc = 0 ] || { echo "fast-check: FAILED at: $label (stopped)" >&2; exit 1; }
}

if [ $do_core = 1 ]; then
  step "build Core tests (Factory.Core + tests)" dotnet build "$core_tests" "${bflags[@]}"
  step "build Factory.S2 (compiles every dependent of Core)" dotnet build src/Factory.S2/Factory.S2.csproj "${bflags[@]}"
  step "run Core tests (whole runner, no filter; pass lines hidden)" bash -c 'set -o pipefail; dotnet run --no-build --project "$1" | grep -v "^  pass  "' _ "$core_tests"
fi
if [ $do_int = 1 ]; then
  filter='FullyQualifiedName!~Docker'; desc="all non-Docker"
  if [ $int_all = 0 ] && [ ${#tokens[@]} -gt 0 ]; then
    # Keep a token only when some test file carries it; otherwise fall back to the whole project (say so).
    sel=(); for t in $(printf '%s\n' "${tokens[@]}" | sort -u); do
      if find tests/Factory.Integration.Tests -name '*.cs' -path '*Tests*' -iname "*$t*" -not -path '*/Fixtures/*' | grep -q .; then sel+=("FullyQualifiedName~$t")
      else echo "fast-check: no test file matches '$t'; running all non-Docker Integration tests" >&2; sel=(); break; fi
    done
    if [ ${#sel[@]} -gt 0 ]; then j=$(IFS='|'; echo "${sel[*]}"); filter="($j)&FullyQualifiedName!~Docker"; desc="$j"; fi
  fi
  [ "$desc" = "all non-Docker" ] && echo "fast-check: running ALL non-Docker Integration tests (slow: real git, many processes)" >&2
  step "test Integration ($desc)" dotnet test "$int_tests" "${bflags[@]}" --filter "$filter"
fi
echo "fast-check: PASS in $(( $(date +%s) - t_all )) s (working tree; not a selfcheck pass)" >&2
