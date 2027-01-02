# Retry and timeout proved in code (Slice 3a)

Date: 2027-01-02

## What changed

- designc may add `property_tests` entries for an arrow: `{element, property: retry, operation, rel: {from, to}, retries: N}` and `{element, property: timeout, operation, rel: {from, to}, timeout_ms: T}`. It does so only when the arrow carries `d.exercised.by` (an API scenario served by the source element). `PropertyTest` gains `Rel`, `Retries` and `TimeoutMs` (frozen JSON: `rel`, `retries`, `timeoutMs`, written only when set).
- The reader accepts `retry` and `timeout` next to `idempotent`, checks both ends of `rel` against `elements.json`, needs a whole number, and now treats an entry as a duplicate only when element, property, operation and arrow all match. It lives in `DesigncHandoverReader.PropertyTests.cs`.
- `Core/UpstreamProofs.fs` (pure) plans and renders `generated/contracts/properties/<element>/UpstreamTests.cs` plus `UpstreamRuntime.g.cs` (and the shared `PropertyRuntime.g.cs`). The runtime is a fake upstream on a loopback `TcpListener` (no new package).
  - retry: the fake always answers 503; each distinct request (method, path, query, body) must arrive exactly 1 + N times (once for `d.retry none`).
  - timeout: the fake accepts and never answers; the caller must drop the first attempt between 0.8 T and 1.5 T + 500 ms.
  - The result text says backoff shape and jitter are not proved.
- New optional interface `Contracts.Properties.IUpstreamAdapter { Task<HttpClient> StartAsync(IReadOnlyDictionary<string, Uri> upstreams); }`, keys are the destination's elements.json id. `IScenarioAdapter` is unchanged, so existing adapters compile as before.
- `could_not_run` (never a pass): no `IUpstreamAdapter` (the reason names it), no request reached the fake, an async or event arrow (skipped in the ledger with the reason), a timeout above 30 s (skipped with the reason).
- Same ledger row and registry event as the idempotent proof (`property_check`, `check` with `proof: code`), now with `rel: {from, to}` and a `note` for what is not proved. `ApiScenarioCheck` hands the reading of results to `Verify/PropertyOutcome.cs`.

## Compatibility

A handover without these entries reads, generates and briefs as before. `PropertyTest` has three new fields; tests that build it positionally take them. Merge this before the designc change that emits the entries: an older Factory ignores `retry` and `timeout` entries (an older reader skips unknown properties).

## Limits

- The entry names the operation, not the scenario, so when two bound scenarios exercise one operation the first that reaches the destination is used.
- Identical requests from one scenario (two order lines for one SKU) are counted as one request, so the proof can read them as retries. Use a scenario that makes a single call.
- The timeout lower bound is measured from at most 100 ms before the request reached the fake, because the caller's clock starts before its connection is accepted. Work the service does before the call can hide a timeout that is up to that much too short.
- A retry or timeout proof runs after the scenario adapter starts; traffic the service sends while starting is discarded. A scenario still running after 90 s is could not run.
- A repo that runs the unfiltered `dotnet test` suite with an adapter lacking `IUpstreamAdapter` sees the generated test fail there; the dedicated check reports it as could not run.
