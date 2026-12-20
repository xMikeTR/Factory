# Base image digests

The runner image (`factory-s2-runner:latest`) is built on your machine, so it is not pinned. Its three base
images in `docker/runner/Dockerfile` are, as `name:tag@sha256:...`. The tag tells you the version; the digest
is what Docker actually pulls, so a moved or poisoned tag cannot change what you build.

To bump one:

1. `docker buildx imagetools inspect <name>:<tag>` and copy the top-level `Digest:` line (the multi-arch index, not one platform).
2. Put it after the tag in the `FROM` or `COPY --from=` line.
3. Rebuild with `docker/runner/build.sh` and run the Docker-gated tests (`FACTORY_TEST_DOCKER=1`).

Any image named in a repo's `qa-env.yaml` must already be pinned by digest (`QaEnvFile` refuses a bare tag).

## NuGet packages and the cache

- Every project commits a `packages.lock.json` (`Directory.Build.props`). After changing a dependency, run `dotnet restore --force-evaluate` and commit the lock files. A restore with `CI=true`, and the selfcheck restore (`--locked-mode`), fails if a package differs from the lock.
- The shared NuGet cache (`~/.cache/factory-s2/nuget`) is writable only in the restore window container. The team container, which runs agent code, mounts it read-only (`:ro`).
