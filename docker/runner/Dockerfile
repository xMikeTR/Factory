# factory-s2-runner: where agent and verify commands run (DockerSandbox).
# Base images are pinned by digest (tag kept so the version reads). To bump one, see docs/image-digests.md.
# .NET 9 SDK, the P toolchain (decision checks), a JDK and PObserve (`pobserve-check`, logs
# against P specs). No secrets are baked in or passed at run time; the container runs as the
# host user with --network none apart from the restore window.
# Build with build.sh: it passes tools/pobserve-parser as the `pobserve-parser` build context.

# The PObserve CLI is not published; build it from P at a pinned commit.
FROM docker.io/library/gradle:8.5-jdk17@sha256:7704366590930c03de7e514008ba3d7b7031b92591bd5a74fae79c16f3a17726 AS pobserve
# Corporate proxy CAs (TLS re-signing, e.g. Zscaler): any .crt in certs/ is trusted by this stage. Empty folder: no-op. See docs/sandbox.md.
# Only *.crt reaches the image: docker/runner/.dockerignore keeps a stray key or .pfx in certs/ out of the build context.
COPY certs/ /usr/local/share/ca-certificates/
# This Temurin JDK keeps its own cacerts and has no ca-certificates-java hook, so import each cert there too.
RUN set -e; update-ca-certificates; \
    for f in /usr/local/share/ca-certificates/*.crt; do \
      [ -e "$f" ] || continue; \
      keytool -importcert -cacerts -noprompt -storepass changeit -alias "$(basename "$f" .crt)" -file "$f" || exit 1; \
    done
ARG P_COMMIT=260da928f67569ca7a8c0039a02d0bad7cde6096
RUN git clone --filter=blob:none --no-checkout https://github.com/p-org/P.git /src \
 && git -C /src sparse-checkout set Src/PObserve/PObserve \
 && git -C /src checkout --quiet ${P_COMMIT}
WORKDIR /src/Src/PObserve/PObserve
RUN gradle shadowJar -x check --no-daemon --quiet \
 && cp build/libs/PObserve-*.jar /PObserve.jar

FROM mcr.microsoft.com/dotnet/sdk:9.0@sha256:1dfdb27e9c2c345cb598925ccf6b13719ecfebea8467bd4745c23a3c108cdf84

# Corporate proxy CAs (TLS re-signing, e.g. Zscaler): any .crt in certs/ is trusted by this stage. Empty folder: no-op. See docs/sandbox.md.
# Only *.crt reaches the image: docker/runner/.dockerignore keeps a stray key or .pfx in certs/ out of the build context.
COPY certs/ /usr/local/share/ca-certificates/
RUN update-ca-certificates
# The apt JDK reads the system store; node and pip need pointing at it.
ENV NODE_EXTRA_CA_CERTS=/etc/ssl/certs/ca-certificates.crt \
    PIP_CERT=/etc/ssl/certs/ca-certificates.crt

RUN apt-get update \
 && apt-get install -y --no-install-recommends openjdk-17-jdk-headless procps python3 python3-venv \
 && rm -rf /var/lib/apt/lists/*

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_ROLL_FORWARD=Major \
    PATH="/opt/dotnet-tools:${PATH}"

ARG P_VERSION=3.1.0
RUN dotnet tool install P --tool-path /opt/dotnet-tools ${P_VERSION:+--version $P_VERSION} \
 && chmod -R a+rX /opt/dotnet-tools \
 && p --version

# Mutation testing for C# (strand 4). Pinned: 5.0.0 needs a newer SDK than 9. Runs offline in verify; baked in.
ARG STRYKER_VERSION=4.16.0
RUN dotnet tool install dotnet-stryker --tool-path /opt/dotnet-tools ${STRYKER_VERSION:+--version $STRYKER_VERSION} \
 && chmod -R a+rX /opt/dotnet-tools \
 && dotnet-stryker --help >/dev/null

# Line coverage for CRAP (quality.coverage): coverlet.console runs the test project's dll, offline.
RUN dotnet tool install coverlet.console --tool-path /opt/dotnet-tools --version 10.1.0 \
 && chmod -R a+rX /opt/dotnet-tools

# `p compile` emits net8.0 projects. Without the .NET 8 packs the build fetches them from
# nuget.org, which verify commands cannot reach (--network none). Bake them in, at the versions this
# SDK asks for: copying them from the sdk:8.0 image broke whenever either base image moved.
COPY net8-packs.py /tmp/net8-packs.py
RUN python3 /tmp/net8-packs.py && rm /tmp/net8-packs.py

# The restore window's only package source (RestoreGate passes --configfile and pins
# RestoreSources too): a repo's nuget.config, or one an agent writes, never chooses where
# packages come from while the container has network.
RUN mkdir -p /etc/factory && printf '%s\n' '<?xml version="1.0" encoding="utf-8"?>' '<configuration>' '  <packageSources>' \
      '    <clear />' '    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />' \
      '  </packageSources>' '</configuration>' > /etc/factory/nuget.config \
 && chmod a+r /etc/factory/nuget.config

# Node for TypeScript targets (strand 5): `npm ci --ignore-scripts` runs in the restore window only, against
# the registry fixed below (RestoreGate passes --userconfig); eslint measures complexity; dependency-cruiser reads TS imports for quality.forbid; Playwright's browsers
# are baked in at one version, so QA runs offline and a repo's @playwright/test must match it.
COPY --from=docker.io/library/node:22-bookworm-slim@sha256:c88745c2d38bc82ba20d2bdfdb18423b1d2b8968dbcfc6dbae140044ed14b31e /usr/local/ /usr/local/
ARG PLAYWRIGHT_VERSION=1.49.1
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/playwright
RUN npm install -g eslint@9 dependency-cruiser@16 typescript@5 playwright@${PLAYWRIGHT_VERSION} \
 && npx --no-install playwright install --with-deps chromium \
 && chmod -R a+rX /opt/playwright \
 && rm -rf /var/lib/apt/lists/*
# The implementer's browser self-check tool (ScopedWorkspace.PlaywrightCli runs `playwright-cli <subcommand>`).
RUN npm install -g @playwright/cli@0.1.22
# The CLI wants the 'chrome' channel by default; point it at the image's own chromium, headless, no sandbox (the container is the sandbox).
RUN ln -s "$(ls -d /opt/playwright/chromium-*/chrome-linux/chrome)" /opt/playwright/chromium-bin
ENV PLAYWRIGHT_MCP_EXECUTABLE_PATH=/opt/playwright/chromium-bin PLAYWRIGHT_MCP_BROWSER=chromium PLAYWRIGHT_MCP_NO_SANDBOX=1 PLAYWRIGHT_MCP_HEADLESS=1 PLAYWRIGHT_MCP_OUTPUT_DIR=/tmp/playwright-cli
# The image declares its own browser for every command run in it (task checks, agent commands, UI stages): a vitest or Playwright config reads CHROME_PATH.
ENV CHROME_PATH=/opt/playwright/chromium-bin
COPY eslint/eslint.config.mjs /opt/factory/eslint/eslint.config.mjs
RUN cd /opt/factory/eslint && npm install --no-save --ignore-scripts typescript-eslint@8 typescript@5 eslint@9 \
 && chmod -R a+rX /opt/factory
# Token lint: raw values are banned where a design token belongs (FACTORY_TOKEN_LINT_CMD points stylelint at this config).
COPY stylelint/stylelint.config.json /opt/factory/stylelint/stylelint.config.json
RUN cd /opt/factory/stylelint && npm install --no-save --ignore-scripts stylelint@16 postcss-scss@4 stylelint-declaration-strict-value@1 \
 && chmod -R a+rX /opt/factory
RUN printf '%s\n' 'registry=https://registry.npmjs.org/' 'ignore-scripts=true' 'audit=false' 'fund=false' > /etc/factory/npmrc \
 && chmod a+r /etc/factory/npmrc

# Registry python checks and designc's Python-side commands (`record`, `work`, `verify-ledger`).
# designc's python package comes in as the `designc-python` build context (build.sh); python3 on PATH is a
# venv holding it and PyYAML, so a check never needs the registry's own .venv, whose python is the host's.
# The model parser now lives in Node (designc-core), which is NOT in this image, so registry checks that
# need the parsed model cannot run here.
COPY --from=designc-python pyproject.toml /tmp/designc-src/pyproject.toml
COPY --from=designc-python designc /tmp/designc-src/designc
RUN python3 -m venv /opt/designc \
 && /opt/designc/bin/pip install --no-cache-dir /tmp/designc-src \
 && rm -rf /tmp/designc-src \
 && chmod -R a+rX /opt/designc \
 && /opt/designc/bin/python3 -c "import yaml; from designc import registry, ledger"
ENV PATH="/opt/designc/bin:${PATH}"

COPY --from=pobserve /PObserve.jar /opt/pobserve/PObserve.jar
COPY --from=pobserve-parser src/ /opt/pobserve/parser/
COPY --from=pobserve-parser pobserve-check /usr/local/bin/pobserve-check
RUN chmod -R a+rX /opt/pobserve && chmod a+rx /usr/local/bin/pobserve-check

# C# contract codegen (X2): NSwag turns the pinned OpenAPI files into DTOs, server interfaces and clients, offline, in the codegen phase.
# The number must equal Codegen.nswagVersion (src/Factory.Core/Codegen.fs); a test compares them. Before the dotnet-affected layer so that one stays last.
ARG NSWAG_VERSION=14.2.0
RUN dotnet tool install NSwag.ConsoleCore --tool-path /opt/dotnet-tools --version ${NSWAG_VERSION} \
 && chmod -R a+rX /opt/dotnet-tools \
 && nswag version

# TypeScript contract types (X3): openapi-typescript writes the schema types for each pinned OpenAPI file, offline, in the codegen phase.
# The number must equal Codegen.openapiTypescriptVersion (src/Factory.Core/Codegen.fs); a test compares them. The thin client is rendered by the Factory itself (no runtime dependency).
ARG OPENAPI_TYPESCRIPT_VERSION=7.4.4
RUN npm install -g openapi-typescript@${OPENAPI_TYPESCRIPT_VERSION} && openapi-typescript --version

# Affected-only P2P (F5): which test projects a task's change reaches (`dotnet-affected --from <integration branch> --format json --dry-run`).
# Pinned at 7.0.1 (net8+, checked 17 Nov 2026). Last in the file so the layers above stay cached; same --tool-path as the tools above.
# Needs git, which the SDK image carries. Vitest is not baked in: `vitest related` runs from the repo's own devDependency.
ARG DOTNET_AFFECTED_VERSION=7.0.1
RUN dotnet tool install dotnet-affected --tool-path /opt/dotnet-tools --version ${DOTNET_AFFECTED_VERSION} \
 && chmod -R a+rX /opt/dotnet-tools \
 && dotnet-affected --help >/dev/null \
 && git --version

WORKDIR /work
CMD ["sleep", "infinity"]
