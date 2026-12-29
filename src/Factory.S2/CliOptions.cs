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
        var (errors, paths, sources) = HandoverChecks.References(handover, a, repoPath, registryPath);
        if (errors.Count > 0) throw new FactoryRejectedException("read-only references rejected", errors.Select(e => e.Message).ToArray());
        foreach (var (key, path) in paths.OrderBy(p => p.Key, StringComparer.Ordinal))
            log.WriteLine($"reference {key}: {path} (from {sources[key]})");
        return paths;
    }

    /// A new run on a frozen handover directory refuses when the registry holds a newer frozen handover of the same item.
    /// A resume of a started run (its handover copy exists) and `--allow-stale-handover` pass, the latter with a warning.
    public static void RequireNewestHandover(string handoverArg, string? registryPath, bool allowStale, bool resuming, TextWriter log)
    {
        if (resuming || HandoverChecks.Stale(handoverArg, registryPath) is not { } stale) return;
        if (allowStale) { log.WriteLine($"warning: a newer handover {Factory.Harness.Registry.StaleHandover.NewerThan(handoverArg, registryPath)} exists for {Factory.Harness.Registry.StaleHandover.ItemOf(handoverArg) ?? "the same item"}; running the older one (--{Factory.Harness.Registry.StaleHandover.Flag})"); return; }
        throw new FactoryRejectedException("stale handover", [stale.Message]);
    }

    /// FACTORY_CONTRACTS: `off`, `warn` (the default: say which agents have no contract) or `require` (refuse to start).
    public static void RequireContracts(Handover handover, string? mode, TextWriter warn)
    {
        var (issue, isError) = HandoverChecks.Contracts(handover, mode);
        if (issue is null) return;
        if (isError)
            throw new FactoryRejectedException("agent contracts required", handover.Uncovered.Select(a => $"{a} has no compiled contract: compile contracts in designc and freeze again").ToArray());
        warn.WriteLine($"warning: {issue.Message}");
    }

    /// A handover with in-scope UI elements and no screen for them runs no `ui:` check for those: say so (warning), or refuse when the registry
    /// requires UI. Called before any model call; the same rule `check` applies (HandoverChecks.UiContract).
    public static void RequireUiContract(Handover handover, TextWriter warn)
    {
        if (HandoverChecks.UiContract(handover) is not var (issue, isError)) return;
        if (isError) throw new FactoryRejectedException("UI contract required", [$"{issue.Message}. {issue.Fix}"]);
        warn.WriteLine($"warning: {issue.Message}");
    }

    /// A screen whose arrow to the API names no operation gets no generated client: said on stderr, never stopping the run. Silent when FACTORY_CODEGEN=off.
    public static void WarnUiClient(Handover handover, string? codegen, TextWriter warn)
    {
        if (string.Equals(codegen, "off", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var issue in UiClientCheck.Advisories(handover)) warn.WriteLine($"warning: {issue.Message}. {issue.Fix}");
    }

    /// A state that needs a write with no data to send, and no route in the design that has any: refused before any model call (`check` says the same).
    public static void RequireUiRoutes(Handover handover)
    {
        var issues = UiRouteCheck.Errors(handover);
        if (issues.Count > 0) throw new FactoryRejectedException("UI write has no data", issues.Select(i => $"{i.Message}. {i.Fix}").ToArray());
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

    /// `check`'s arguments: flags that take a value, the boolean `--json`, and the one positional (the handover). `--reference` repeats and is left to ReferenceFlags.
    public static HandoverCheck.Input CheckInput(string[] a)
    {
        var values = new Dictionary<string, string>();
        string? positional = null;
        for (var i = 0; i < a.Length; i++)
        {
            if (!a[i].StartsWith("--")) { if (positional is not null) throw new ArgumentException($"unexpected argument '{a[i]}'"); positional = a[i]; continue; }
            var key = a[i][2..];
            if (key is "json") continue;
            if (key is not ("elements" or "handover-yaml" or "registry" or "repo" or "reference")) throw new ArgumentException($"unknown option --{key} for check");
            if (i + 1 >= a.Length) throw new ArgumentException($"--{key} needs a value");
            if (key != "reference") values[key] = a[i + 1];
            i++;
        }
        return new HandoverCheck.Input(positional, values.GetValueOrDefault("elements"), values.GetValueOrDefault("handover-yaml"),
            values.GetValueOrDefault("registry"), values.GetValueOrDefault("repo"), a);
    }

    public static string Required(Dictionary<string, string> opts, string name) =>
        opts.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is required");

    public static Dictionary<string, string> ParseOptions(string[] a)
    {
        var d = new Dictionary<string, string>();
        for (var i = 0; i < a.Length; i++)
        {
            if (!a[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var key = a[i][2..];
            var hasValue = i + 1 < a.Length && !a[i + 1].StartsWith("--", StringComparison.Ordinal);
            d[key] = hasValue ? a[++i] : "true";
        }
        return d;
    }
}
