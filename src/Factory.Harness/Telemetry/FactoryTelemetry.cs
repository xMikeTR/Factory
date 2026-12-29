using System.Diagnostics;
using Factory.Core;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Factory.Harness.Telemetry;

/// The one ActivitySource every Factory span comes from, and the attribute contract on it.
///
/// Exporter-agnostic: spans leave the process only through OTLP, configured by the standard
/// OTEL_EXPORTER_OTLP_* variables. Langfuse is one OTLP endpoint among others; the `langfuse.*`
/// attributes are its documented OTel mapping (trace tags, session) and are harmless elsewhere.
/// Langfuse does not ingest scores over OTel, so `task_passed` travels as an attribute and a
/// `score` span event, and, when Langfuse is the configured target, also as a real score posted to its scores API (LangfuseScores).
public static class FactoryTelemetry
{
    public const string SourceName = "Factory.S2";
    public const string Tag = "designc";
    public static readonly ActivitySource Source = new(SourceName);

    public static class Attr
    {
        public const string System = "factory.system";
        public const string RunId = "factory.run_id";
        public const string Team = "factory.team";
        public const string Task = "factory.task";
        public const string Element = "factory.element";     // string[]
        public const string Decision = "factory.decision";   // string[]
        public const string Attempt = "factory.attempt";     // verify attempts so far
        public const string BundleId = "factory.bundle_id"; // the context bundle the task was given (absent: none)
        public const string TaskPassed = "factory.score.task_passed"; // 1 | 0
        public const string CheckKind = "factory.check.kind";         // restore | test | codegen | check
        public const string CheckName = "factory.check.name";
        public const string CheckPassed = "factory.check.passed";
        public const string CheckExitCode = "factory.check.exit_code";
        public const string CheckDurationMs = "factory.check.duration_ms";
        public const string LangfuseTags = "langfuse.trace.tags";
        public const string LangfuseSession = "langfuse.session.id";
    }

    /// The root span of one run: planning, dispatch, every task and the merge are under it, so a
    /// run is one Langfuse trace and every ledger row of the run carries its trace_id.
    /// When the W3C TRACEPARENT variable (and TRACESTATE) is set and valid, the run span is a child of it, so a run nests
    /// under the trace of whatever started it. Missing or invalid: a root span, never a failure.
    public static Activity? StartRun(string runId, IReadOnlyDictionary<string, string>? env = null) =>
        Source.StartActivity($"run {runId}", ActivityKind.Internal, ParentFromEnvironment(env), new ActivityTagsCollection
        {
            [Attr.System] = "S2",
            [Attr.RunId] = runId,
            [Attr.LangfuseTags] = new[] { Tag },
            [Attr.LangfuseSession] = runId,
        });

    public static ActivityContext ParentFromEnvironment(IReadOnlyDictionary<string, string>? env = null)
    {
        string Get(string n) => (env is null ? Environment.GetEnvironmentVariable(n) : env.GetValueOrDefault(n))?.Trim() ?? "";
        var parent = Get("TRACEPARENT");
        if (parent.Length == 0) return default;
        var state = Get("TRACESTATE");
        // A bad tracestate must not cost the link: it is dropped and the traceparent still counts.
        if (!ActivityContext.TryParse(parent, state.Length == 0 ? null : state, isRemote: true, out var ctx)
            && !ActivityContext.TryParse(parent, null, isRemote: true, out ctx)) return default;
        return ctx.TraceId == default || ctx.SpanId == default ? default : ctx;
    }

    /// The span around one task, from its current state to Passed, Blocked or Failed.
    /// Null when nothing listens (no exporter, no test collector).
    public static Activity? StartTask(string runId, string teamId, PlannedTask task) =>
        Source.StartActivity($"task {task.Id.Value}", ActivityKind.Internal, default(ActivityContext), new ActivityTagsCollection
        {
            [Attr.System] = "S2",
            [Attr.RunId] = runId,
            [Attr.Team] = teamId,
            [Attr.Task] = task.Id.Value,
            [Attr.Element] = task.Elements.Select(e => e.Value).ToArray(),
            [Attr.Decision] = task.Covers.Select(d => d.Value).ToArray(),
            [Attr.Attempt] = 0,
            [Attr.LangfuseTags] = new[] { Tag },
            [Attr.LangfuseSession] = runId,
        });

    public static void RecordBundle(Activity? task, string bundleId) => task?.SetTag(Attr.BundleId, bundleId);

    public static void RecordAttempt(Activity? task, int attempt) => task?.SetTag(Attr.Attempt, attempt);

    /// The `task_passed` score: 1 for Passed, 0 for Failed. A Blocked task has no score yet.
    public static void RecordTaskPassed(Activity? task, bool passed)
    {
        if (task is null) return;
        var value = passed ? 1 : 0;
        task.SetTag(Attr.TaskPassed, value);
        task.AddEvent(new ActivityEvent("score", tags: new ActivityTagsCollection { ["name"] = "task_passed", ["value"] = value }));
        task.SetStatus(passed ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
        if (Scores is { } scores && task.Recorded) scores.SubmitBoolean(task.TraceId.ToHexString(), task.SpanId.ToHexString(), "task_passed", passed);
    }

    /// Set when Langfuse is the configured trace target (CreateTracerProvider); null otherwise, and then nothing is ever sent.
    public static LangfuseScores? Scores { get; set; }

    /// One span for a deterministic check (restore, tests, codegen, the other gates), under the current task or run span.
    /// It carries the check's name, kind, pass/fail, exit code and duration, and never the command or its output.
    /// Null when nothing listens; the command runs the same either way.
    public static async Task<ProcessResult> CheckAsync(string kind, string name, Func<Task<ProcessResult>> run)
    {
        using var span = Source.StartActivity($"check {name}", ActivityKind.Internal, default(ActivityContext), new ActivityTagsCollection
        {
            [Attr.CheckKind] = kind,
            [Attr.CheckName] = name,
        });
        if (span is null) return await run();
        try
        {
            var r = await run();
            RecordCheck(span, r.Succeeded, r.ExitCode, (long)r.Duration.TotalMilliseconds);
            return r;
        }
        catch { span.SetTag(Attr.CheckPassed, false); throw; }
    }

    /// A check that already ran (the restore window opens when the sandbox starts): the span is back-dated to when it began.
    public static void RecordFinishedCheck(string kind, string name, ProcessResult r)
    {
        var end = DateTimeOffset.UtcNow;
        using var span = Source.StartActivity(ActivityKind.Internal, name: $"check {name}", startTime: end - r.Duration,
            tags: [new(Attr.CheckKind, kind), new(Attr.CheckName, name)]);
        if (span is null) return;
        RecordCheck(span, r.Succeeded, r.ExitCode, (long)r.Duration.TotalMilliseconds);
        span.SetEndTime(end.UtcDateTime);
    }

    private static void RecordCheck(Activity span, bool passed, int exitCode, long durationMs)
    {
        span.SetTag(Attr.CheckPassed, passed);
        span.SetTag(Attr.CheckExitCode, exitCode);
        span.SetTag(Attr.CheckDurationMs, durationMs);
    }

    /// FACTORY_OTEL_CAPTURE_CONTENT=1 puts prompts and replies on model spans. Off by default:
    /// briefs carry repository content.
    public static bool CaptureContent(IReadOnlyDictionary<string, string> env) =>
        env.TryGetValue("FACTORY_OTEL_CAPTURE_CONTENT", out var v) && v == "1";

    /// Langfuse's own variables (LANGFUSE_HOST, LANGFUSE_PUBLIC_KEY, LANGFUSE_SECRET_KEY) are enough to
    /// export: they give the OTLP endpoint, protocol and Basic auth header, so nobody builds the base64
    /// header by hand. An explicit OTEL_EXPORTER_OTLP_ENDPOINT wins; with any of the three missing nothing changes.
    public static IReadOnlyDictionary<string, string> WithLangfuseDefaults(IReadOnlyDictionary<string, string> env)
    {
        if (env.TryGetValue("OTEL_EXPORTER_OTLP_ENDPOINT", out var set) && !string.IsNullOrWhiteSpace(set)) return env;
        if (!env.TryGetValue("LANGFUSE_HOST", out var host) || string.IsNullOrWhiteSpace(host)
            || !env.TryGetValue("LANGFUSE_PUBLIC_KEY", out var pk) || string.IsNullOrWhiteSpace(pk)
            || !env.TryGetValue("LANGFUSE_SECRET_KEY", out var sk) || string.IsNullOrWhiteSpace(sk)) return env;
        var derived = new Dictionary<string, string>(env)
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = host.Trim().TrimEnd('/') + "/api/public/otel",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_EXPORTER_OTLP_HEADERS"] = "Authorization=Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{pk.Trim()}:{sk.Trim()}")),
        };
        return derived;
    }

    /// An OTLP exporter for Factory spans when OTEL_EXPORTER_OTLP_ENDPOINT is set; otherwise null
    /// and no span is ever recorded. Read from `env` with the spec's meaning:
    /// OTEL_EXPORTER_OTLP_ENDPOINT (base URL; /v1/traces is appended for http/protobuf),
    /// OTEL_EXPORTER_OTLP_HEADERS (k=v,k=v) and OTEL_EXPORTER_OTLP_PROTOCOL (grpc | http/protobuf).
    public static TracerProvider? CreateTracerProvider(IReadOnlyDictionary<string, string> envIn)
    {
        var env = WithLangfuseDefaults(envIn);
        // The retired sender may still hold a queued task_passed POST: give it the same bounded drain as the exit path before it is disposed.
        Scores?.Drain(TimeSpan.FromSeconds(3));
        Scores?.Dispose();
        Scores = null;
        if (!env.TryGetValue("OTEL_EXPORTER_OTLP_ENDPOINT", out var endpoint) || string.IsNullOrWhiteSpace(endpoint)) return null;
        ExportFailureWarning.Watch();
        if (LangfuseTarget.From(env) is { } langfuse)
        {
            Scores = new LangfuseScores(langfuse);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { Scores?.Drain(TimeSpan.FromSeconds(3)); Scores?.Dispose(); };
        }
        var http = env.TryGetValue("OTEL_EXPORTER_OTLP_PROTOCOL", out var protocol) && protocol == "http/protobuf";
        return Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("factory-s2"))
            .AddSource(SourceName)
            .AddOtlpExporter(o =>
            {
                o.Protocol = http ? OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf : OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
                o.Endpoint = new Uri(http ? endpoint.TrimEnd('/') + "/v1/traces" : endpoint);
                if (env.TryGetValue("OTEL_EXPORTER_OTLP_HEADERS", out var headers)) o.Headers = headers;
            })
            .Build();
    }
}
