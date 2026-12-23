using Factory.Core;
using Factory.Harness;

namespace Factory.S2;

/// Before any model call: can the frozen acceptance checks start in the repo that holds the UI? Reads the base branch's package.json and
/// config files and the frozen spec files (the run's own copy, or the `.specs` folder beside a frozen handover JSON). Never installs anything.
/// The judgement is Core's RunnableChecks; this reads the files it needs. `doctor` asks the same question of the newest frozen handover.
public static class RunnableChecksPreflight
{
    /// The refusal text, or null when the checks can start (or the handover has no acceptance specs).
    public static async Task<string?> RefusalAsync(string repoDir, string baseBranch, string command, string specsFolder, Handover handover, CancellationToken ct)
    {
        if (handover.AcceptanceSpecs.IsEmpty || !Directory.Exists(specsFolder)) return null;
        var specs = new List<(string, string)>();
        foreach (var s in handover.AcceptanceSpecs)
        {
            var file = Path.Combine(specsFolder, s.Path);
            if (File.Exists(file)) specs.Add((s.Path, await File.ReadAllTextAsync(file, ct)));
        }
        var package = await BaseFileAsync(repoDir, baseBranch, "package.json", ct);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in RunnableChecks.configCandidates)
            if (await BaseFileAsync(repoDir, baseBranch, candidate, ct) is not null) present.Add(candidate);
        var issues = RunnableChecks.issues(command, Microsoft.FSharp.Collections.ListModule.OfSeq(specs.Select(s => Tuple.Create(s.Item1, s.Item2))),
            package is null ? Microsoft.FSharp.Core.FSharpOption<string>.None : Microsoft.FSharp.Core.FSharpOption<string>.Some(package),
            Microsoft.FSharp.Core.FuncConvert.FromFunc<string, bool>(present.Contains));
        return issues.IsEmpty ? null : RunnableChecks.message(issues);
    }

    private static async Task<string?> BaseFileAsync(string repoDir, string baseBranch, string path, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("git", ["show", $"{baseBranch}:{path}"], repoDir, TimeSpan.FromSeconds(30), ct: ct);
        return r.Succeeded ? r.Output : null;
    }
}
