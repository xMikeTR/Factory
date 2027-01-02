using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Routing;
using Factory.Harness.Spending;
using Factory.Harness.Policy;

namespace Factory.S2;

/// Catalog routing for one run: routes every (task, role) pair, records the ladders and prices turns. Stateful (which run it
/// routed, the imported prices), so the services hold one instance; a `ForRepo` copy gets its own, seeded by `Copy`.
public sealed class RunRouting(FactoryServices svc)
{

    private string? _routedRun;

    /// A copy with what this one knows so far (the routed run, the prices read); each then loads and routes on its own. RunRouting
    /// reads only what every ForRepo copy of the services shares (settings, ledger, agents, routing setup), so the copy keeps `svc`.
    internal RunRouting Copy() => (RunRouting)MemberwiseClone();

    /// Routes every (task, role) pair of the run once, hands the ladders to the agents, and (when `logRows`) writes one
    /// `route` ledger row per pair. Throws FactoryRejectedException, listing the reasons, when a pair has no eligible
    /// model; nothing is written then. A no-op when routing is off. The seed is stable, so a resumed run (a new
    /// process) routes the same ladders again: it calls this with `logRows: false`.
    public async ValueTask RouteAsync(string runId, Handover handover, IEnumerable<PlannedTask> tasks, bool logRows, CancellationToken ct)
    {
        if (svc.Routing is not { } routing) return;
        // What the ledgers have shown so far; once routed, the route rows pin the ladders for this run (see EnsureRoutedAsync).
        var known = routing.Catalog.Select(m => m.Id).ToHashSet();
        var now = DateTimeOffset.UtcNow;
        var stats = await LearningReader.StatsAsync(svc.Settings.Workspace.StateDir, known.Contains, routing.Config.Learning, now, ct, svc.Settings.Workspace.RegistryPath);
        // Phase 4: imported prices replace the catalog's placeholders; the item's and the user's spend set the budget state.
        var (catalog, _) = BudgetStore.ApplyPrices(routing.Catalog, Prices, DateOnly.FromDateTime(now.UtcDateTime));
        var (budget, budgetWarnings) = await BudgetStateReader.ReadAsync(svc.Settings.Workspace.StateDir, svc.Ledger, CostBudgetPolicyFile.Load(svc.Settings.Workspace.RepoPath),
            handover.WorkItem is { } wi ? wi.Value : null, now, ct);
        foreach (var w in budgetWarnings) Console.Error.WriteLine("budget: " + w);
        var table = RunRouter.Route(runId, handover, tasks, catalog, routing.Config, stats: stats, budget: budget);
        svc.Agents.UseRouting(table, routing.ClientFor);
        _routedRun = runId;
        if (!logRows) return;
        var taskList = tasks.ToList();
        foreach (var row in table.Rows)
            await svc.LogAsync(runId, "route", LedgerKinds.Route,
                payload: JsonSerializer.Serialize(new { role = row.Role, size = row.Size, repo = RepoOfTask(handover, taskList, row.TaskId), risk = row.Risk, ladder = row.Ladder, warnings = row.Warnings, canary = row.Canary }),
                taskId: row.TaskId, ct: ct);
    }

    /// Imported prices (phase 4), read once per process; empty when nothing was imported, so no cost is recorded.
    private IReadOnlyList<PriceRow>? _prices;
    public IReadOnlyList<PriceRow> Prices => _prices ??= BudgetStore.LoadPrices(svc.Settings.Workspace.StateDir);

    /// The cost of a turn (the model id's catalog model name is what the import prices) at the price in force today; null when the model has no imported price (the row stays cost-less).
    public decimal? CostOf(string? modelId, Microsoft.Extensions.AI.UsageDetails? usage) =>
        modelId is null || usage is null ? null
            : BudgetStore.CostOf(Prices, svc.Routing?.Catalog.FirstOrDefault(m => m.Id == modelId)?.ModelName ?? modelId,
                usage.InputTokenCount ?? 0, usage.OutputTokenCount ?? 0, DateOnly.FromDateTime(DateTime.UtcNow));

    /// The repo a task works in (its elements' single repo, as `ValidatedPlan.RepoOf`); null when none, so the row omits nothing it knows.
    private static string? RepoOfTask(Handover handover, List<PlannedTask> tasks, string taskId)
    {
        var task = tasks.FirstOrDefault(t => t.Id.Value == taskId);
        if (task is null) return null;
        var repos = handover.Elements.Where(e => task.Elements.Contains(e.Id)).Select(e => e.Repo).Where(r => r is not null)
            .Select(r => r!.Value).Distinct().ToList();
        return repos.Count == 1 ? repos[0] : null;
    }

    /// Makes sure this process has the run's ladders (first thing of a wave, so a resumed run is routed). A run that
    /// already wrote `route` rows keeps exactly those ladders: learned stats move between processes, the run's
    /// ladders must not. A run with none (or naming a model the catalog dropped) is routed afresh and logged.
    public async ValueTask EnsureRoutedAsync(string runId, CancellationToken ct)
    {
        if (svc.Routing is not { } routing || _routedRun == runId) return;
        var recorded = new List<LedgerEvent>();
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
            if (e.Kind == LedgerKinds.Route) recorded.Add(e);
        if (RunRouter.Rebuild(recorded, routing.Catalog) is { } table)
        {
            svc.Agents.UseRouting(table, routing.ClientFor);
            _routedRun = runId;
            return;
        }
        await RouteAsync(runId, RunFiles.Handover(svc.Settings, runId), RunFiles.ValidatedPlan(svc.Settings, runId).Plan.Tasks, logRows: true, ct);
    }

}
