using System.Text.Json;
using Factory.Core;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// The run folder's files, re-read from disk.
public static class RunFiles
{
    /// Handover and plan are re-read and re-validated from disk at each step rather than carried
    /// in messages: messages stay small and serialisable for checkpoints, and a resumed run
    /// re-checks its inputs instead of trusting them.
    public static Handover Handover(FactorySettings settings, string runId) => Handover(settings.Workspace, runId);

    public static Handover Handover(WorkspaceSettings workspace, string runId) =>
        UiContractSeed.WithLayoutPlaces(UiContractSeed.WithMachineFiles(Core.ParseHandover(File.ReadAllText(workspace.HandoverCopyPath(runId))), workspace.RunDir(runId)), workspace.RunDir(runId));


    /// Re-reads the stored plan at every step, so it does not apply the page rule: that is checked once, when the plan is made (the base
    /// branch lacks the half-built work of a resumed run, and a resumed run must not be refused for it).
    public static ValidatedPlan ValidatedPlan(FactorySettings settings, string runId) => ValidatedPlan(settings.Workspace, runId);

    public static ValidatedPlan ValidatedPlan(WorkspaceSettings workspace, string runId)
    {
        var validation = Core.ValidatePlan(Handover(workspace, runId), File.ReadAllText(workspace.PlanPath(runId)), workspace.RepoNames);
        return validation.IsValid
            ? validation.Plan
            : throw new FactoryRejectedException("stored plan no longer validates", validation.Errors);
    }

    public static DispatchPlan Dispatch(FactorySettings settings, string runId) => Core.Dispatch(ValidatedPlan(settings, runId));

    /// The task ids a regeneration run re-runs; null when every task runs (not a regeneration).
    public static IReadOnlySet<string>? Rerun(FactorySettings settings, string runId) =>
        File.Exists(settings.Workspace.RegenerationPath(runId))
            ? JsonSerializer.Deserialize<RegenerationFile>(File.ReadAllText(settings.Workspace.RegenerationPath(runId)))!.Rerun.ToHashSet()
            : null;

}
