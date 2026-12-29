#!/usr/bin/env bash
# AC-11: the warnings ratchet cannot pass when it should fail. Driven with --from logs, so no .NET build is needed.
. "$(dirname "$0")/lib.sh"
d=$(mktemp -d); trap 'rm -rf "$d"' EXIT
mkdir -p "$d/scripts"; cp "$SCRIPT_DIR/warnings-ratchet.sh" "$d/scripts/"
cat > "$d/scripts/warnings-baseline.json" <<'J'
{"rules": {"CA1822": 2}, "projects": {"App": {"CA1822": 2}}}
J
cd "$d"
w() { echo "/r/src/$1($2,5): warning CA1822: Member can be static [/r/src/App.csproj$3]"; }
run() { bash scripts/warnings-ratchet.sh "$@" > out.txt 2> err.txt; echo $?; }

{ w a.cs 1 ""; w b.cs 2 ""; } > same.log
[ "$(run --from same.log)" = 0 ] || fail "baseline-equal log must pass"
{ w a.cs 1 ""; w b.cs 2 ""; w c.cs 3 ""; } > rise.log
[ "$(run --from rise.log)" = 1 ] || fail "a raised count must fail"
# the same warning from two target frameworks counts once, so a log with both passes
{ w a.cs 1 "::TargetFramework=net8.0"; w a.cs 1 "::TargetFramework=net9.0"; w b.cs 2 "::TargetFramework=net9.0"; } > tfm.log
[ "$(run --from tfm.log)" = 0 ] || fail "per-target duplicates must be de-duplicated"
# a warning line the parser cannot read must not be dropped silently
{ w a.cs 1 ""; echo " : warning CA1822: starts with a space [/r/App.csproj]"; } > odd.log
[ "$(run --from odd.log)" = 2 ] || fail "an unparsable warning line must exit 2: $(cat err.txt)"
# project-level warnings (no line/col) are counted, so one more than the baseline fails
{ w a.cs 1 ""; w b.cs 2 ""; echo "/r/src/App.csproj : warning NU1903: Package 'x' has a known vulnerability [/r/src/App.csproj]"; } > proj.log
[ "$(run --from proj.log)" = 1 ] || fail "a project-level warning must be counted: $(cat out.txt)"
# an empty or unrelated log is not "zero warnings"
: > empty.log
[ "$(run --from empty.log)" = 2 ] || fail "a log without warnings against a non-empty baseline must exit 2"
[ "$(run --from missing.log)" = 2 ] || fail "a missing log must exit 2"
[ "$(run --from)" = 2 ] || fail "--from without a path must exit 2"
# --update lowers, and refuses to raise
w a.cs 1 "" > low.log
[ "$(run --update --from low.log)" = 0 ] || fail "--update must lower"
[ "$(python3 -c "import json; print(json.load(open('scripts/warnings-baseline.json'))['rules']['CA1822'])")" = 1 ] || fail "baseline not lowered"
[ "$(run --update --from rise.log)" = 1 ] || fail "--update must refuse a raise"
echo "ok AC-11"
