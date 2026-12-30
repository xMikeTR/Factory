#!/usr/bin/env bash
# Installs a `factory-s2` command: a small wrapper that runs this clone from source,
# so `git pull` updates it. Usage: bash scripts/install.sh [--bin-dir <dir>]
set -euo pipefail

bin_dir="${XDG_BIN_HOME:-$HOME/.local/bin}"
while [ $# -gt 0 ]; do
  case "$1" in
    --bin-dir) [ $# -ge 2 ] || { echo "error: --bin-dir needs a directory" >&2; exit 2; }; bin_dir="$2"; shift 2 ;;
    -h|--help) echo "usage: bash scripts/install.sh [--bin-dir <dir>]   (default: \$XDG_BIN_HOME, else ~/.local/bin)"; exit 0 ;;
    *) echo "error: unknown argument: $1" >&2; exit 2 ;;
  esac
done

if ! command -v dotnet >/dev/null 2>&1; then
  echo "error: 'dotnet' is not on your PATH. Install the .NET 9 SDK (https://dot.net), open a new shell, and run this again." >&2
  exit 1
fi

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$repo/src/Factory.S2"
[ -d "$project" ] || { echo "error: $project not found; run this from a factory-s2 clone." >&2; exit 1; }

mkdir -p "$bin_dir"
bin_dir="$(cd "$bin_dir" && pwd)"
target="$bin_dir/factory-s2"
[ -e "$target" ] && echo "replacing existing $target"

printf '#!/usr/bin/env bash\nexec dotnet run --project %q -- "$@"\n' "$project" > "$target"
chmod +x "$target"
echo "installed $target -> $project"
# the short name: `factory` does the same as `factory-s2`
short="$bin_dir/factory"
cp "$target" "$short" && chmod +x "$short"
echo "installed $short (same command, shorter name)"

case ":$PATH:" in
  *":$bin_dir:"*) ;;
  *) echo
     echo "$bin_dir is not on your PATH. Add this line to ~/.profile, then open a new shell:"
     echo "  export PATH=\"$bin_dir:\$PATH\"" ;;
esac

echo
echo "Next: factory setup"
