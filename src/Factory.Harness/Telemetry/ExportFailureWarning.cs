using System.Diagnostics.Tracing;

namespace Factory.Harness.Telemetry;

/// The OTLP exporter reports a failed export only on its own EventSource, which nobody reads by default, so a wrong
/// endpoint or key loses the trace silently. This prints one warning per process (a run) when it reports an error.
/// The message names no endpoint, header or key: it comes from a fixed string.
public sealed class ExportFailureWarning : EventListener
{
    private static ExportFailureWarning? _instance;
    private static readonly object Gate = new();
    private int _warned;

    /// Where the warning goes (tests replace it).
    public static Action<string> Write { get; set; } = Console.Error.WriteLine;

    public static void Watch() { lock (Gate) _instance ??= new ExportFailureWarning(); }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name.StartsWith("OpenTelemetry-Exporter-OpenTelemetryProtocol", StringComparison.Ordinal))
            EnableEvents(source, EventLevel.Error);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e) => Report();

    public void Report()
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
            Write("warning: sending traces failed, so this run's trace may be incomplete. The run is not affected; `factory-s2 doctor` tests the tracing connection.");
    }
}
