using Factory.Harness;
using Factory.Harness.Governance;
using Factory.Harness.Registry;
using static Factory.S2.CliOptions;

namespace Factory.S2;

/// The commands that read or write the registry and the run ledger without running agents:
/// digest, pull-plan, metrics, compare-browser, parity-decisions, intake and gate-shadow.
public static class RegistryCommands
{
    /// factory-s2 digest: what needs a person, what failed a gate, what is done, what waits. 0, or 1 when rows failed or there are problems.
    public static async Task<int> DigestAsync(CommandInput i)
    {
        var (digest, problems) = await WorkDigestReport.BuildAsync(
            Required(i.Opts, "registry"), i.Opts.GetValueOrDefault("repo"), i.Opts.GetValueOrDefault("base") ?? "main",
            long.Parse(i.Opts.GetValueOrDefault("last-look") ?? "0", System.Globalization.CultureInfo.InvariantCulture), int.Parse(i.Opts.GetValueOrDefault("wip") ?? "3", System.Globalization.CultureInfo.InvariantCulture), i.Ct);
        await i.Out.WriteAsync(WorkDigestReport.Render(digest, problems));
        if (i.Opts.GetValueOrDefault("notify-state") is { } statePath) await NotifyAsync(i, statePath, digest);
        return digest.Failed.IsEmpty && problems.Count == 0 ? 0 : 1;
    }

    /// --notify-state <file>: print NOTIFY only for the alerts the file has not seen, then remember them.
    private static async Task NotifyAsync(CommandInput i, string statePath, Factory.Core.Digest digest)
    {
        var seen = File.Exists(statePath) ? (await File.ReadAllLinesAsync(statePath, i.Ct)).ToHashSet() : [];
        var fresh = Factory.Core.DigestModule.newAlerts(Microsoft.FSharp.Collections.SetModule.OfSeq(seen), digest);
        foreach (var key in fresh) await i.Out.WriteLineAsync("NOTIFY " + key);
        await File.AppendAllLinesAsync(statePath, fresh, i.Ct);
    }

    /// factory-s2 pull-plan --registry <dir> [--repo <dir>] [--base main] [--wip 3]: what to pull next, under the WIP limit.
    public static async Task<int> PullPlanAsync(CommandInput i)
    {
        var plan = await WorkDigestReport.PullPlanAsync(
            Required(i.Opts, "registry"), i.Opts.GetValueOrDefault("repo"), i.Opts.GetValueOrDefault("base") ?? "main",
            int.Parse(i.Opts.GetValueOrDefault("wip") ?? "3", System.Globalization.CultureInfo.InvariantCulture), i.Ct);
        await i.Out.WriteAsync(WorkDigestReport.RenderPullPlan(plan));
        return 0;
    }

    /// factory-s2 metrics --registry <dir> [--repo <dir>] [--base main]: flow metrics from the registry.
    public static async Task<int> MetricsAsync(CommandInput i)
    {
        var m = await WorkDigestReport.MetricsAsync(
            Required(i.Opts, "registry"), i.Opts.GetValueOrDefault("repo"), i.Opts.GetValueOrDefault("base") ?? "main", i.Ct);
        await i.Out.WriteAsync(WorkDigestReport.RenderMetrics(m));
        return 0;
    }

    /// factory-s2 compare-browser --repo . --runs id1,id2,...: each run's acting turns say which browser tool it had.
    public static async Task<int> CompareBrowserAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), null, null);
        using var ledger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        var stats = await BrowserToolComparison.CompareAsync(ledger, Required(i.Opts, "runs").Split(',', StringSplitOptions.RemoveEmptyEntries), i.Ct);
        await i.Out.WriteAsync(BrowserToolComparison.Render(stats));
        return 0;
    }

    /// factory-s2 parity-decisions --registry <dir>: one open needs_decision per scenario whose latest parity_result failed
    /// (build it like legacy, or ask the PO). 0 none raised, 2 some raised.
    public static async Task<int> ParityDecisionsAsync(CommandInput i)
    {
        var raised = await ParityDecisionReport.RaiseAsync(Required(i.Opts, "registry"), DateTimeOffset.UtcNow, i.Ct);
        await i.Out.WriteLineAsync(raised == 0 ? "no new uncovered parity differences" : $"{raised} needs_decision raised for failed parity scenarios");
        return raised == 0 ? 0 : 2;
    }

    /// factory-s2 intake: record an escaped bug against the registry. 0 recorded, 1 not closed (the reason is printed).
    public static async Task<int> IntakeAsync(CommandInput i)
    {
        var o = i.Opts;
        var why = await BugIntake.RecordAsync(
            Required(o, "registry"),
            new BugIntakeRequest(
                Required(o, "id"), Required(o, "summary"), Required(o, "spec"), Required(o, "origin"),
                Required(o, "ref"), o.GetValueOrDefault("gate") ?? "", o.GetValueOrDefault("strengthens"),
                o.GetValueOrDefault("caught-by")),
            DateTimeOffset.UtcNow, i.Ct);
        await i.Out.WriteLineAsync(why is null ? $"escape {o["id"]} recorded" : $"not closed: {why}");
        return why is null ? 0 : 1;
    }

    /// factory-s2 gate-shadow --cases <file> [--repo .]: run the Jira transition gate in shadow mode over the cases. 0 all agree, 2 otherwise.
    public static async Task<int> GateShadowAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(i.Opts.GetValueOrDefault("repo") ?? ".", null, null);
        using var shadowLedger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        var gate = new JiraTransitionGate(AcsToolPolicy.Load(Environment.GetEnvironmentVariable("FACTORY_POLICY_DIR") ?? AcsToolPolicy.DefaultDirectory),
            shadowLedger, enforce: false);
        var rows = await GateShadow.RunAsync(gate, "gate-shadow-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture),
            await File.ReadAllTextAsync(Required(i.Opts, "cases"), i.Ct));
        await i.Out.WriteAsync(GateShadow.Render(rows));
        return rows.All(r => r.Agrees) ? 0 : 2;
    }
}
