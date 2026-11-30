using System.Text.Json;
using Factory.Core;
using Factory.Harness;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// The baseline probe (FACTORY_PROBE=1, default off): before the planner drafts, each in-scope element's frozen
/// `fail_to_pass` tests (designc tests.json) run on a throwaway checkout of the base branch. An element whose every test
/// already passes is "satisfied"; the planner is told, and the plan validator refuses a task that only touches satisfied
/// elements unless its instructions start "SATISFIED:". The probe writes probe.json in the run dir and one `probe`
/// ledger row; it never marks work done. Pure judgement in Core/Probe.fs.
public static class BaselineProbe
{
    public static bool On => Environment.GetEnvironmentVariable("FACTORY_PROBE") == "1";

    public static string PathOf(FactorySettings s, string runId) => Path.Combine(s.RunDir(runId), "probe.json");

    private static TimeSpan Timeout =>
        TimeSpan.FromMinutes(int.TryParse(Environment.GetEnvironmentVariable("FACTORY_PROBE_TIMEOUT_MIN"), out var m) && m > 0 ? m : 10);

    /// Runs the probe once per run (a resume reuses probe.json). `handoverPath` is the frozen handover folder when it is one:
    /// frozen test files it holds (tests/acceptance/**, ui-contract/tests/**) are copied into the checkout when the base lacks
    /// them, as the run itself will be judged by them. Returns probe.json's text, or null when the probe did not run.
    public static async Task<string?> RunAsync(FactoryServices svc, string runId, Handover handover, string handoverPath, CancellationToken ct)
    {
        if (!On) return null;
        var path = PathOf(svc.Settings, runId);
        if (File.Exists(path)) return await File.ReadAllTextAsync(path, ct);
        if (svc.IsSplit)
        {
            await svc.LogAsync(runId, "probe", LedgerKinds.Probe, outcome: "skipped",
                payload: JsonSerializer.Serialize(new { reason = "split repos: the probe runs on a single repo only for now" }), ct: ct);
            return null;
        }

        var checks = Core.ProbeChecks(handover);
        var outcomes = new List<VerifyOutcome>();
        string commit;
        await using (var checkout = await svc.Git.BaselineCheckoutAsync(runId, ct, svc.Settings.BaseBranch))
        {
            commit = await svc.Git.HeadAsync(checkout.Path, ct);
            foreach (var pair in checks)
                foreach (var check in pair.Item2)
                {
                    Seed(handoverPath, checkout.Path, check.Path);
                    outcomes.Add(await svc.Verify.RunCommandAsync(runId, check.Name, check.Command, checkout.Path, Timeout, ct, stage: "probe"));
                }
        }

        var json = Core.JudgeProbe(handover, commit, checks, outcomes);
        await File.WriteAllTextAsync(path, json, ct);
        await svc.LogAsync(runId, "probe", LedgerKinds.Probe, outcome: "judged", payload: json, ct: ct);
        return json;
    }

    /// The probe's planner brief section, or null.
    public static string? Brief(FactorySettings s, string runId) =>
        File.Exists(PathOf(s, runId)) ? Core.ProbeBrief(File.ReadAllText(PathOf(s, runId))) : null;

    /// The probe's plan errors (empty when the probe did not run).
    public static string[] PlanErrors(FactorySettings s, string runId, string planJson) =>
        File.Exists(PathOf(s, runId)) ? Core.ProbePlanErrors(File.ReadAllText(PathOf(s, runId)), planJson) : [];

    /// Copies one frozen test file from the handover folder into the checkout, only when the checkout has none at that path.
    /// Paths stay inside both roots; anything else is left alone (the check then fails as not satisfied, which is safe).
    private static void Seed(string handoverPath, string checkout, string rel)
    {
        if (!Directory.Exists(handoverPath) || Path.IsPathRooted(rel) || rel.Split('/').Contains("..")) return;
        var from = Path.GetFullPath(Path.Combine(handoverPath, rel));
        var to = Path.GetFullPath(Path.Combine(checkout, rel));
        if (!from.StartsWith(Path.GetFullPath(handoverPath) + Path.DirectorySeparatorChar) || !to.StartsWith(Path.GetFullPath(checkout) + Path.DirectorySeparatorChar)) return;
        if (!File.Exists(from) || File.Exists(to)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to);
    }
}
