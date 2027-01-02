using System.Xml.Linq;
using Factory.Core;
using Microsoft.FSharp.Core;

namespace Factory.S2.Verify;

/// Reading and judging the generated property tests' results (idempotent, and the arrow proofs of retry and timeout), kept out of
/// `ApiScenarioCheck.RepoAsync` so that function grows no branches.
internal static class PropertyOutcome
{
    /// What the proof of a retry count does not cover, said in the result so it is never read as more than it is.
    public const string RetryNote = "counts attempts only; backoff shape and jitter are not checked";

    public const string TimeoutNote = "the time to give up only; it is not a check of the service's own timeout settings";

    public static string DisplayName(PropertyTest t) =>
        UpstreamProofs.isUpstream(t) ? UpstreamProofs.displayName(t) : PropertyTests.displayName(t.Operation, t.Element);

    /// A test in the results that is a generated property test (idempotent, or an arrow's retry or timeout), whether or not it is planned.
    public static bool IsPropertyName(string testName) =>
        FSharpOption<Tuple<string, string>>.get_IsSome(PropertyTests.parseDisplayName(testName))
        || testName.StartsWith("retry: ", StringComparison.Ordinal) || testName.StartsWith("timeout: ", StringComparison.Ordinal);

    /// The planned test a result names, or null when none does.
    public static PropertyTests.Planned? Find(IEnumerable<PropertyTests.Planned> props, string testName) =>
        props.FirstOrDefault(p => DisplayName(p.Test) == testName);

    /// A failure's text: its message attribute, else its body.
    public static string Message(XElement failure) =>
        (failure.Attribute("message")?.Value is { Length: > 0 } m ? m : failure.Value).Trim();

    /// The reason a result says the arrow could not be exercised (the text after the marker), or null for an ordinary failure.
    public static string? CouldNotRun(string? message) =>
        message is null ? null : FSharpOption<string>.get_IsSome(UpstreamProofs.couldNotRunReason(message)) ? UpstreamProofs.couldNotRunReason(message).Value : null;

    /// 0 passed, 1 failed, 3 could not run, and the reason for a 1 or a 3.
    public static (int Code, string? Reason) Judge(string? failure, bool ran, string? fallback)
    {
        var unable = CouldNotRun(failure);
        if (unable is not null) return (3, unable);
        if (failure is not null) return (1, failure);
        return ran ? (0, null) : (3, fallback);
    }

    /// What a failed property asks the repairing task to fix.
    public static string RepairLine(string property, string? element, string commit, string message) =>
        $"Property {property} of {element} failed on integration at {commit}: {message}\n" + property switch
        {
            "retry" => "The arrow's retry policy must make exactly the declared number of extra attempts against a failing upstream, and none when the design says none.",
            "timeout" => "The arrow's call must give up on an upstream that never answers after about the declared timeout.",
            _ => "The same request sent twice must answer the same status and body and leave the stored rows unchanged.",
        };

    /// The `property_check` row's payload: the test, its arrow (for retry and timeout) and what the result does not claim.
    public static object Payload(PropertyTest t, string test, string command, string commit, int code, string? reason) => new
    {
        property = t.Property, operation = t.Operation,
        key = FSharpOption<string>.get_IsSome(t.Key) ? t.Key.Value : null,
        rel = Rel(t), note = Note(t),
        test, command, commit, exitCode = code, reason,
    };

    /// The `property_failed` row's payload (one per task of the element).
    public static object FailedPayload(PropertyTest t, string test, string? message, string commit) =>
        new { property = t.Property, operation = t.Operation, rel = Rel(t), test, message, commit };

    /// The row for a retry or timeout entry that could not be generated (or any property with no scenario to take a request from).
    public static object SkippedPayload(PropertyTest t, string reason) => new { property = t.Property, operation = t.Operation, rel = Rel(t), reason };

    private static object? Rel(PropertyTest t) =>
        FSharpOption<Tuple<string, string>>.get_IsSome(t.Rel) ? new { from = t.Rel.Value.Item1, to = t.Rel.Value.Item2 } : null;

    private static string? Note(PropertyTest t) => t.Property switch { "retry" => RetryNote, "timeout" => TimeoutNote, _ => null };
}
