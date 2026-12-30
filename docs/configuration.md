# Configuration reference

Everything `factory-s2 setup` writes, and the settings it does not ask about. Back to the [README](../README.md).

## Configure a real run

The reference for what `factory-s2 setup` writes. A real run needs a model. Pick one provider:

| Provider | Set | Notes |
|---|---|---|
| Any OpenAI-compatible gateway | `FACTORY_GATEWAY_URL=https://<gateway>/v1`, `FACTORY_GATEWAY_KEY`, and `FACTORY_MODEL_FRONTIER`, `_STANDARD`, `_SMALL` (aliases) | The default. `FACTORY_GATEWAY_TIMEOUT_SEC` (default 100) is how long one model call may take; raise it for a slow local model such as Ollama on CPU. A configured reviewer inherits it unless `FACTORY_REVIEWER_GATEWAY_TIMEOUT_SEC` is set |
| Anthropic (native client) | `FACTORY_PROVIDER=anthropic`, `ANTHROPIC_API_KEY` | Public API unless `FACTORY_GATEWAY_URL` is set. Models default to `claude-opus-5-5`, `claude-sonnet-5-5`, `claude-haiku-4-5` |
| Claude on Vertex AI | `FACTORY_PROVIDER=vertex`, `FACTORY_VERTEX_PROJECT`, optional `FACTORY_VERTEX_REGION` (default `global`) | gcloud Application Default Credentials: no key, no gateway. `claude-*` models use the Anthropic client; others (e.g. `google/gemini-2.5-pro`) use Vertex's OpenAI-compatible endpoint, so the reviewer can be a Gemini on the same login |
| Claude subscription (local `claude` CLI) | `FACTORY_PROVIDER=claude-code`, then `claude login` once | No key, no gateway. Each model call is one `claude -p` process with its own tools off; the factory's tools are offered as text and parsed back from a JSON reply. `ANTHROPIC_API_KEY` is removed from the child so it cannot override the login. The call also passes `--strict-mcp-config` and `--safe-mode`, so your own MCP servers, plugins, hooks and CLAUDE.md are not loaded into every call (an older CLI without them fails with a message naming the flag; run `claude update`). A reply that offered tools but called none is logged as a `model_text` row (first 500 characters) in the run ledger. If the model answers with XML-style calls (`<invoke name=..><parameter name=..>`) instead of the JSON, they are read too (JSON wins; only offered tools; a call quoted in a ``` fence within other text (a reply that is only one fenced block gets the retry instead), followed by prose, or with a value that contains tag text is not run), and a reply that tried to call a tool but cannot be read gets one corrective retry (logged as a `model_text` row, outcome `unreadable`). It is the same Claude family, so the reviewer needs `FACTORY_REVIEWER_SAME_FAMILY=allow` with dry-run merges |

**Reviewer and QA run on a different model family.** Set `FACTORY_REVIEWER_PROVIDER` / `_GATEWAY_URL` / `_GATEWAY_KEY` / `_MODEL_*`, and declare `FACTORY_MODEL_FAMILY` and `FACTORY_REVIEWER_MODEL_FAMILY` (on Vertex a `gemini*` or `google/*` model is family `google` and `claude*` is `anthropic` without declaring; a declared family wins); start-up refuses otherwise. With one provider only, set `FACTORY_REVIEWER_SAME_FAMILY=allow`: dry-run merges only (not `--github`), and those reviews are stamped same-family. To keep a real registry host for approval while code PRs stay local, set `FACTORY_CODE_PRS=local` (`host` is the default): `--github`/`--azdo` then only reads registry approval, code PRs are dry-run under `.factory/runs/<id>/`, and the same rule applies unchanged. `config show` and `doctor` print the value and its source.

## Per-task model routing (Vertex and ADC only)

`FACTORY_ROUTING=catalog` turns it on (default `env`: the `FACTORY_MODEL_*` variables above, unchanged).

- **Catalog:** `catalog/models.yaml` (override with `FACTORY_CATALOG=<path>`), one row per model: id, modelName, tier (small|standard|frontier), family, capabilities, window, approvedFor, price, prior. Swap or add models there (the Gemini rows are commented in the file); nothing else names a model.
- **Policy:** the `routing:` section of `<repo>/.factory/policy.yaml` (min tier per risk, size buckets, data class). Missing means defaults. Keys: `canaryShare` (0.05: share of pairs whose Standard entry is the Frontier model), `halfLifeDays` (30), `learnReviewer` (false), `minSamplesForCell` (5: below this many samples in a model, role, repo and size cell, the pass rate is pooled across repos and sizes for that model and role; token means stay per cell).
- **Routing is logged:** each (task, role) is routed once at run start and logged as a `route` ledger row; a resumed run keeps the ladders its route rows recorded.
- **Risk and data class** come from the handover requirement (`requirement_risk`, `requirement_data_class`) when present, else the highest element risk and the policy's data class. Designc writes both keys from the frozen requirements' `risk` and `data_class` (highest risk wins, first data class wins); a handover frozen before that has neither, and the fallback applies.
- **Learning:** the router learns from the run ledger (one file per run, `<state dir>/ledger.runs/<run id>.jsonl`; an older `ledger.jsonl` is still read): each verify result credits the model of the act turn before it, decayed by age. See it with `factory-s2 router-stats --repo . [--role implementer] [--json]` (cache `<state dir>/router-stats.json`, rebuilt whenever the ledger changes).
- **Prices must be real** for cost to steer routing: rows priced 0 tie, and the first row in the file wins.

## Prices, spend and budget

Explain a run: `factory-s2 explain [run-id] [--repo <dir>] [--save] [--json]` reads only the run's ledger and run folder (no model, network or docker) and prints the outcome in plain words and where it stopped (stage, unit, task), why (fixed rules over the ledger rows; "cause not recognised" with the last rows when none fits), what to do next, a compact per-task timeline and the raw file paths. A run parked only because a person has to act is not a failure and is named so: `awaiting_merge` (the merge answer, no terminal), `awaiting_approval` (PR approval), `awaiting_manual_check` (the `factory-s2 verify` command, then resume). With no run id it explains the latest run in the repo and says so. `--save` writes `explain.md` into `.factory/runs/<id>/` and prints the path; `--json` prints the same result as JSON (`version`, `cause`, `fix_in`, `summary`, `task`, `evidence`, `next`, `timeline`, `files`). It works on runs still in progress and on a ledger whose last line was cut. A run that ends failed, parked or cancelled prints `To see why: factory-s2 explain <id>` (with `--repo <path>` when the repo is not the current directory), and the registry `run_ended` row carries the same result as `payload.explanation` (capped at about 6 KB, no absolute paths, holdout checks as pass/fail only; building it never changes the run's outcome).

Vendor-neutral import (`schemas/budget-import.schema.json`): `factory-s2 budget-import --repo . --prices prices.csv --spend spend.csv` (CSV or JSON). Imported prices replace catalog placeholders by model name (`router-stats` names the models still on a placeholder), and turn rows then carry `cost`.

`policy.yaml` `budget:` takes `itemCost`, `userMonthlyCost`, `softAt` (0.8), `downgradeAt` (0.9), `maxImportAgeDays` (2) and `currency`:

| State | Effect |
|---|---|
| Soft | Warns |
| Downgrade | Caps every ladder at Standard |
| Blocked | Refuses a new run (exit 4) |

A missing or stale spend import counts as Soft when `userMonthlyCost` is set. The worse of the item and user states wins.

## Agent contracts

A handover frozen with compiled contracts (designc `contracts/`) lists them. `FACTORY_CONTRACTS=warn` (default) names agents with none, `require` refuses to start, `off` ignores. S2 reads and checks them only; enforcing the policy at run time is not built yet.

## Keys and the live check

The key never reaches a sandbox, a ledger row or a printed `GatewayOptions` (its `ToString`
redacts it). Opt-in live check on real Claude models (Sonnet plans, Haiku acts; usage tokens are
ledgered and the key is absent from the ledger and the state dir):
`FACTORY_LIVE_ANTHROPIC=1 ANTHROPIC_API_KEY=<key> dotnet test tests/Factory.Integration.Tests --filter LiveAnthropic`.

## Turn routing

Turn routing: by default `HeuristicConfigurator`. With `FACTORY_ROUTER_URL` set (run
`python3 tools/router-sidecar/server.py`), the router decides when its confidence is at least
`FACTORY_ROUTER_MIN_CONFIDENCE` (default 0.7); if the sidecar is down, unsure or garbled, the
heuristic decides. Each `configurator` ledger row names the decider and why. Whatever decides, a task gets at most one plan turn per failed verify: once a plan turn has run since the last verify, the next turn acts (on the frontier tier when that verify failed), and the row names the `harness` as decider with the reason. The fact is rebuilt from the ledger on resume. It is not sent to the router. A routing model is
bound in one function, `tools/router-sidecar/router_adapter.py`; none is bound yet, so the sidecar
answers 503. Sidecar tests: `cd tools/router-sidecar && python3 -m unittest test_server`.

## Traces

Traces: a run is one OTel trace (`run <id>`, then `task <id>` per task, then a gen_ai `chat`
span per model call and an `execute_tool` span per tool call); every ledger row carries its
`trace_id`. Spans are exported only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, or when `LANGFUSE_HOST`, `LANGFUSE_PUBLIC_KEY` and `LANGFUSE_SECRET_KEY` are all set (the endpoint, protocol and auth header are then derived; an explicit endpoint wins; export them in your shell profile so every run has them) (plus
`OTEL_EXPORTER_OTLP_PROTOCOL` / `OTEL_EXPORTER_OTLP_HEADERS`), to Langfuse or any OTLP collector:

```bash
export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:3100/api/public/otel OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Basic $(printf %s "$LANGFUSE_PUBLIC_KEY:$LANGFUSE_SECRET_KEY" | base64 -w0)"
```

The attribute contract (`Factory.Harness/Telemetry/FactoryTelemetry.cs`): `factory.system`,
`factory.run_id`, `factory.team`, `factory.task`, `factory.element[]`, `factory.decision[]`,
`factory.attempt`, the score `factory.score.task_passed` (1/0, also a `score` span event), and
Langfuse's `langfuse.trace.tags=[designc]` and `langfuse.session.id=<run id>`. Each `check <name>` span
(restore, codegen, tests, acceptance and the other deterministic checks) nests under the task or run span and carries
`factory.check.kind`, `.name`, `.passed`, `.exit_code` and `.duration_ms`; never the command or its output.

**Parent trace.** If `TRACEPARENT` (and optionally `TRACESTATE`) holds a valid W3C trace context, the run span is its child, so a run started by another system joins that trace and every ledger row carries the inherited `trace_id`. A missing or invalid value gives a root span and never fails the run. The parent's sampling flag is followed.

**Langfuse score.** When Langfuse is the target (all three `LANGFUSE_*` variables set and no other OTLP endpoint), `task_passed` is also posted as a boolean score on the trace and the task observation through `POST /api/public/scores`. It is best effort: sent in the background with a 3 second limit, never slows or fails a run, and a failure prints one warning line (no keys, no URL). The span attribute and event stay. Authentication is Basic `public:secret`, as for the span export.

**Export failures.** If the OTLP exporter reports an error (collector down, wrong keys), one warning line per run says so and points to `factory-s2 doctor`.

**doctor.** With tracing off, `doctor` prints one note saying how to turn it on (exit code unchanged). With tracing configured it tests the connection with a 4 second limit: for Langfuse one authenticated read-only request (`GET /api/public/projects`, which needs project keys), for another OTLP endpoint a TCP connection to its host and port. It reports ok or wrong keys, each with its fix, and an endpoint that is not answering as a note (exit code unchanged; a self-hosted Langfuse stops with its podman machine), and names the missing variables when only some `LANGFUSE_*` settings are set.

Prompts and replies stay off spans unless `FACTORY_OTEL_CAPTURE_CONTENT=1`.
Opt-in check against langfuse-local (v4; read back through `/api/public/v2/observations`):
`. ~/Desktop/Coding/langfuse-local/env.sh; FACTORY_LIVE_LANGFUSE=1 dotnet test tests/Factory.Integration.Tests --filter LiveLangfuse`.

## File size

| Setting | Default | Meaning |
|---|---|---|
| `FACTORY_FILE_SIZE_MODE` | `block` | `off`, `report` or `block`. Whether a task's source or test file over the limit (new, crossing it, or growing past a size already over it) fails the quality gate. |
| `FACTORY_MAX_FILE_LINES` | `1000` | Lines per source file. |

Set with `factory-s2 setup --section file-size`, `config set`, shown by `config show` and `doctor`. `quality.fileSize` and `quality.maxFileLines` in the policy file override both. See `docs/reference.md`.
