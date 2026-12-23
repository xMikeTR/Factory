namespace Factory.Harness.Registry;

/// The `run` command line as the user gave it, recorded on the run start row so designc can show the whole resume command.
public static class ResumeCommand
{
    private static readonly string[] SecretWords = ["token", "key", "secret", "password"];

    /// The command that resumes a run, as its last start row recorded it ("factory-s2 run ... --run-id X"); without one (an older row), the convention "re-run with --run-id X".
    public static string Line(IEnumerable<LedgerEvent> rows, string runId)
    {
        foreach (var row in rows.Reverse().Where(r => r.Kind == LedgerKinds.RunStarted && r.Payload is not null))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(row.Payload!);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("resume", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.Object
                    && r.TryGetProperty("args", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var args = a.EnumerateArray().Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String).Select(x => x.GetString()!).ToList();
                    if (args.Count > 0 && args.Count == a.GetArrayLength())
                        return "factory-s2 " + string.Join(" ", args.Select(Shell));
                }
            }
            catch (System.Text.Json.JsonException) { /* not a start row we can read: fall back */ }
            break;
        }
        return $"re-run with --run-id {runId}";
    }

    private static string Shell(string x) =>
        x.Length > 0 && x.All(c => !char.IsWhiteSpace(c) && c is not ('"' or '\\' or '\'')) ? x : "\"" + x.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// `args` as given (command first), without any option whose name looks like a secret (and its value), and with `--run-id <runId>` present.
    /// Options are `--name [value]`; a value never starts with `--` (as CliOptions parses them).
    public static string[] Args(IReadOnlyList<string> args, string runId)
    {
        var kept = new List<string>();
        var hasRunId = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var isOption = a.StartsWith("--");
            var hasValue = isOption && i + 1 < args.Count && !args[i + 1].StartsWith("--");
            var name = isOption ? a.TrimStart('-').Split('=')[0] : "";
            if (isOption && SecretWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                if (hasValue && !a.Contains('=')) i++;
                continue;
            }
            if (name == "run-id") hasRunId = true;
            kept.Add(a);
        }
        if (!hasRunId) kept.AddRange(["--run-id", runId]);
        return [.. kept];
    }
}
