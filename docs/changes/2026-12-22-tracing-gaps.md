# Tracing gaps closed

Date: 2026-12-22

## What changed

- A valid `TRACEPARENT` (and `TRACESTATE`) makes the run span a child of that trace; ledger rows carry the inherited `trace_id`. Invalid or missing values give a root span, never a failure.
- With Langfuse as the target, `task_passed` is also posted as a boolean score on the trace and task observation (`POST /api/public/scores`). Background, 3 second limit, one warning line on failure, no keys or URL printed. The span attribute and event stay.
- Deterministic checks (restore in the Docker sandbox, codegen, tests, acceptance, UX, token lint, p2p and the convention verify command) get `check <name>` spans with kind, name, pass/fail, exit code and duration. No command text or output.
- `doctor`: one note when tracing is off (exit code unchanged); when configured it tests the connection (Langfuse: read-only `GET /api/public/projects`; other OTLP: TCP connect) and reports ok, wrong keys or unreachable with the fix; partial `LANGFUSE_*` settings name the missing ones.
- An OTLP export error prints one warning per run.
- On Windows, `setup` prints the PowerShell form for the key variables.
- No new settings; keys stay environment variables.

## Why

Runs could not join an outer trace, `task_passed` was not a Langfuse score, checks were invisible in traces, and `doctor` could not tell a working setup from a broken one.

## Limits

- Not wrapped: quality-gate runners, UI/QA runners, codegen version probes, and restore outside the Docker sandbox.
- The scores and probe calls use Basic `public:secret`, like the span export; checked against the Langfuse API spec and a local fake server, not a live Langfuse.
