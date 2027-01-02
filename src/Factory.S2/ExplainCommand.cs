using System.Text;
using Factory.Harness;

namespace Factory.S2;

/// `factory-s2 explain [run-id] [--repo <dir>] [--json] [--save]`: why a run ended the way it did, from its ledger rows alone.
/// Read-only (a run folder is written only with --save), no model, no network, no docker. The rules are `RunExplainer`'s, the same ones the registry's run_ended carries.
public static class ExplainCommand
{
    private static readonly HashSet<string> Flags = ["json", "save"];

    /// The run id given on the command line, if any: the first word that is not an option or an option's value.
    public static string? RunIdOf(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--"))
            {
                if (!Flags.Contains(args[i][2..]) && i + 1 < args.Length && !args[i + 1].StartsWith("--")) i++;
                continue;
            }
            return args[i];
        }
        return null;
    }

    public static async Task<int> RunAsync(string[] args, IReadOnlyDictionary<string, string> opts, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var settings = FactorySettings.FromEnvironment(opts.GetValueOrDefault("repo") ?? ".", opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));
        var ledgerPath = Path.Combine(settings.Workspace.StateDir, "ledger.jsonl");
        var given = RunIdOf(args) ?? opts.GetValueOrDefault("run-id");
        var latest = given is null;
        var runId = given ?? LatestRun(settings.Workspace.StateDir);
        if (runId is null)
        {
            error.WriteLine($"no runs in {Path.Combine(settings.Workspace.StateDir, "ledger.runs")}: nothing to explain (is --repo the code repo the run used?)");
            return 1;
        }
        var rows = new List<LedgerEvent>();
        using var ledger = new JsonlLedger(ledgerPath);
        await foreach (var e in ledger.ReadAsync(runId, ct)) rows.Add(e);
        if (rows.Count == 0)
        {
            error.WriteLine($"no ledger rows for run {runId} in {Path.Combine(settings.Workspace.StateDir, "ledger.runs")}");
            return 1;
        }

        var explanation = RunExplainer.Explain(rows);
        var notes = UiRouteCheck.NotesOf(rows);
        if (opts.ContainsKey("json"))
        {
            output.WriteLine(RunExplainer.ToJson(explanation));
            return 0;
        }
        var raw = new RawPaths(ledger.RunFile(runId), settings.Workspace.RunDir(runId), Path.Combine(settings.Workspace.StateDir, "worktrees", runId));
        if (opts.ContainsKey("save"))
        {
            Directory.CreateDirectory(settings.Workspace.RunDir(runId));
            var file = Path.Combine(settings.Workspace.RunDir(runId), "explain.md");
            await File.WriteAllTextAsync(file, Render(explanation, raw, latest, markdown: true, notes), ct);
            output.WriteLine(file);
            return 0;
        }
        output.Write(Render(explanation, raw, latest, markdown: false, notes));
        return 0;
    }

    /// The run whose ledger file was written last.
    public static string? LatestRun(string stateDir)
    {
        var dir = Path.Combine(stateDir, "ledger.runs");
        if (!Directory.Exists(dir)) return null;
        return new DirectoryInfo(dir).EnumerateFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => Path.GetFileNameWithoutExtension(f.Name)).FirstOrDefault();
    }

    public sealed record RawPaths(string Ledger, string RunFolder, string Worktrees);

    /// The line printed when a run ends badly. It must work as printed: --repo is added when the run's repo is not the current directory.
    public static string Hint(string runId, string repo, string? cwd = null)
    {
        var full = Path.GetFullPath(repo);
        var here = Path.GetFullPath(cwd ?? Directory.GetCurrentDirectory());
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var same = string.Equals(full.TrimEnd('/', '\\'), here.TrimEnd('/', '\\'), cmp);
        var quoted = full.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '$' or '&' or ';' or '(' or ')') ? "\"" + full.Replace("\"", "\\\"") + "\"" : full;
        return $"To see why: factory-s2 explain {runId}" + (same ? "" : $" --repo {quoted}");
    }

    private static string Outcome(RunExplanation e) => e.Status switch
    {
        "in_progress" => "not ended yet (still running, or the process stopped without recording an end)",
        "merged" or "auto_merge_enabled" or "ready_for_review" => "succeeded (" + e.Status + ")",
        "checkpoint" => "parked at a checkpoint: the run stopped for a person to look at it",
        "checkpoint_drift" => "parked at a checkpoint: registry main has moved since the design was approved",
        "parked" when e.Cause == "usage_limit" => "stopped on the model usage limit (parked: nothing failed, and nothing is lost)",
        "parked" when e.Cause == "paused" => "paused by you (parked: nothing failed, and nothing is lost)",
        "parked" => "parked: it waits for a person",
        "cancelled" => "cancelled",
        _ => "failed (" + e.Status + ")",
    };

    public static string Render(RunExplanation e, RawPaths raw, bool latest, bool markdown, IReadOnlyList<string>? notes = null)
    {
        var sb = new StringBuilder();
        string H(string t) => markdown ? $"\n## {t}\n" : $"\n{t}:";
        string B(string t) => markdown ? $"- {t}" : $"  - {t}";
        sb.AppendLine(markdown ? $"# Run {e.RunId}" : $"Run {e.RunId}" + (latest ? " (the latest run in this repo)" : ""));
        if (markdown && latest) sb.AppendLine("(the latest run in this repo)");

        var where = string.Join(", ", new[] { e.Stage is null ? null : $"stage {e.Stage}", e.Unit is null ? null : $"unit {e.Unit}", e.Task is null ? null : $"task {e.Task}" }.Where(x => x is not null));
        sb.AppendLine(H("Outcome"));
        sb.AppendLine(Outcome(e) + (where.Length > 0 ? $"; where it stopped: {where}" : ""));

        sb.AppendLine(H("Why"));
        sb.AppendLine(e.Summary + (e.Cause == "unknown" ? "" : $" [cause: {e.Cause}; to fix in: {e.FixIn}]"));
        foreach (var x in e.Evidence) sb.AppendLine(B(x));

        if (e.Next.Count > 0)
        {
            sb.AppendLine(H("What to do next"));
            for (var i = 0; i < e.Next.Count; i++) sb.AppendLine(markdown ? $"{i + 1}. {e.Next[i]}" : $"  {i + 1}. {e.Next[i]}");
        }

        sb.AppendLine(H("Timeline"));
        foreach (var group in e.Timeline.GroupBy(t => t.Task).OrderBy(g => g.Key is null ? 0 : 1))
        {
            sb.AppendLine(markdown ? $"\n### {(group.Key is null ? "Run" : "Task " + group.Key)}\n" : $"  {(group.Key is null ? "run" : "task " + group.Key)}");
            foreach (var t in group)
                sb.AppendLine((markdown ? "- " : "    ") + $"{DateTimeOffset.FromUnixTimeMilliseconds(t.Ts):HH:mm:ss} {t.Text}");
        }
        if (e.LastReply is { Length: > 0 } reply)
        {
            sb.AppendLine(H("Last model reply that held no tool call"));
            sb.AppendLine(markdown ? "```\n" + reply + "\n```" : "  " + reply);
        }

        if (notes is { Count: > 0 })
        {
            sb.AppendLine(H("Notes on the UI tests"));
            foreach (var n in notes) sb.AppendLine(B(n));
        }

        sb.AppendLine(H("Raw files"));
        sb.AppendLine(B($"ledger: {raw.Ledger}"));
        sb.AppendLine(B($"run folder: {raw.RunFolder}"));
        sb.AppendLine(B($"worktrees: {raw.Worktrees}"));
        return sb.ToString();
    }
}
