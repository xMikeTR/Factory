using Factory.Core;
using Factory.Harness;
using Factory.Harness.Governance;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.Harness.Telemetry;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Quality;
using Factory.S2.Teams;
using Factory.S2.Verify;

namespace Factory.S2;

using Core = Factory.Core.Core;

/// Command-line parsing and the checks every command shares.
public static class CliOptions
{
    public static PlanValidation Validate(Dictionary<string, string> opts) =>
        Core.ValidatePlan(
            Core.ParseHandover(File.ReadAllText(Required(opts, "handover"))),
            File.ReadAllText(Required(opts, "plan")));

    /// Every `--reference key=path` (the flag repeats, which ParseOptions cannot carry).
    public static Factory.Harness.Registry.ReferenceBindings.Parsed ReferenceFlags(string[] a) =>
        Factory.Harness.Registry.ReferenceBindings.Parse(
            a.Select((x, i) => (x, i)).Where(t => t.x == "--reference" && t.i + 1 < a.Length).Select(t => a[t.i + 1]));

    /// A run whose handover names references starts only when each is bound to a folder outside the repo, and no other is.
    /// A key with no `--reference` flag falls back to `references.<key>.path` in the registry's designc.json; a flag wins.
    /// Returns the bindings to run with and says on `log` where each came from.
    public static IReadOnlyDictionary<string, string> RequireReferences(Handover handover, string[] a, string repoPath, string? registryPath, TextWriter log)
    {
        var flags = ReferenceFlags(a);
        var merged = Factory.Harness.Registry.ReferenceBindings.Merge(handover.References, flags.Bindings, registryPath);
        var checkedRefs = Factory.Harness.Registry.ReferenceBindings.Check(handover.References, merged.Bindings, repoPath);
        var errors = flags.Errors.Concat(checkedRefs.Errors).ToList();
        if (errors.Count > 0) throw new FactoryRejectedException("read-only references rejected", errors.ToArray());
        foreach (var (key, path) in checkedRefs.Paths.OrderBy(p => p.Key, StringComparer.Ordinal))
            log.WriteLine($"reference {key}: {path} (from {merged.Sources[key]})");
        return checkedRefs.Paths;
    }

    /// A new run on a frozen handover directory refuses when the registry holds a newer frozen handover of the same item.
    /// A resume of a started run (its handover copy exists) and `--allow-stale-handover` pass, the latter with a warning.
    public static void RequireNewestHandover(string handoverArg, string? registryPath, bool allowStale, bool resuming, TextWriter log)
    {
        if (resuming || !Directory.Exists(handoverArg)) return;
        if (Factory.Harness.Registry.StaleHandover.NewerThan(handoverArg, registryPath) is not { } newer) return;
        var item = Factory.Harness.Registry.StaleHandover.ItemOf(handoverArg) ?? "the same item";
        if (allowStale) { log.WriteLine($"warning: a newer handover {newer} exists for {item}; running the older one (--{Factory.Harness.Registry.StaleHandover.Flag})"); return; }
        throw new FactoryRejectedException("stale handover", [Factory.Harness.Registry.StaleHandover.Message(newer, item)]);
    }

    /// FACTORY_CONTRACTS: `off`, `warn` (the default: say which agents have no contract) or `require` (refuse to start).
    public static void RequireContracts(Handover handover, string? mode, TextWriter warn)
    {
        mode = string.IsNullOrWhiteSpace(mode) ? "warn" : mode.Trim().ToLowerInvariant();
        if (mode is not ("off" or "warn" or "require")) throw new ArgumentException($"FACTORY_CONTRACTS must be off, warn or require, not '{mode}'");
        if (mode == "off" || handover.Uncovered.IsEmpty) return;
        var uncovered = handover.Uncovered.ToArray();
        if (mode == "require")
            throw new FactoryRejectedException("agent contracts required", uncovered.Select(a => $"{a} has no compiled contract: compile contracts in designc and freeze again").ToArray());
        warn.WriteLine($"warning: no compiled contract for {string.Join(", ", uncovered)} (FACTORY_CONTRACTS=require refuses this)");
    }

    /// `--github` (gh CLI) or `--azdo` (az CLI, Azure DevOps Repos); null for neither, a dry run. Both is refused.
    public static IMergedPullRequests? PullRequestHost(Dictionary<string, string> opts, string repoPath) =>
        (opts.ContainsKey("github"), opts.ContainsKey("azdo")) switch
        {
            (true, true) => throw new ArgumentException("--github and --azdo are exclusive: name the one PR host the repo uses"),
            (true, false) => new GhCliPullRequests(repoPath),
            (false, true) => new AzCliPullRequests(repoPath),
            _ => null,
        };

    public static string Required(Dictionary<string, string> opts, string name) =>
        opts.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is required");

    public static Dictionary<string, string> ParseOptions(string[] a)
    {
        var d = new Dictionary<string, string>();
        for (var i = 0; i < a.Length; i++)
        {
            if (!a[i].StartsWith("--")) continue;
            var key = a[i][2..];
            var hasValue = i + 1 < a.Length && !a[i + 1].StartsWith("--");
            d[key] = hasValue ? a[++i] : "true";
        }
        return d;
    }
}
