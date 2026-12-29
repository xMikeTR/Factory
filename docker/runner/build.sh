#!/usr/bin/env sh
# Builds the runner image. FACTORY_CONTAINER_ENGINE picks the engine (podman or docker; default docker, as before).
# DESIGNC_PYTHON is designc's python/ folder (the package registry checks import); default: the sibling checkout.
# On Windows, `factory-s2 setup --section sandbox` does this (and tests the result) without a shell.
# Behind a TLS re-signing proxy, put its root CA (.crt) in certs/ first (docs/sandbox.md).
set -eu
cd "$(dirname "$0")"
PY="${DESIGNC_PYTHON:-../../../../Designc/app/python}"

# Same hash as SandboxSetup.HashInputs (files sorted by path, "rel\0" + bytes without CR, skipping build/cache folders),
# so `factory-s2 setup` sees this image as current and rebuilds it only when an input (a cert included) changes.
sha256_hex() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum | cut -d' ' -f1
  elif command -v shasum >/dev/null 2>&1; then shasum -a 256 | cut -d' ' -f1
  elif command -v openssl >/dev/null 2>&1; then openssl dgst -sha256 | sed 's/^.*= *//'
  else echo "no sha256 tool (sha256sum, shasum or openssl) found" >&2; return 1
  fi
}

inputs_hash() {
  for d in "$@"; do
    (cd "$d" && find . -type f ! -path '*/node_modules/*' ! -path '*/__pycache__/*' ! -path '*/.venv/*' ! -path '*/.git/*' \
        ! -path '*/bin/*' ! -path '*/obj/*' ! -path '*/.pytest_cache/*' | sed 's|^\./||' | LC_ALL=C sort |
      while IFS= read -r f; do printf '%s\0' "$f"; tr -d '\r' < "$f"; done)
  done | sha256_hex
}

HASH="$(inputs_hash . ../../tools/pobserve-parser "$PY")" || HASH=""
case "$HASH" in
  *[!0-9a-f]*|"") echo "build.sh: could not compute the inputs hash for the factory.inputs label (got '$HASH'); install sha256sum, shasum or openssl" >&2; exit 1 ;;
esac
[ "${#HASH}" -eq 64 ] || { echo "build.sh: inputs hash is not 64 hex characters ('$HASH')" >&2; exit 1; }

"${FACTORY_CONTAINER_ENGINE:-docker}" build -t "${FACTORY_RUNNER_IMAGE:-factory-s2-runner:latest}" \
  --label "factory.inputs=$HASH" \
  --build-context pobserve-parser=../../tools/pobserve-parser \
  --build-context designc-python="$PY" "$@" .
