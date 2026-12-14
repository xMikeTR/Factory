#!/usr/bin/env sh
# Builds the runner image. FACTORY_CONTAINER_ENGINE picks the engine (podman or docker; default docker, as before).
# DESIGNC_PYTHON is designc's python/ folder (the package registry checks import); default: the sibling checkout.
# On Windows, `factory-s2 setup --section sandbox` does this (and tests the result) without a shell.
set -eu
cd "$(dirname "$0")"
"${FACTORY_CONTAINER_ENGINE:-docker}" build -t "${FACTORY_RUNNER_IMAGE:-factory-s2-runner:latest}" --build-context pobserve-parser=../../tools/pobserve-parser \
  --build-context designc-python="${DESIGNC_PYTHON:-../../../../Designc/app/python}" "$@" .
