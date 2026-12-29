using System.Text.Json;
using Factory.Core;
using Factory.Harness.Sandbox;

namespace Factory.S2.Quality;

/// Import edges between the repo's TypeScript/JavaScript files, read from dependency-cruiser (in the runner image). Packages,
/// node built-ins and imports it could not resolve are not edges. No report (tool missing or crashed) reads as no edges.
public static class TsImportEdges
{
    private const string Command = "depcruise --no-config --output-type json --ts-pre-compilation-deps "
        + "$([ -f tsconfig.json ] && echo --ts-config tsconfig.json) --exclude '(^|/)(node_modules|dist|build|coverage|bin|obj|\\.git)/' .";

    private static readonly System.Text.RegularExpressions.Regex Report = new(@"\{\s*""modules""");

    public static async Task<IReadOnlyList<CodeEdge>> ReadAsync(ICommandSandbox sandbox, string worktree, CancellationToken ct)
    {
        var r = await sandbox.RunAsync(Command, worktree, TimeSpan.FromMinutes(3), new Dictionary<string, string>(), ct);
        var start = Report.Match(r.Output);
        if (!start.Success) return [];
        try { return Parse(r.Output[start.Index..]); }
        catch (JsonException) { return []; }
    }

    /// Like ReadAsync, but a timeout, a nonzero exit, a missing report or a report that does not parse throws InvalidOperationException instead of
    /// reading as "no edges": a gate that passes because the tool broke is worse than one that stops.
    public static async Task<IReadOnlyList<CodeEdge>> ReadStrictAsync(ICommandSandbox sandbox, string worktree, CancellationToken ct)
    {
        var r = await sandbox.RunAsync(Command, worktree, TimeSpan.FromMinutes(3), new Dictionary<string, string>(), ct);
        if (r.TimedOut) throw new InvalidOperationException($"depcruise timed out in {worktree}");
        // depcruise exits with its error-severity rule violations. Command runs with --no-config, so no ruleset applies and any
        // nonzero exit is the tool failing, even when it printed something that parses.
        if (r.ExitCode != 0) throw new InvalidOperationException($"depcruise exited {r.ExitCode} in {worktree}: {r.Tail(300)}");
        var start = Report.Match(r.Output);
        if (!start.Success) throw new InvalidOperationException($"depcruise gave no report in {worktree} (exit {r.ExitCode}): {r.Tail(300)}");
        try { return Parse(r.Output[start.Index..]); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or NullReferenceException)
        { throw new InvalidOperationException($"depcruise report in {worktree} is not readable: {e.Message}"); }
    }

    public static IReadOnlyList<CodeEdge> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        var edges = new List<CodeEdge>();
        if (!doc.RootElement.TryGetProperty("modules", out var modules)) return edges;
        foreach (var m in modules.EnumerateArray())
        {
            var source = m.GetProperty("source").GetString()!;
            if (!m.TryGetProperty("dependencies", out var deps)) continue;
            foreach (var d in deps.EnumerateArray())
            {
                var resolved = d.GetProperty("resolved").GetString()!;
                if (d.GetProperty("coreModule").GetBoolean() || d.GetProperty("couldNotResolve").GetBoolean()
                    || resolved.StartsWith("node_modules/") || resolved.Contains("/node_modules/")
                    // The Factory's generated page machine is not the agent's code: an import of it is not coupling.
                    || UiMachineFile.isGenerated(resolved) || UiMachineFile.isGenerated(source)) continue;
                edges.Add(new CodeEdge(source, resolved));
            }
        }
        return edges.Distinct().ToList();
    }
}
