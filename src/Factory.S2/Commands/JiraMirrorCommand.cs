using Factory.Core;
using Factory.Harness.Registry;
using static Factory.S2.CliOptions;

namespace Factory.S2;

/// factory-s2 jira-mirror --registry r --snapshot jira.json [--state jira-mirrored.json] [--applied] [--no-flag] [--apply [--comment]]
/// snapshot = { "DEMO-7": "In Progress" }, the issues' current statuses. Prints the transitions the ledger implies; S2 writes
/// nothing to Jira unless --apply. Drift (a status the mirror did not write) is never overwritten and is flagged to a person
/// (item_awaiting_human) unless --no-flag. --comment: with --apply, each issue moved also gets a comment with the item's commit
/// and latest gate results; without --apply it prints the comment it would post. --applied records the planned transitions as
/// mirrored. With JIRA_URL + JIRA_TOKEN (+ JIRA_USER for Cloud) set, statuses are read over REST and --apply moves the issues;
/// without them --snapshot is required.
public static class JiraMirrorCommand
{
    public static async Task<int> RunAsync(CommandInput i)
    {
        var rest = JiraRestClient.FromEnvironment(RunCommands.ProcessEnvironment());
        if (i.Opts.ContainsKey("apply") && rest is null)
        {
            await i.Error.WriteLineAsync("--apply needs JIRA_URL and JIRA_TOKEN (and JIRA_USER for Jira Cloud) in the environment");
            return 1;
        }
        var snapshot = await SnapshotAsync(i.Opts, rest);
        if (snapshot is null)
        {
            await i.Error.WriteLineAsync("give --snapshot jira.json, or set JIRA_URL and JIRA_TOKEN to read statuses over REST");
            return 1;
        }
        var registry = Required(i.Opts, "registry");
        var statePath = i.Opts.GetValueOrDefault("state") ?? Path.Combine(registry, "ledger", "jira-mirrored.json");
        var mirrored = await JiraMirrorReport.ReadMapAsync(statePath, CancellationToken.None);
        var plan = await JiraMirrorReport.PlanAsync(registry, i.Opts.GetValueOrDefault("repo"), i.Opts.GetValueOrDefault("base") ?? "main", snapshot, mirrored, CancellationToken.None);
        await i.Out.WriteAsync(JiraMirrorReport.Render(plan));
        var drift = plan.OfType<MirrorAction.Drift>().Count();
        if (drift > 0 && !i.Opts.ContainsKey("no-flag"))
            await JiraMirrorReport.FlagDriftAsync(registry, plan, DateTimeOffset.UtcNow, CancellationToken.None);
        if (i.Opts.ContainsKey("comment") && !i.Opts.ContainsKey("apply")) await PrintWouldCommentAsync(i, registry, plan);
        if (i.Opts.ContainsKey("apply") && rest is not null && await ApplyAsync(i, rest, registry, plan, mirrored, statePath) && drift == 0) return 1;
        if (i.Opts.ContainsKey("applied")) await MarkAppliedAsync(plan, mirrored, statePath);
        return drift > 0 ? 2 : 0;
    }

    /// The issues' statuses: from --snapshot when given, else read over REST. Null when neither is possible.
    public static async Task<Dictionary<string, string>?> SnapshotAsync(Dictionary<string, string> opts, JiraRestClient? rest)
    {
        if (opts.TryGetValue("snapshot", out var snapshotPath)) return await JiraMirrorReport.ReadMapAsync(snapshotPath, CancellationToken.None);
        if (rest is null) return null;
        var snapshot = new Dictionary<string, string>();
        foreach (var k in await JiraMirrorReport.KeysAsync(Required(opts, "registry"), CancellationToken.None))
            if (await rest.StatusAsync(k, CancellationToken.None) is { } s) snapshot[k] = s;
        return snapshot;
    }

    private static async Task PrintWouldCommentAsync(CommandInput i, string registry, IEnumerable<MirrorAction> plan)
    {
        foreach (var t in plan.OfType<MirrorAction.Transition>())
        {
            var evidence = await JiraMirrorReport.EvidenceAsync(registry, t.item, t.target, CancellationToken.None);
            await i.Out.WriteLineAsync($"  would comment on {t.key}:\n" + string.Join('\n', evidence.Split('\n').Select(l => "    " + l)));
        }
    }

    /// Moves the issues, records what moved, and says so. True when some moves failed.
    private static async Task<bool> ApplyAsync(CommandInput i, JiraRestClient rest, string registry, IEnumerable<MirrorAction> plan,
        Dictionary<string, string> mirrored, string statePath)
    {
        var (moved, failed) = await JiraMirrorReport.ApplyAsync(rest, plan, CancellationToken.None,
            i.Opts.ContainsKey("comment") ? (t, ct) => JiraMirrorReport.EvidenceAsync(registry, t.item, t.target, ct) : null);
        foreach (var (k, s) in moved) { mirrored[k] = s; await i.Out.WriteLineAsync($"  moved  {k} -> {s}"); }
        foreach (var f in failed) await i.Error.WriteLineAsync("  FAILED " + f);
        await File.WriteAllTextAsync(statePath, System.Text.Json.JsonSerializer.Serialize(mirrored));
        return failed.Count > 0;
    }

    private static async Task MarkAppliedAsync(IEnumerable<MirrorAction> plan, Dictionary<string, string> mirrored, string statePath)
    {
        foreach (var t in plan.OfType<MirrorAction.Transition>()) mirrored[t.key] = t.target;
        await File.WriteAllTextAsync(statePath, System.Text.Json.JsonSerializer.Serialize(mirrored));
    }
}
