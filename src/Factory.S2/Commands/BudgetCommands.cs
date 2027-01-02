using Factory.Core;
using Factory.Harness;
using Factory.Harness.Governance;
using static Factory.S2.CliOptions;

namespace Factory.S2;

/// budget, budget-import and router-stats: what the runs spent and what the router learned from it. No agents, no model call.
public static class BudgetCommands
{
    /// factory-s2 budget: per-item token spend (every run whose handover names the item) against .factory/policy.yaml `budget:`. 0, or 2 when an item is over.
    public static async Task<int> BudgetAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(
            Required(i.Opts, "repo"), i.Opts.GetValueOrDefault("registry"), i.Opts.GetValueOrDefault("base"));
        var policy = Factory.Harness.Policy.BudgetPolicyFile.Load(Path.GetFullPath(Required(i.Opts, "repo")));
        using var spendLedger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        var spend = await Factory.Harness.Registry.ItemBudgetReport.SpendAsync(settings.Workspace.StateDir, spendLedger, i.Ct);
        var readings = Factory.Harness.Registry.ItemBudgetReport.Readings(policy, spend);
        await i.Out.WriteAsync(readings.Count == 0 ? "no item has a budget limit (set budget: in .factory/policy.yaml)\n"
            : Factory.Harness.Registry.ItemBudgetReport.Render(readings));
        if (i.Opts.TryGetValue("registry", out var registry) && !i.Opts.ContainsKey("no-report"))
            await Factory.Harness.Registry.ItemBudgetReport.WriteAsync(registry, readings, DateTimeOffset.UtcNow, i.Ct);
        return readings.Any(r => r.Status.IsExceeded) ? 2 : 0;
    }

    /// factory-s2 budget-import: the vendor-neutral import (schemas/budget-import.schema.json), prices and/or spend as CSV or JSON files.
    public static async Task<int> ImportAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), null, null);
        if (!i.Opts.ContainsKey("prices") && !i.Opts.ContainsKey("spend")) throw new FactoryRejectedException("nothing to import", ["pass --prices <file> and/or --spend <file>"]);
        var result = await Factory.Harness.Spending.BudgetStore.ImportAsync(settings.Workspace.StateDir,
            i.Opts.TryGetValue("prices", out var pf) ? await File.ReadAllTextAsync(pf, i.Ct) : null,
            i.Opts.TryGetValue("spend", out var sf) ? await File.ReadAllTextAsync(sf, i.Ct) : null,
            DateTimeOffset.UtcNow, i.Ct);
        if (result.Errors.Count > 0) throw new FactoryRejectedException("the budget import is invalid; nothing was imported", [.. result.Errors]);
        await i.Out.WriteLineAsync($"imported {result.PricesAdded} new price row(s), {result.SpendRows} spend row(s) into {Path.Combine(settings.Workspace.StateDir, "budget")}");
        return 0;
    }

    /// factory-s2 router-stats: what the run ledgers have taught the router, per model, role and size, with cost per success at catalog prices.
    public static async Task<int> RouterStatsAsync(CommandInput i)
    {
        var settings = FactorySettings.FromEnvironment(Required(i.Opts, "repo"), null, null);
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
        var catalog = Factory.Harness.Policy.CatalogFile.Load(env);
        if (catalog.Errors.Count > 0) throw new FactoryRejectedException("model catalog is invalid", [.. catalog.Errors]);
        var routing = Factory.Harness.Policy.RoutingPolicyFile.Load(Path.GetFullPath(Required(i.Opts, "repo")));
        var known = catalog.Models.Select(m => m.Id).ToHashSet();
        var stats = await Factory.Harness.Routing.LearningReader.StatsAsync(
            settings.Workspace.StateDir, known.Contains, routing.Learning, DateTimeOffset.UtcNow, i.Ct, settings.Workspace.RegistryPath);
        var (priced, unmatched) = Factory.Harness.Spending.BudgetStore.ApplyPrices(
            catalog.Models, Factory.Harness.Spending.BudgetStore.LoadPrices(settings.Workspace.StateDir), DateOnly.FromDateTime(DateTime.UtcNow));
        var rows = Factory.Harness.Routing.RouterStatsReport.Rows(stats, priced, i.Opts.GetValueOrDefault("role"));
        await i.Out.WriteAsync(Factory.Harness.Routing.RouterStatsReport.Render(rows, i.Opts.ContainsKey("json")));
        if (unmatched.Count > 0)
            await i.Error.WriteLineAsync("placeholder price (no imported price): " + string.Join(", ", unmatched) + "  (factory-s2 budget-import --prices <file>)");
        return 0;
    }
}
