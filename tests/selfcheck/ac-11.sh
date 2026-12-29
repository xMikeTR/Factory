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
# A --from log that holds a failed build is incomplete: it must not pass, and must not replace the baseline.
{ w a.cs 1 ""; echo "/r/src/x.cs(1,1): error CS1002: ; expected [/r/src/App.csproj]"; echo "Build FAILED."; } > failed.log
cp scripts/warnings-baseline.json before.json
[ "$(run --from failed.log)" = 2 ] || fail "a --from log with a build error must exit 2"
[ "$(run --update --allow-raise --from failed.log)" = 2 ] || fail "--update must refuse a failed-build log"
cmp -s before.json scripts/warnings-baseline.json || fail "a failed-build log changed the baseline"
{ w a.cs 1 ""; echo "Build FAILED."; } > failed2.log
[ "$(run --from failed2.log)" = 2 ] || fail "a log with only 'Build FAILED.' must exit 2"

# a warning whose text quotes an error diagnostic is still a warning, not a build error
{ w a.cs 1 ""; w b.cs 2 ""; echo "/r/src/c.cs(3,5): warning CS8632: text quotes error CS1002: ; expected [/r/src/App.csproj]"; } > quote.log
[ "$(run --from quote.log)" = 1 ] || fail "a warning quoting 'error CS1002:' must count as a warning (exit 1), not a build error: $(cat err.txt)"
{ w a.cs 1 ""; echo "/r/src/c.cs(3,5): error CS1002: ; expected [/r/src/App.csproj]"; } > realerr.log
[ "$(run --from realerr.log)" = 2 ] || fail "a real error diagnostic must exit 2"
# the originless form (no file(l,c)), with leading whitespace, is an error too
{ w a.cs 1 ""; echo "  error MSB1009: Project file does not exist."; } > noorigin.log
[ "$(run --from noorigin.log)" = 2 ] || fail "an originless error diagnostic must exit 2: $(cat err.txt)"

# A relative --from is relative to the caller's directory, not the repository root.
mkdir -p sub; w a.cs 1 "" > sub/rel.log; { w a.cs 1 ""; w b.cs 2 ""; } > rel.log # the root has a different log of the same name
(cd sub && bash ../scripts/warnings-ratchet.sh --from rel.log > ../out.txt 2> ../err.txt); [ $? = 0 ] || fail "a relative --from must resolve from the caller's directory: $(cat err.txt)"

# A standalone build makes a temp log and removes it, on success and on failure; analyzers are forced on.
mkdir bin tmp; export TMPDIR="$d/tmp"
cat > bin/dotnet <<'S'
#!/usr/bin/env bash
echo "$@" > "$FAKE_ARGS"
[ -n "${FAKE_FAIL:-}" ] && { echo "Build FAILED."; exit 1; }
echo "/r/src/a.cs(1,5): warning CA1822: Member can be static [/r/src/App.csproj]"
S
chmod +x bin/dotnet
export FAKE_ARGS="$d/args.txt"
r=$(PATH="$d/bin:$PATH" FactoryAnalyzers=false bash scripts/warnings-ratchet.sh > out.txt 2> err.txt; echo $?)
[ "$r" = 0 ] || fail "a standalone build must pass: $(cat err.txt)"
grep -q -- '-p:FactoryAnalyzers=true' args.txt || fail "the ratchet build must enable the analyzers: $(cat args.txt)"
[ -z "$(ls tmp)" ] || fail "the temp log was left behind after a pass"
r=$(PATH="$d/bin:$PATH" FAKE_FAIL=1 bash scripts/warnings-ratchet.sh > out.txt 2> err.txt; echo $?)
[ "$r" = 2 ] || fail "a failed standalone build must exit 2"
[ -z "$(ls tmp)" ] || fail "the temp log was left behind after a failure"
unset TMPDIR

# selfcheck: a ratchet exit 2 is could_not_run (not fail), and a commit without the ratchet script gets no warnings stage.
sd=$(mktemp -d); trap 'rm -rf "$d" "$sd"' EXIT
fixture_repo "$sd"; use_fixture_stages; export SELFCHECK_CMD_RESTORE=''
export SELFCHECK_CMD_WARNINGS='exit 2'
( cd "$sd" && bash scripts/selfcheck.sh --local > rec.json 2>/dev/null; echo $? > rc.txt )
[ "$(cat "$sd/rc.txt")" = 2 ] || fail "a ratchet exit 2 must make selfcheck exit 2, got $(cat "$sd/rc.txt")"
[ "$(json "$sd/rec.json" "[s['outcome'] for s in d['stages'] if s['name']=='warnings'][0]")" = could_not_run ] || fail "warnings stage must be could_not_run"
unset SELFCHECK_CMD_WARNINGS
( cd "$sd" && bash scripts/selfcheck.sh --local > rec.json 2>/dev/null; echo $? > rc.txt )
[ "$(cat "$sd/rc.txt")" = 0 ] || fail "a commit before the ratchet must still pass, got $(cat "$sd/rc.txt")"
[ "$(json "$sd/rec.json" "[s['name'] for s in d['stages'] if s['name']=='warnings']")" = "[]" ] || fail "no warnings stage for a pre-ratchet commit"
# a baseline without its script is a broken commit: the stage is kept and cannot run
rm "$sd/scripts/warnings-ratchet.sh" 2>/dev/null; echo '{"rules":{},"projects":{}}' > "$sd/scripts/warnings-baseline.json"
( cd "$sd" && git add -A >/dev/null && git -c user.email=a@b -c user.name=t commit -qm base-no-script && bash scripts/selfcheck.sh --local > rec.json 2>/dev/null; echo $? > rc.txt )
[ "$(json "$sd/rec.json" "[s['outcome'] for s in d['stages'] if s['name']=='warnings']")" = "['could_not_run']" ] || fail "baseline without script must record warnings as could_not_run"
echo "ok AC-11"
