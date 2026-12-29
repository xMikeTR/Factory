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
cd "$(dirname "$0")/.." || exit 2
update=0; allow=0; nr=""; from=""
while [ $# -gt 0 ]; do
  case "$1" in
    --update) update=1 ;; --allow-raise) allow=1 ;; --no-restore) nr="--no-restore" ;;
    --from) from="${2:-}"; shift ;;
    *) echo "warnings-ratchet: unknown argument: $1" >&2; exit 2 ;;
  esac; shift
done
log="$from"
if [ -z "$log" ]; then
  log=$(mktemp "${TMPDIR:-/tmp}/warnings.XXXXXX.log")
  # Clean build so every project reports its warnings; -v:q keeps warnings and errors.
  dotnet build Factory.sln $nr --no-incremental -v:q -nologo -clp:NoSummary > "$log" 2>&1
  if grep -qE ' error [A-Za-z]+[0-9]+:' "$log"; then grep -E ' error [A-Za-z]+[0-9]+:' "$log" | head -5 >&2; echo "warnings-ratchet: the build has errors" >&2; exit 2; fi
fi
exec python3 - "$log" "$update" "$allow" <<'PY'
import json, os, re, sys, collections
log, update, allow = sys.argv[1], sys.argv[2] == "1", sys.argv[3] == "1"
base_path = "scripts/warnings-baseline.json"
# "path(line,col): warning ID: text [/abs/Project.csproj]": the same warning repeats per target and per solution pass, so dedupe.
rx = re.compile(r"^(?P<loc>\S.*?\(\d+,\d+\)): warning (?P<id>[A-Za-z]+\d+): .*\[(?P<proj>[^\]]+)\]\s*$")
seen = set()
rules, projects = collections.Counter(), collections.defaultdict(collections.Counter)
for line in open(log, encoding="utf-8", errors="replace"):
    m = rx.match(line.rstrip("\n"))
    if not m: continue
    key = (m["loc"], m["id"], m["proj"], line.split(": warning ", 1)[1])
    if key in seen: continue
    seen.add(key)
    proj = os.path.splitext(os.path.basename(m["proj"]))[0]
    rules[m["id"]] += 1; projects[proj][m["id"]] += 1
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
