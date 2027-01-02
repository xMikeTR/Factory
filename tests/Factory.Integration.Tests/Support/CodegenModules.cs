using Factory.Core;
using Factory.S2;

namespace Factory.Integration.Tests.Support;

/// The codegen modules built from a harness's services: the same groups and adapters the executors pass, nothing more.
internal static class CodegenModules
{
    public static CodegenPhase CodegenOf(this FactoryServices svc) =>
        new(svc.Settings.Codegen, svc.Settings.Workspace, svc.CodeGenerator, svc.Git, svc.RepoGits, svc.Ledger);

    public static IReadOnlyList<(string Repo, IReadOnlyList<string> Drift)> DriftOf(this FactoryServices svc, string runId) =>
        CodegenPhase.Drift(svc.Settings.Workspace, svc.Git, svc.RepoGits, runId);

    public static Task SeedSkeletonsAsync(this FactoryServices svc, string runId, Handover handover, CancellationToken ct) =>
        SkeletonSeed.SeedAsync(svc.Settings.Codegen, svc.Settings.Workspace, svc.Git, svc.RepoGits, svc.Ledger, runId, handover, ct);
}
