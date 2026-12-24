using System.Text.Json;
using Factory.Core;

namespace Factory.Harness.Verify;

/// Reads Playwright's JSON reporter output (`--reporter=json`): which spec files had a failing spec,
/// and the retained trace of the first failure, if any.
public static class PlaywrightReport
{
    public sealed record Failure(string File, string? Trace);

    /// `frozenPaths` are the handover's spec paths: the reporter gives files relative to testDir, so a
    /// reported file is matched to the frozen path it is a suffix of.
    public static IReadOnlyList<Failure> Failures(string json, IReadOnlyCollection<string> frozenPaths)
    {
        var failures = new Dictionary<string, string?>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("suites", out var suites)) Walk(suites, null, failures);
        return failures
            .Select(f => new Failure(Resolve(f.Key, frozenPaths), f.Value))
            .OrderBy(f => f.File, StringComparer.Ordinal).ToList();
    }

    /// How many tests of one spec file passed, failed or were skipped. A skipped test (`test.fixme`, `test.skip`) is only skipped, never passed:
    /// Playwright exits 0 and marks the spec ok when everything in it is skipped.
    public sealed record FileCounts(string File, TestCounts Counts);

    public static IReadOnlyList<FileCounts> Counts(string json, IReadOnlyCollection<string> frozenPaths)
    {
        var byFile = new Dictionary<string, TestCounts>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("suites", out var suites)) CountIn(suites, null, byFile);
        return byFile.Select(f => new FileCounts(Resolve(f.Key, frozenPaths), f.Value)).OrderBy(f => f.File, StringComparer.Ordinal).ToList();
    }

    public const string Passed = "passed", Failed = "failed", Skipped = "skipped";

    /// Only `expected` and `flaky` (it passed on a retry) are passes. `skipped`, a status this reader does not know, or none, is not a pass: it counts with the skipped.
    private static string Classify(string? status) => status switch { "expected" or "flaky" => Passed, "unexpected" => Failed, _ => Skipped };

    /// One test as the report gives it: the spec file, the exact test title, and passed | failed | skipped.
    public sealed record TestResult(string File, string Title, string Status);

    public static IReadOnlyList<TestResult> Tests(string json, IReadOnlyCollection<string> frozenPaths)
    {
        var found = new List<TestResult>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("suites", out var suites)) TestsIn(suites, null, frozenPaths, found);
        return found.OrderBy(t => t.File, StringComparer.Ordinal).ThenBy(t => t.Title, StringComparer.Ordinal).ToList();
    }

    private static void TestsIn(JsonElement suites, string? file, IReadOnlyCollection<string> frozenPaths, List<TestResult> found)
    {
        foreach (var suite in suites.EnumerateArray())
        {
            var f = suite.TryGetProperty("file", out var fe) && fe.ValueKind == JsonValueKind.String ? fe.GetString() : file;
            if (suite.TryGetProperty("specs", out var specs))
                foreach (var spec in specs.EnumerateArray())
                {
                    var specFile = spec.TryGetProperty("file", out var sf) && sf.ValueKind == JsonValueKind.String ? sf.GetString() : f;
                    var title = spec.TryGetProperty("title", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
                    if (specFile is null || title is null || !spec.TryGetProperty("tests", out var tests)) continue;
                    // a spec with more than one test (projects): it passed only if none failed and at least one passed
                    var statuses = tests.EnumerateArray().Select(t => Classify(t.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null)).ToList();
                    var status = statuses.Contains(Failed) ? Failed : statuses.Contains(Passed) && !statuses.Contains(Skipped) ? Passed : Skipped;
                    found.Add(new TestResult(Resolve(specFile, frozenPaths), title, status));
                }
            if (suite.TryGetProperty("suites", out var nested)) TestsIn(nested, f, frozenPaths, found);
        }
    }

    private static void CountIn(JsonElement suites, string? file, Dictionary<string, TestCounts> byFile)
    {
        foreach (var suite in suites.EnumerateArray())
        {
            var f = suite.TryGetProperty("file", out var fe) && fe.ValueKind == JsonValueKind.String ? fe.GetString() : file;
            if (suite.TryGetProperty("specs", out var specs))
                foreach (var spec in specs.EnumerateArray())
                {
                    var specFile = spec.TryGetProperty("file", out var sf) && sf.ValueKind == JsonValueKind.String ? sf.GetString() : f;
                    if (specFile is null || !spec.TryGetProperty("tests", out var tests)) continue;
                    foreach (var t in tests.EnumerateArray())
                    {
                        var status = t.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                        var one = Classify(status) switch
                        {
                            Passed => new TestCounts(1, 0, 0),
                            Failed => new TestCounts(0, 1, 0),
                            _ => new TestCounts(0, 0, 1),
                        };
                        byFile[specFile] = byFile.TryGetValue(specFile, out var had) ? new TestCounts(had.Passed + one.Passed, had.Failed + one.Failed, had.Skipped + one.Skipped) : one;
                    }
                }
            if (suite.TryGetProperty("suites", out var nested)) CountIn(nested, f, byFile);
        }
    }

    private static void Walk(JsonElement suites, string? file, Dictionary<string, string?> failures)
    {
        foreach (var suite in suites.EnumerateArray())
        {
            var f = suite.TryGetProperty("file", out var fe) && fe.ValueKind == JsonValueKind.String ? fe.GetString() : file;
            if (suite.TryGetProperty("specs", out var specs))
                foreach (var spec in specs.EnumerateArray())
                {
                    var ok = !spec.TryGetProperty("ok", out var okp) || okp.ValueKind != JsonValueKind.False;
                    var specFile = spec.TryGetProperty("file", out var sf) && sf.ValueKind == JsonValueKind.String ? sf.GetString() : f;
                    if (ok || specFile is null) continue;
                    failures.TryAdd(specFile, null);
                    failures[specFile] ??= TraceOf(spec);
                }
            if (suite.TryGetProperty("suites", out var nested)) Walk(nested, f, failures);
        }
    }

    private static string? TraceOf(JsonElement spec)
    {
        if (!spec.TryGetProperty("tests", out var tests)) return null;
        foreach (var test in tests.EnumerateArray())
            if (test.TryGetProperty("results", out var results))
                foreach (var result in results.EnumerateArray())
                    if (result.TryGetProperty("attachments", out var attachments))
                        foreach (var a in attachments.EnumerateArray())
                            if (a.TryGetProperty("name", out var n) && n.GetString() == "trace" && a.TryGetProperty("path", out var p))
                                return p.GetString();
        return null;
    }

    private static string Resolve(string reported, IReadOnlyCollection<string> frozenPaths)
    {
        var r = reported.Replace('\\', '/');
        return frozenPaths.FirstOrDefault(p => p == r)
            ?? frozenPaths.FirstOrDefault(p => p.EndsWith("/" + r, StringComparison.Ordinal))
            ?? r;
    }
}
