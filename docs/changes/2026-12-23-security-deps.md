# Security: YamlDotNet and System.Text.Json patched

Date: 2026-12-23

## What changed

- YamlDotNet 18.1.0 to 18.1.2 (GHSA-r5w3-c3gf-w53h: recursive node hashing could exhaust the stack in `YamlStream.Load`).
- System.Text.Json is floored at 10.0.16 (GHSA-jhxf-6qff-p2jg and GHSA-mr7c-36pq-2g89, denial of service, fixed in 10.0.16). It comes in through the Agents and Extensions.AI packages, which still ask for 10.0.9, so `Factory.Harness` references it directly.
- `dotnet list package --vulnerable --include-transitive` is now clean for every project in the solution. Lock files updated.
- New `HostileYamlTests`: self-referencing anchors (as value, as mapping key, merge key) and 5000-deep nesting in registry work and requirement files give a problem line, not a crash.

## Why

Factory reads YAML that agents can write (registry work items, requirements, handover). We do not use `YamlStream` or the node model, so the advisory's code path is not reached, but the dependency is patched anyway and the behaviour is pinned by a test.
