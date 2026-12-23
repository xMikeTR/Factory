using System.Text.RegularExpressions;

namespace Factory.Harness;

/// The model account's usage limit was reached (the `claude -p` CLI says "You've hit your 5-hour limit · resets 6:30pm (Europe/Lisbon)" as an
/// is_error result). It is nobody's failure: no task, design or gate is to blame, nothing is lost, and the same command goes on once the limit resets.
/// Still an InvalidOperationException with the CLI's own words as its message, so anything that only catches that keeps working.
public sealed class ModelUsageLimitException(string message, string? resets) : InvalidOperationException(message)
{
    /// When the CLI said the limit resets, as it wrote it ("resets 6:30pm (Europe/Lisbon)"); null when it did not say.
    public string? Resets { get; } = resets;

    // The CLI's whole result is the sentence: "You've hit your 5-hour limit", "You've hit your weekly limit", "You've hit your usage limit",
    // "Claude usage limit reached", each with an optional "· resets <when>". Anchored to the start and kept short, so a result that merely
    // mentions a limit ("the file size limit was exceeded") or a task's own error text never matches.
    private static readonly Regex Sentence = new(
        @"^\s*(?:you(?:'|’|\s+)?(?:ve|\s+have)\s+hit\s+your\s+(?:[\w-]+\s+){0,2}limit|claude\s+(?:ai\s+)?usage\s+limit\s+reached)(?<rest>[^\r\n]{0,120})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ResetsAt = new(@"resets?\s+(?<when>[^\r\n]{1,80}?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// Whether `result` (the CLI's `result` text of an error reply) is the usage-limit sentence; `resets` is the reset time when it gave one.
    public static bool TryRead(string? result, out string? resets)
    {
        resets = null;
        if (string.IsNullOrWhiteSpace(result)) return false;
        var m = Sentence.Match(result);
        if (!m.Success) return false;
        var rest = m.Groups["rest"].Value.Trim(' ', '.', '·', '-', '|', '–', '—');
        if (ResetsAt.Match(rest) is { Success: true } r) resets = "resets " + r.Groups["when"].Value.Trim();
        return true;
    }

    /// The usage-limit error anywhere in an exception's chain (a wrapper, an aggregate), or null.
    public static ModelUsageLimitException? In(Exception? e)
    {
        for (var depth = 0; e is not null && depth < 16; depth++)
        {
            if (e is ModelUsageLimitException u) return u;
            if (e is AggregateException a && a.InnerExceptions.Select(In).FirstOrDefault(x => x is not null) is { } inner) return inner;
            e = e.InnerException;
        }
        return null;
    }

    /// One plain paragraph for a run's end, a checkpoint and `explain`: what happened, when it resets, that nothing is lost.
    public static string Describe(string? resets) =>
        "the model account's usage limit was reached" + (resets is null ? "" : $" ({resets})") +
        ". This is not a failure of the design, the code or any task, and nothing is lost: finished work stays and the run picks up where it stopped";
}
