using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Factory.Harness.Telemetry;

/// Langfuse as the configured trace target: LANGFUSE_HOST plus both keys, with no other OTLP endpoint chosen.
/// Keys come from the environment only; they are never logged, printed or put on a span.
public sealed record LangfuseTarget(string Host, string PublicKey, string SecretKey)
{
    public static readonly string[] Variables = ["LANGFUSE_HOST", "LANGFUSE_PUBLIC_KEY", "LANGFUSE_SECRET_KEY"];

    /// Null unless all three variables are set and the OTLP endpoint is unset or is this Langfuse's own.
    public static LangfuseTarget? From(IReadOnlyDictionary<string, string> env)
    {
        string V(string n) => env.TryGetValue(n, out var v) ? v.Trim() : "";
        if (Variables.Any(n => V(n).Length == 0)) return null;
        var host = V("LANGFUSE_HOST").TrimEnd('/');
        var endpoint = V("OTEL_EXPORTER_OTLP_ENDPOINT");
        if (endpoint.Length > 0 && !endpoint.StartsWith(host + "/api/public/otel", StringComparison.OrdinalIgnoreCase)) return null;
        return new LangfuseTarget(host, V("LANGFUSE_PUBLIC_KEY"), V("LANGFUSE_SECRET_KEY"));
    }

    /// The Langfuse variables that are not set, when some are (so the setup is half done); empty when none or all are set.
    public static string[] MissingWhenPartial(IReadOnlyDictionary<string, string> env)
    {
        var missing = Variables.Where(n => !env.TryGetValue(n, out var v) || v.Trim().Length == 0).ToArray();
        return missing.Length == Variables.Length ? [] : missing;
    }

    public AuthenticationHeaderValue Auth => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{PublicKey}:{SecretKey}")));

    public enum ProbeResult { Ok, Unreachable, WrongKeys, Unexpected }

    /// One authenticated read-only request (GET /api/public/projects, 2xx with a project-scoped key). Nothing is written.
    public async Task<(ProbeResult Result, string Detail)> ProbeAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = timeout };
        using var req = new HttpRequestMessage(HttpMethod.Get, Host + "/api/public/projects");
        req.Headers.Authorization = Auth;
        try
        {
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode) return (ProbeResult.Ok, $"HTTP {code}");
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (ProbeResult.WrongKeys, $"HTTP {code}");
            return (ProbeResult.Unexpected, $"HTTP {code}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (ProbeResult.Unreachable, e is HttpRequestException { HttpRequestError: var why } ? why.ToString() : "no answer in time");
        }
    }

    /// A harmless reachability check for a plain OTLP endpoint: a TCP connect to its host and port. Sends nothing.
    public static async Task<(bool Reachable, string Detail)> ReachAsync(string endpoint, TimeSpan timeout, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return (false, "not an http(s) URL");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(uri.Host, uri.Port, cts.Token);
            return (true, $"{uri.Host}:{uri.Port}");
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return (false, e is SocketException se ? se.SocketErrorCode.ToString() : "no answer in time");
        }
    }
}

/// Posts `task_passed` to Langfuse's public scores API (scores are not part of OTLP). Best effort: a short timeout, a
/// background send, one warning line per process on failure with no key or URL in it, and the run never waits on it
/// beyond a short drain at exit.
public sealed class LangfuseScores : IDisposable
{
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(3);
    private readonly LangfuseTarget _target;
    private readonly Action<string> _warn;
    private readonly HttpClient _http;
    private readonly List<Task> _pending = [];
    private int _warned;

    public LangfuseScores(LangfuseTarget target, Action<string>? warn = null, TimeSpan? timeout = null)
    {
        _target = target;
        _warn = warn ?? Console.Error.WriteLine;
        _http = new HttpClient { Timeout = timeout ?? SendTimeout };
    }

    /// A Langfuse trace id is the OTel trace id (32 hex), an observation id the span id (16 hex).
    /// The score id is fixed per task span, so a repeat send replaces the score instead of doubling it.
    public void SubmitBoolean(string traceId, string observationId, string name, bool value)
    {
        var body = JsonSerializer.Serialize(new[]
        {
            new { id = $"{traceId}-{observationId}-{name}", traceId, observationId, name, value = value ? 1 : 0, dataType = "BOOLEAN" },
        });
        var send = Task.Run(() => SendAsync(body));
        lock (_pending) { _pending.RemoveAll(t => t.IsCompleted); _pending.Add(send); }
    }

    private async Task SendAsync(string body)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _target.Host + "/api/public/scores") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.Authorization = _target.Auth;
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) Warn($"HTTP {(int)resp.StatusCode}{(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? ", check the Langfuse keys" : "")}");
            else if ((int)resp.StatusCode == 207) Warn("Langfuse rejected the score");
        }
        catch (Exception e) { Warn(e is TaskCanceledException ? "no answer in time" : e is HttpRequestException ? "Langfuse is unreachable" : e.GetType().Name); }
    }

    private void Warn(string why)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
            _warn($"warning: could not send the task_passed score to Langfuse ({why}). The run is not affected; `factory-s2 doctor` tests the connection.");
    }

    /// Releases the HTTP client. Drain first: a send still in flight fails once it is gone.
    public void Dispose() => _http.Dispose();

    /// Waits for sends still in flight, at most `max` in all.
    public void Drain(TimeSpan max)
    {
        Task[] all;
        lock (_pending) all = [.. _pending];
        try { Task.WaitAll(all, max); } catch (AggregateException) { }
    }
}
