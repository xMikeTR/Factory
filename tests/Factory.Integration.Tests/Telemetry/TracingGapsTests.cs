using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Factory.Harness;
using Factory.Harness.Telemetry;
using Factory.Integration.Tests.Cli;
using Factory.Integration.Tests.Support;
using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Telemetry;

/// An in-process stand-in for Langfuse: records every request and answers with a fixed status. Nothing leaves the machine.
public sealed class FakeLangfuse : IDisposable
{
    public sealed record Call(string Method, string Path, string? Auth, string Body);

    private readonly HttpListener _listener;
    public ConcurrentQueue<Call> Calls { get; } = new();
    public int Status { get; set; } = 200;
    public TimeSpan Delay { get; set; }
    /// When set, a request is answered only after this is signalled (no clock involved).
    public ManualResetEventSlim? Hold { get; set; }
    public string Url { get; }

    public FakeLangfuse()
    {
        // Another test can take the probed port before it is bound here, so try again on a fresh one.
        for (var attempt = 1; ; attempt++)
        {
            Url = $"http://127.0.0.1:{((IPEndPoint)Probe()).Port}";
            _listener = new HttpListener();
            _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 10) { _listener.Close(); }
        }
        _ = Task.Run(Loop);
    }

    private static EndPoint Probe()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var ep = l.LocalEndpoint;
        l.Stop();
        return ep;
    }

    private async Task Loop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext c;
            try { c = await _listener.GetContextAsync(); } catch { return; }
            var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
            Calls.Enqueue(new Call(c.Request.HttpMethod, c.Request.Url!.AbsolutePath, c.Request.Headers["Authorization"], body));
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
            if (Hold is { } hold) await Task.Run(() => hold.Wait(TimeSpan.FromSeconds(30)));
            try { c.Response.StatusCode = Status; c.Response.Close(); } catch { }
        }
    }

    public void Dispose() { try { _listener.Close(); } catch { } }
}

public class ParentTraceTests
{
    private const string Parent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

    private static Dictionary<string, string> Env(string? traceparent, string? tracestate = null)
    {
        var e = new Dictionary<string, string>();
        if (traceparent is not null) e["TRACEPARENT"] = traceparent;
        if (tracestate is not null) e["TRACESTATE"] = tracestate;
        return e;
    }

    [Fact]
    public void A_valid_traceparent_makes_the_run_span_its_child_and_ledger_rows_carry_the_inherited_trace_id()
    {
        using var spans = new SpanCollectorForAnyTrace();
        using var run = FactoryTelemetry.StartRun("r1", Env(Parent, "vendor=abc"));
        Assert.NotNull(run);
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", run!.TraceId.ToHexString());
        Assert.Equal("b7ad6b7169203331", run.ParentSpanId.ToHexString());
        Assert.Equal("vendor=abc", run.TraceStateString);
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", new LedgerEvent("r1", "S2", "plan", "x").TraceId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("00-00000000000000000000000000000000-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-0000000000000000-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331")]
    public void A_missing_or_invalid_traceparent_gives_a_root_span_and_no_failure(string? value)
    {
        using var spans = new SpanCollectorForAnyTrace();
        using var run = FactoryTelemetry.StartRun("r2", Env(value));
        Assert.NotNull(run);
        Assert.Equal(default, run!.ParentSpanId);
        Assert.NotEqual("0af7651916cd43dd8448eb211c80319c", run.TraceId.ToHexString());
    }

    [Fact]
    public void A_bad_tracestate_does_not_cost_the_parent_link()
    {
        using var spans = new SpanCollectorForAnyTrace();
        using var run = FactoryTelemetry.StartRun("r3", Env(Parent, "not valid ,,, ="));
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", run!.TraceId.ToHexString());
    }

    [Fact]
    public async Task Tasks_and_checks_stay_in_the_inherited_trace()
    {
        using var spans = new SpanCollectorForAnyTrace();
        using var run = FactoryTelemetry.StartRun("r4", Env(Parent));
        await FactoryTelemetry.CheckAsync("test", "unit", () => Task.FromResult(new ProcessResult(0, "", TimeSpan.FromMilliseconds(5), false)));
        var span = Assert.Single(spans.Spans, s => s.OperationName == "check unit");
        Assert.Equal("0af7651916cd43dd8448eb211c80319c", span.TraceId.ToHexString());
        Assert.Equal(run!.SpanId, span.ParentSpanId);
    }
}

/// Listens to every Factory span whatever its trace (SpanCollector keeps one trace only).
public sealed class SpanCollectorForAnyTrace : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _spans = new();

    public SpanCollectorForAnyTrace()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == FactoryTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => _spans.Enqueue(a),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<Activity> Spans => _spans.ToList();
    public void Dispose() => _listener.Dispose();
}

public class CheckSpanTests
{
    [Fact]
    public async Task A_check_span_has_name_result_exit_code_and_duration_and_never_the_output()
    {
        using var spans = new SpanCollector();
        using var task = FactoryTelemetry.Source.StartActivity("task T-1")!;
        await FactoryTelemetry.CheckAsync("test", "unit tests", () => Task.FromResult(new ProcessResult(1, "SECRET-OUTPUT-0042 dotnet test --token x", TimeSpan.FromMilliseconds(1234), false)));
        FactoryTelemetry.RecordFinishedCheck("restore", "restore", new ProcessResult(0, "SECRET-OUTPUT-0042", TimeSpan.FromSeconds(2), false));
        task.Stop();

        var check = Assert.Single(spans.Spans, s => s.OperationName == "check unit tests");
        Assert.Equal(task.SpanId, check.ParentSpanId);
        Assert.Equal(("test", "unit tests", false, 1, 1234L),
            ((string?)check.GetTagItem("factory.check.kind"), (string?)check.GetTagItem("factory.check.name"), (bool?)check.GetTagItem("factory.check.passed"),
             (int?)check.GetTagItem("factory.check.exit_code"), (long?)check.GetTagItem("factory.check.duration_ms")) is (var k, var n, var p, var x, var d) ? (k, n, p!.Value, x!.Value, d!.Value) : default);
        var restore = Assert.Single(spans.Spans, s => s.OperationName == "check restore");
        Assert.Equal(task.SpanId, restore.ParentSpanId);
        Assert.True((bool)restore.GetTagItem("factory.check.passed")!);
        Assert.True(restore.Duration >= TimeSpan.FromSeconds(1.9));
        foreach (var s in spans.Spans)
            Assert.DoesNotContain(s.TagObjects, t => (t.Value?.ToString() ?? "").Contains("SECRET-OUTPUT") || (t.Value?.ToString() ?? "").Contains("--token"));
    }

    [Fact]
    public async Task With_nothing_listening_the_command_still_runs_once_and_its_result_comes_back()
    {
        var runs = 0;
        var r = await FactoryTelemetry.CheckAsync("check", "lint", () => { runs++; return Task.FromResult(new ProcessResult(3, "", TimeSpan.Zero, false)); });
        Assert.Equal((1, 3), (runs, r.ExitCode));
    }
}

[Collection(Support.ProcessEnvCollection.Name)] // swaps the static FactoryTelemetry.Scores, which a task running in another class would also post to
public class TaskScoreTests
{
    private static LangfuseTarget Target(FakeLangfuse f) => new(f.Url, "pk-lf-public", "sk-lf-secret");

    [Fact]
    public void Langfuse_is_the_target_only_with_all_three_variables_and_no_other_endpoint()
    {
        var all = new Dictionary<string, string> { ["LANGFUSE_HOST"] = "https://lf.example/", ["LANGFUSE_PUBLIC_KEY"] = "p", ["LANGFUSE_SECRET_KEY"] = "s" };
        Assert.Equal("https://lf.example", LangfuseTarget.From(all)!.Host);
        Assert.Null(LangfuseTarget.From(new Dictionary<string, string>(all) { ["LANGFUSE_SECRET_KEY"] = "" }));
        Assert.Null(LangfuseTarget.From(new Dictionary<string, string>(all) { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector:4318" }));
        Assert.NotNull(LangfuseTarget.From(new Dictionary<string, string>(all) { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "https://lf.example/api/public/otel" }));
        Assert.Null(LangfuseTarget.From(new Dictionary<string, string>()));
    }

    [Fact]
    public void The_score_goes_to_the_scores_api_with_basic_auth_on_the_trace_and_the_task_observation()
    {
        using var lf = new FakeLangfuse { Status = 202 };
        var warnings = new List<string>();
        var scores = new LangfuseScores(Target(lf), warnings.Add);
        using var spans = new SpanCollector();
        using var task = FactoryTelemetry.Source.StartActivity("task T-1")!;
        var was = FactoryTelemetry.Scores;
        FactoryTelemetry.Scores = scores;
        try { FactoryTelemetry.RecordTaskPassed(task, true); }
        finally { FactoryTelemetry.Scores = was; }
        scores.Drain(TimeSpan.FromSeconds(5));

        var call = Assert.Single(lf.Calls);
        Assert.Equal(("POST", "/api/public/scores"), (call.Method, call.Path));
        Assert.Equal("Basic " + Convert.ToBase64String("pk-lf-public:sk-lf-secret"u8.ToArray()), call.Auth);
        var row = JsonDocument.Parse(call.Body).RootElement[0];
        Assert.Equal(task.TraceId.ToHexString(), row.GetProperty("traceId").GetString());
        Assert.Equal(task.SpanId.ToHexString(), row.GetProperty("observationId").GetString());
        Assert.Equal("task_passed", row.GetProperty("name").GetString());
        Assert.Equal(1, row.GetProperty("value").GetInt32());
        Assert.Equal("BOOLEAN", row.GetProperty("dataType").GetString());
        Assert.Empty(warnings);
        // the attribute and the event stay
        Assert.Equal(1, task.GetTagItem("factory.score.task_passed"));
        Assert.Contains(task.Events, e => e.Name == "score");
    }

    [Fact]
    public void With_no_langfuse_target_nothing_is_sent()
    {
        using var spans = new SpanCollector();
        using var task = FactoryTelemetry.Source.StartActivity("task T-1")!;
        var was = FactoryTelemetry.Scores;
        FactoryTelemetry.Scores = null;
        try { FactoryTelemetry.RecordTaskPassed(task, false); }
        finally { FactoryTelemetry.Scores = was; }
        Assert.Equal(0, task.GetTagItem("factory.score.task_passed"));
    }

    [Fact]
    public void A_refusal_gives_one_warning_line_without_keys_or_url_and_does_not_throw()
    {
        using var lf = new FakeLangfuse { Status = 401 };
        var warnings = new List<string>();
        var scores = new LangfuseScores(Target(lf), warnings.Add);
        scores.SubmitBoolean(new string('a', 32), new string('b', 16), "task_passed", true);
        scores.SubmitBoolean(new string('a', 32), new string('c', 16), "task_passed", false);
        scores.Drain(TimeSpan.FromSeconds(5));
        var w = Assert.Single(warnings);
        Assert.Contains("401", w);
        Assert.DoesNotContain("pk-lf-public", w);
        Assert.DoesNotContain("sk-lf-secret", w);
        Assert.DoesNotContain(lf.Url, w);
    }

    [Fact]
    public void An_unreachable_server_warns_once()
    {
        var warnings = new List<string>();
        var port = ((IPEndPoint)((Func<EndPoint>)(() => { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var e = l.LocalEndpoint; l.Stop(); return e; }))()).Port;
        var scores = new LangfuseScores(new LangfuseTarget($"http://127.0.0.1:{port}", "p", "s"), warnings.Add);
        scores.SubmitBoolean(new string('a', 32), new string('b', 16), "task_passed", true);
        scores.Drain(TimeSpan.FromSeconds(5));
        Assert.Contains("unreachable", Assert.Single(warnings));
    }

    [Fact]
    public void A_slow_server_neither_blocks_the_caller_nor_runs_past_the_short_timeout()
    {
        // The server holds its answer until released, so both claims are ordering facts, not elapsed times.
        using var held = new ManualResetEventSlim();
        using var lf = new FakeLangfuse { Hold = held };
        try
        {
            // 1. Submit does not wait for the server: with a long timeout, a Submit that waited would still be stuck here.
            var patient = new List<string>();
            var slow = new LangfuseScores(Target(lf), patient.Add, TimeSpan.FromSeconds(60));
            Assert.True(Task.Run(() => slow.SubmitBoolean(new string('a', 32), new string('b', 16), "task_passed", true)).Wait(TimeSpan.FromSeconds(20)), "Submit waited for the server");
            Assert.Empty(patient);

            // 2. A send does not run past its own short timeout: it ends with the warning while the server is still holding.
            var warnings = new List<string>();
            var scores = new LangfuseScores(Target(lf), warnings.Add, TimeSpan.FromMilliseconds(300));
            scores.SubmitBoolean(new string('a', 32), new string('b', 16), "task_passed", true);
            scores.Drain(TimeSpan.FromSeconds(10));       // a cap 30 times the 300 ms timeout: a send that ignored its timeout is still pending here
            Assert.False(held.IsSet);
            Assert.Contains("no answer in time", Assert.Single(warnings));
        }
        finally { held.Set(); }
    }
}

public class ExportFailureTests
{
    [Fact]
    public void One_warning_per_process_and_it_names_no_endpoint()
    {
        var lines = new List<string>();
        var was = ExportFailureWarning.Write;
        ExportFailureWarning.Write = lines.Add;
        try
        {
            var w = new ExportFailureWarning();
            w.Report();
            w.Report();
        }
        finally { ExportFailureWarning.Write = was; }
        var line = Assert.Single(lines);
        Assert.Contains("factory-s2 doctor", line);
        Assert.DoesNotContain("http", line);
    }
}

public class DoctorTracingTests : SetupTestBase
{
    private async Task<(int Exit, string Out)> Doctor()
    {
        GiveAdc();
        Env["FACTORY_PROVIDER"] = "vertex";
        Env["FACTORY_VERTEX_PROJECT"] = "p";
        Env["FACTORY_REVIEWER_SAME_FAMILY"] = "allow";
        var (exit, o, _) = await Run("doctor", "");
        return (exit, o);
    }

    [Fact]
    public async Task Tracing_off_is_one_note_that_says_how_to_turn_it_on_and_is_not_a_problem()
    {
        var (exit, o) = await Doctor();
        Assert.True(exit == 0, o);
        var line = Assert.Single(o.Split('\n'), l => l.Contains("tracing is off"));
        Assert.StartsWith("note", line);
        Assert.Contains("factory-s2 setup --section langfuse", line);
        Assert.Contains("all fine", o);
    }

    [Fact]
    public async Task Partial_langfuse_settings_name_the_missing_ones()
    {
        Env["LANGFUSE_PUBLIC_KEY"] = "p";
        var (exit, o) = await Doctor();
        Assert.Equal(1, exit);
        Assert.Contains("LANGFUSE_PUBLIC_KEY is set but LANGFUSE_HOST and LANGFUSE_SECRET_KEY are not", o);
        Assert.Contains("export LANGFUSE_SECRET_KEY=<value>", o);
        Assert.DoesNotContain("tracing is off", o);
    }

    [Fact]
    public async Task Langfuse_that_answers_is_ok_and_the_check_is_one_authenticated_read()
    {
        using var lf = new FakeLangfuse();
        Env["LANGFUSE_HOST"] = lf.Url;
        Env["LANGFUSE_PUBLIC_KEY"] = "pk-lf-public";
        Env["LANGFUSE_SECRET_KEY"] = "sk-lf-secret";
        var (exit, o) = await Doctor();
        Assert.Equal(0, exit);
        Assert.Contains("ok       Langfuse tracing", o);
        var call = Assert.Single(lf.Calls);
        Assert.Equal(("GET", "/api/public/projects"), (call.Method, call.Path));
        Assert.StartsWith("Basic ", call.Auth);
        Assert.DoesNotContain("sk-lf-secret", o);
    }

    [Fact]
    public async Task Wrong_keys_are_reported_with_a_fix_and_no_key_is_printed()
    {
        using var lf = new FakeLangfuse { Status = 401 };
        Env["LANGFUSE_HOST"] = lf.Url;
        Env["LANGFUSE_PUBLIC_KEY"] = "pk-lf-public";
        Env["LANGFUSE_SECRET_KEY"] = "sk-lf-secret";
        var (exit, o) = await Doctor();
        Assert.Equal(1, exit);
        Assert.Contains("refused the keys", o);
        Assert.Contains("fix: check LANGFUSE_PUBLIC_KEY and LANGFUSE_SECRET_KEY", o);
        Assert.DoesNotContain("sk-lf-secret", o);
        Assert.DoesNotContain("pk-lf-public", o);
    }

    [Fact]
    public async Task An_unreachable_langfuse_is_a_note_that_does_not_fail_doctor()
    {
        var port = ((IPEndPoint)((Func<EndPoint>)(() => { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var e = l.LocalEndpoint; l.Stop(); return e; }))()).Port;
        Env["LANGFUSE_HOST"] = $"http://127.0.0.1:{port}";
        Env["LANGFUSE_PUBLIC_KEY"] = "p";
        Env["LANGFUSE_SECRET_KEY"] = "s";
        var (exit, o) = await Doctor();
        Assert.Equal(0, exit);
        Assert.Contains("note     Langfuse at", o);
        Assert.Contains("is not answering", o);
        Assert.Contains("runs are not affected", o);
    }

    [Fact]
    public async Task A_plain_otlp_endpoint_is_checked_for_reachability_only()
    {
        using var open = new TcpListener(IPAddress.Loopback, 0);
        open.Start();
        Env["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{((IPEndPoint)open.LocalEndpoint).Port}";
        var (exit, o) = await Doctor();
        Assert.Equal(0, exit);
        Assert.Contains("accepts connections", o);
        open.Stop();

        Env["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{((IPEndPoint)open.LocalEndpoint).Port}";
        var (exit2, o2) = await Doctor();
        Assert.Equal(0, exit2);
        Assert.Contains("note     trace endpoint", o2);
        Assert.Contains("is not answering", o2);
    }

    [Fact]
    public void The_key_hint_is_powershell_on_windows_and_export_elsewhere()
    {
        Assert.Equal("export LANGFUSE_SECRET_KEY=<value>", EnvHint.Set("LANGFUSE_SECRET_KEY", "<value>", windows: false));
        var ps = EnvHint.Set("LANGFUSE_SECRET_KEY", "<value>", windows: true);
        Assert.StartsWith("$env:LANGFUSE_SECRET_KEY = \"<value>\"", ps);
        Assert.DoesNotContain("export", ps);
    }

    [Fact]
    public async Task Setup_prints_the_powershell_hint_on_windows()
    {
        GiveAdc();
        var o = new StringWriter();
        var ctx = Ctx() with { IsWindows = true };
        await SetupCommands.RunAsync("setup", ["--section", "langfuse", "--yes"], ctx, new StringReader(""), o, new StringWriter(), CancellationToken.None);
        Assert.Contains("In PowerShell: $env:LANGFUSE_PUBLIC_KEY = \"<value>\"", o.ToString());
        Assert.DoesNotContain("export LANGFUSE", o.ToString());
    }
}
