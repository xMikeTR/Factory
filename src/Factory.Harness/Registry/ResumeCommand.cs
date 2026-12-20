namespace Factory.Harness.Registry;

/// The `run` command line as the user gave it, recorded on the run start row so designc can show the whole resume command.
public static class ResumeCommand
{
    private static readonly string[] SecretWords = ["token", "key", "secret", "password"];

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
