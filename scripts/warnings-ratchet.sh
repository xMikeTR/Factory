#!/usr/bin/env bash
# Warning ratchet for the .NET analyzers (docs/analyzers.md).
#   scripts/warnings-ratchet.sh                check: build with analyzers, fail when a rule's count rises
#   scripts/warnings-ratchet.sh --update       lower the baseline after fixes (refuses to raise a count)
#   scripts/warnings-ratchet.sh --update --allow-raise   rewrite the baseline as it is now (first run, or an agreed raise)
#   scripts/warnings-ratchet.sh --no-restore   pass --no-restore to dotnet (selfcheck container, no network)
#   scripts/warnings-ratchet.sh --from <log>   count an existing build log instead of building
# Baseline: scripts/warnings-baseline.json = {"rules": {"CA1822": 12, ...}, "projects": {"Factory.S2": {"CA1822": 3, ...}}}
# Exit 0 pass, 1 a count rose (or a baseline update would raise one), 2 could not run.
set -u
orig="$PWD"
cd "$(dirname "$0")/.." || exit 2
update=0; allow=0; nr=""; from=""
while [ $# -gt 0 ]; do
  case "$1" in
    --update) update=1 ;; --allow-raise) allow=1 ;; --no-restore) nr="--no-restore" ;;
    --from) [ $# -ge 2 ] || { echo "warnings-ratchet: --from needs a log path" >&2; exit 2; }; from="$2"; shift ;;
    *) echo "warnings-ratchet: unknown argument: $1" >&2; exit 2 ;;
  esac; shift
done
log="$from"; made=""; build_rc=""
case "$log" in ""|/*) ;; *) log="$orig/$log" ;; esac # a relative --from is relative to where the caller stood
if [ -z "$log" ]; then
  log=$(mktemp "${TMPDIR:-/tmp}/warnings.XXXXXX.log"); made="$log"
  trap '[ -n "$made" ] && rm -f "$made"' EXIT
  # Clean build so every project reports its warnings; -v:q keeps warnings and errors.
  # FactoryAnalyzers=true is explicit so a caller's FactoryAnalyzers=false cannot turn the analyzers off here.
  dotnet build Factory.sln $nr -p:FactoryAnalyzers=true --no-incremental -v:q -nologo -clp:NoSummary > "$log" 2>&1
  rc=$?
  build_rc=$rc
fi
[ -r "$log" ] || { echo "warnings-ratchet: cannot read the build log: $log" >&2; exit 2; }
python3 - "$log" "$update" "$allow" "$build_rc" <<'PY'
import json, os, re, sys, collections
log, update, allow, build_rc = sys.argv[1], sys.argv[2] == "1", sys.argv[3] == "1", sys.argv[4]
# Build errors first. A diagnostic is "origin: SEVERITY ID: text" (origin = "file(l,c)" or a project) or originless,
# "  error MSB1234: text". The severity field decides, so a warning whose text quotes "error CS1002:" stays a warning.
# A log from a failed build is incomplete (also via --from); a build that failed without any error line must not read as "no warnings".
sev_rx = re.compile(r"^(?:\s*|(?P<origin>\S.*?): )(?P<sev>warning|error) [A-Za-z]+\d+: ")
errors, failed = [], False
for line in open(log, encoding="utf-8", errors="replace"):
    line = line.rstrip("\n")
    if line.startswith("Build FAILED."): failed = True
    m = sev_rx.match(line)
    if m and m["sev"] == "error": errors.append(line)
if errors or failed:
    print("\n".join(errors[:5]), file=sys.stderr); print("warnings-ratchet: the build has errors", file=sys.stderr); sys.exit(2)
if build_rc not in ("", "0"):
    print("".join(open(log, encoding="utf-8", errors="replace").readlines()[-5:]), file=sys.stderr)
    print(f"warnings-ratchet: dotnet build exited {build_rc}", file=sys.stderr); sys.exit(2)
base_path = "scripts/warnings-baseline.json"
# "path(line,col): warning ID: text [/abs/Project.csproj]" (project-level ones have no (line,col); multi-target
# projects end "[/abs/Project.csproj::TargetFramework=net9.0]"). The same warning repeats per target framework and per
# solution pass, so the target is dropped from the project and the repeats are de-duplicated.
rx = re.compile(r"^(?P<loc>\S.*?): warning (?P<id>[A-Za-z]+\d+): (?P<msg>.*?)(?: \[(?P<proj>[^\]]+)\])?\s*$")
any_warning = re.compile(r": warning [A-Za-z]+\d+: ")
seen, unparsed = set(), []
rules, projects = collections.Counter(), collections.defaultdict(collections.Counter)
for line in open(log, encoding="utf-8", errors="replace"):
    line = line.rstrip("\n")
    m = rx.match(line)
    if not m:
        if any_warning.search(line): unparsed.append(line)
        continue
    projpath = (m["proj"] or "(none)").split("::", 1)[0]
    key = (m["loc"], m["id"], projpath, m["msg"])
    if key in seen: continue
    seen.add(key)
    proj = os.path.splitext(os.path.basename(projpath))[0]
    rules[m["id"]] += 1; projects[proj][m["id"]] += 1
if unparsed:
    print("warnings-ratchet: could not parse these warning lines (they would be left out of the count):\n  " + "\n  ".join(unparsed[:5]), file=sys.stderr); sys.exit(2)
now = {"rules": dict(sorted(rules.items())), "projects": {p: dict(sorted(c.items())) for p, c in sorted(projects.items())}}
base = json.load(open(base_path)) if os.path.exists(base_path) else None

def rises(old, new):
    out = []
    for r, n in new["rules"].items():
        if n > old["rules"].get(r, 0): out.append(f"{r}: {old['rules'].get(r, 0)} -> {n}")
    for p, c in new["projects"].items():
        for r, n in c.items():
            if n > old["projects"].get(p, {}).get(r, 0) and r not in [x.split(":")[0] for x in out]:
                out.append(f"{p} {r}: {old['projects'].get(p, {}).get(r, 0)} -> {n}")
    return out

def write(d): open(base_path, "w").write(json.dumps(d, indent=1) + "\n")
total = sum(now["rules"].values())
# No warnings at all against a baseline full of them means the analyzers did not run or the log is not a build log.
if total == 0 and base is not None and sum(base["rules"].values()) > 0 and not allow:
    print("warnings-ratchet: the log holds no warnings but the baseline has " + str(sum(base["rules"].values())) + "; analyzers off or wrong log? (--update --allow-raise to accept)", file=sys.stderr); sys.exit(2)
if update:
    if base is not None and not allow:
        r = rises(base, now)
        if r: print("warnings-ratchet: refusing to raise the baseline:\n  " + "\n  ".join(r) + "\n(use --allow-raise for an agreed raise)", file=sys.stderr); sys.exit(1)
    write(now); print(f"warnings-ratchet: baseline written ({total} warnings, {len(now['rules'])} rules)"); sys.exit(0)
if base is None: print("warnings-ratchet: no baseline; run with --update --allow-raise", file=sys.stderr); sys.exit(2)
r = rises(base, now)
if r:
    print("warnings-ratchet: FAIL, new analyzer warnings (fix them; do not raise the baseline):\n  " + "\n  ".join(r)); sys.exit(1)
lower = sum(base["rules"].values()) - total
print(f"warnings-ratchet: pass ({total} warnings, baseline {sum(base['rules'].values())})" + (f"; {lower} fewer than the baseline, run --update to lock that in" if lower > 0 else ""))
PY
exit $?
