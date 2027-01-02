using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.S2.Git;
using Factory.S2.Setup;
using static Factory.S2.CliOptions;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// The gates `factory-s2 run` passes before any model call: what the handover proves and needs, the item's budget, and a repair's
/// setup. Each returns the refusal that ends the attempt, or null to go on.
internal static class RunPreflight
{
    /// The handover's contracts, UI contract, routes and client, its unproven criteria, and the runner image a UI handover needs.
    internal static async Task<RunOutcome?> HandoverGateAsync(RunCommand.RunArgs run, FactorySettings settings, Handover parsed, CancellationToken ct)
    {
        RequireContracts(parsed, Environment.GetEnvironmentVariable("FACTORY_CONTRACTS"), run.Error);
        RequireUiContract(parsed, run.Error);
        RequireUiRoutes(parsed);
        WarnUiClient(parsed, Environment.GetEnvironmentVariable("FACTORY_CODEGEN"), run.Error);
        return await UnprovenRefusalAsync(run, settings, parsed)
            ?? await StaleImageRefusalAsync(run, parsed)
            ?? await BrowserRefusalAsync(run, parsed, ct);
    }

    /// A criterion with a case that has no check of its own proves nothing: refused before any model call, like the budget gate (exit 4).
    /// A run that already has its plan has spent that call; it is not refused again on resume.
    private static async Task<RunOutcome?> UnprovenRefusalAsync(RunCommand.RunArgs run, FactorySettings settings, Handover parsed)
    {
        if (File.Exists(settings.Workspace.PlanPath(run.RunId))) return null;
        if (Core.UnprovenCriteriaRefusal(parsed) is { } unprovenText)
        {
            await run.Error.WriteLineAsync("refused: " + unprovenText);
            return new RunOutcome("refused", unprovenText, 4);
        }
        if (HandoverChecks.ChecksUnknown(parsed) is { } unknownChecks) await run.Error.WriteLineAsync("note: " + unknownChecks.Message);
        return null;
    }

    /// A stale runner image (no browser declared), found by the sandbox preflight: refused for a handover that binds UI pages, a warning otherwise.
    private static async Task<RunOutcome?> StaleImageRefusalAsync(RunCommand.RunArgs run, Handover parsed)
    {
        if (run.I.StaleImage is not { } stale) return null;
        if (!parsed.Ui.IsEmpty)
        {
            await run.Error.WriteLineAsync(stale.ToString());
            return new RunOutcome("refused", stale.ToString(), 2);
        }
        await run.Error.WriteLineAsync("warning: " + stale + " (this handover binds no UI pages, so the run goes on)");
        return null;
    }

    /// A handover that binds UI pages needs the browser: start it once in the runner image, the way task checks do, before any model call.
    private static async Task<RunOutcome?> BrowserRefusalAsync(RunCommand.RunArgs run, Handover parsed, CancellationToken ct)
    {
        if (parsed.Ui.IsEmpty) return null;
        var sandboxes = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX"));
        if (!sandboxes.Contains("docker") || sandboxes.Contains("local")) return null;
        if (await SandboxProbe.BrowserProblemAsync(ContainerEngine.Name, ContainerEngine.Image(Environment.GetEnvironmentVariable),
                Environment.GetEnvironmentVariable("FACTORY_CONTAINER_USER") is { Length: > 0 } cu ? cu : null, ct) is not { } noBrowser)
            return null;
        await run.Error.WriteLineAsync(noBrowser.ToString());
        return new RunOutcome("refused", noBrowser.ToString(), 2);
    }

    /// A new run for an item already over its token budget is refused (a resume of a started run is not new;
    /// started means the workflow copied the handover, so a refused attempt's result.json does not count).
    internal static async Task<RunOutcome?> BudgetGateAsync(RunCommand.RunArgs run, FactorySettings settings, string handoverPath, CancellationToken ct)
    {
        if (File.Exists(settings.Workspace.HandoverCopyPath(run.RunId)) || !File.Exists(handoverPath)) return null;
        using var handoverDoc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(handoverPath, ct));
        if (!handoverDoc.RootElement.TryGetProperty("workItem", out var wi) || wi.GetString() is not { Length: > 0 } workItem) return null;
        using var budgetLedger = new JsonlLedger(Path.Combine(settings.Workspace.StateDir, "ledger.jsonl"));
        var refusal = await Factory.Harness.Registry.ItemBudgetReport.GateAsync(
            settings.Workspace.StateDir, budgetLedger,
            Factory.Harness.Policy.BudgetPolicyFile.Load(settings.Workspace.RepoPath), workItem,
            run.Opts.GetValueOrDefault("registry"), DateTimeOffset.UtcNow, ct);
        refusal ??= await Factory.Harness.Spending.BudgetStateReader.RefusalAsync(
            settings.Workspace.StateDir, budgetLedger,
            Factory.Harness.Policy.CostBudgetPolicyFile.Load(settings.Workspace.RepoPath), workItem, DateTimeOffset.UtcNow, ct);
        if (refusal is null) return null;
        await run.Error.WriteLineAsync("refused: " + refusal);
        return new RunOutcome("refused", refusal, 4);
    }

    /// --repair: at most FACTORY_MAX_FIX_ROUNDS rounds, and only a run whose failures name a task; writes the repair the workflow reads.
    /// A repair already written (a resume) is not set up again.
    internal static async Task<RunOutcome?> RepairSetupAsync(RunCommand.RunArgs run, FactorySettings settings, FactoryServices services, CancellationToken ct)
    {
        if (run.RepairOf is not { } repairOf || File.Exists(settings.Workspace.RepairPath(run.RunId))) return null;
        var maxRounds = int.TryParse(Environment.GetEnvironmentVariable("FACTORY_MAX_FIX_ROUNDS"), out var mr) && mr > 0 ? mr : 2;
        if (Repair.RoundsRefusal(settings, repairOf, maxRounds) is { } tooMany)
        {
            await run.Error.WriteLineAsync("refused: " + tooMany);
            return new RunOutcome("refused", tooMany, 1);
        }
        var repair = await Repair.FromFailedRunAsync(services, repairOf, ct);
        if (repair is null)
        {
            var nothing = $"run {repairOf} recorded no acceptance, token-lint or CI failure that names a task: nothing to repair";
            await run.Error.WriteLineAsync(nothing);
            return new RunOutcome("refused", nothing, 1);
        }
        if (run.Opts.ContainsKey("diagnose"))
        {
            // A read-only agent explains each blamed task's failure from its trace (a paid call, so opt-in).
            await using var checkout = await services.Git.BaselineCheckoutAsync(run.RunId, ct, GitWorkspace.IntegrationBranch(repairOf));
            repair = await Factory.S2.Quality.InvestigationRunner.DiagnoseAsync(services, repair, checkout.Path, ct);
        }
        Directory.CreateDirectory(settings.Workspace.RunDir(run.RunId));
        await File.WriteAllTextAsync(settings.Workspace.RepairPath(run.RunId), System.Text.Json.JsonSerializer.Serialize(repair), ct);
        await run.Out.WriteLineAsync($"repairing {repairOf}: re-running {string.Join(", ", repair.Feedback.Keys)}");
        return null;
    }
}
