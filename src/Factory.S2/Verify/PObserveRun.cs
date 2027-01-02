using System.Text.RegularExpressions;
using Factory.Core;

namespace Factory.S2.Verify;

/// PObserve over the run's logs, one `pobserve-check` per spec the handover lists (designc docs/p-conformance.md).
/// Each run is its own Verify row tagged with the spec, so the projector can write one `pobserve/<Spec>` check per spec.
public static class PObserveRun
{
    public const string DefaultLogs = "artifacts/test-logs";

    /// Where the handover's frozen `behaviour/` is copied under the worktree: it has to be inside the sandbox mount.
    public const string SpecsDir = ".factory-results/pobserve/specs";

    /// `FACTORY_POBSERVE_CMD`, when set, wins and runs as one command with no per-spec result. A handover that lists no spec runs nothing.
    public static async Task<List<VerifyOutcome>> RunAsync(FactoryServices svc, string runId, Handover handover, string workDir, TimeSpan timeout, CancellationToken ct,
        string stage = "integration_verify")
    {
        var s = svc.Settings;
        if (s.Verify.PObserveCommand is { } command)
            return [await svc.Verify.RunCommandAsync(runId, "PObserve", command, workDir, timeout, ct, stage: stage)];
        if (handover.PObserve.IsEmpty) return [];

        var scratch = Path.Combine(workDir, SpecsDir);
        var outcomes = new List<VerifyOutcome>();
        try
        {
            // A missing frozen behaviour/ leaves no scratch: pobserve-check then fails to find specs, which reads as "error", never a pass.
            var prepared = PModel.Prepare(Path.Combine(s.Workspace.RegistryRead, "handovers", handover.Id), scratch);
            var projects = prepared is null ? [] : PModel.Projects(prepared);
            foreach (var spec in handover.PObserve.OrderBy(p => p.Spec, StringComparer.Ordinal))
            {
                var dir = prepared is null ? SpecsDir : FolderOf(prepared, projects, spec.Spec) is { Length: > 0 } f ? $"{SpecsDir}/{f}" : SpecsDir;
                outcomes.Add(await svc.Verify.RunCommandAsync(runId, $"PObserve {spec.Spec}", $"pobserve-check \"{dir}\" {spec.Spec} \"{s.Verify.PObserveLogs}\"",
                    workDir, timeout, ct, stage: stage, spec: spec.Spec, logs: s.Verify.PObserveLogs));
            }
        }
        finally
        {
            var root = Path.Combine(workDir, ".factory-results", "pobserve");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        return outcomes;
    }

    /// The folder of the P project that holds the file declaring `spec` (pobserve-check reads the `.p` files of one folder), relative to the copy.
    static string? FolderOf(string scratch, IReadOnlyList<PModel.Project> projects, string spec)
    {
        var declaring = Directory.GetFiles(scratch, "*.p", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), $@"(^|[^\w.])spec\s+{Regex.Escape(spec)}\b"))
            .Select(f => Path.GetRelativePath(scratch, f).Replace('\\', '/')).Order(StringComparer.Ordinal).FirstOrDefault();
        if (declaring is null) return null;
        return projects.FirstOrDefault(p => p.Files.Contains(declaring))?.Folder
            ?? (declaring.Contains('/') ? declaring[..declaring.LastIndexOf('/')] : "");
    }
}
