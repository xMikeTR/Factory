using Factory.Harness.Telemetry;
using Factory.S2.Executors;
using Microsoft.Agents.AI.Workflows;

namespace Factory.S2;

/// The System 2 outer workflow:
///
///   Planner ⇄ PlanValidator → Dispatcher ⇄ Waves
///                                 ↓
///                        IntegrationVerify → Merge ⇄ [merge-approval]
///   (Planner | Waves | IntegrationVerify | Merge) → Finalize
///
/// Only the planner and the team loop inside Waves call models; every other node is deterministic.
public static class S2Workflow
{
    public static Workflow Build(FactoryServices svc)
    {
        var planner = new PlannerExecutor(svc);
        var validator = new PlanValidatorExecutor(svc);
        var dispatcher = new DispatchExecutor(svc);
        var waves = new WaveExecutor(svc);
        var integration = new IntegrationVerifyExecutor(svc);
        var merge = new MergeExecutor(svc);
        var finalize = new FinalizeExecutor(svc);

        var mergeApproval = RequestPort.Create<MergeApprovalRequest, MergeApprovalResponse>("merge-approval");

        // One typed edge per message: an executor's SendsMessage list and these edges must agree,
        // and a message with no edge is a build-time error in MAF rather than a silent drop.
        return new WorkflowBuilder(planner)
            .ForwardMessage<PlanDraft>(planner, validator)
            .ForwardMessage<RunFinished>(planner, finalize)
            .ForwardMessage<PlanRejected>(validator, planner)
            .ForwardMessage<PlanAccepted>(validator, dispatcher)
            .ForwardMessage<WaveReady>(dispatcher, waves)
            .ForwardMessage<IntegrationReady>(dispatcher, integration)
            .ForwardMessage<WaveCompleted>(waves, dispatcher)
            .ForwardMessage<RunFinished>(waves, finalize)
            .ForwardMessage<IntegrationVerified>(integration, merge)
            .ForwardMessage<RunFinished>(integration, finalize)
            .ForwardMessage<MergeApprovalRequest>(merge, mergeApproval)
            .ForwardMessage<RunFinished>(merge, finalize)
            .ForwardMessage<MergeApprovalResponse>(mergeApproval, merge)
            .WithOutputFrom(finalize)
            .Build();
    }

}

/// Runs the workflow and answers RequestPort requests. This file and S2Workflow.Build are the only
/// places that touch MAF's run-time API, so a MAF upgrade is a two-file change.
///
/// Resume: every executor is idempotent against the run directory, git and the ledger, so
/// re-running `factory-s2 run --run-id <same id>` picks up where it stopped (plan reused, finished
/// tasks replay to Passed, merges are no-ops). MAF checkpointing (CheckpointManager) can be layered
/// on to also restore in-flight requests without re-deriving them; add it once the spike confirms
/// the checkpoint API for your version (see the open decision on the checkpoint store).
public static class WorkflowHost
{
    public static async Task<RunFinished?> RunAsync(Workflow workflow, StartRun start, IHumanChannel human, CancellationToken ct)
    {
        using var span = FactoryTelemetry.StartRun(start.RunId);
        try { return await RunCoreAsync(workflow, start, human, ct); }
        finally { await AcceptanceBaseline.AbandonAsync(start.RunId); } // a run that ended before dispatch took the baseline: stop and await it
    }

    private static async Task<RunFinished?> RunCoreAsync(Workflow workflow, StartRun start, IHumanChannel human, CancellationToken ct)
    {
        await using StreamingRun run = await InProcessExecution.RunStreamingAsync(workflow, start, cancellationToken: ct);

        // An executor that throws may end the stream with a workflow error or with nothing at all: either
        // way its exception is the reason, so result.json and the registry say why, not only stderr.
        string? failure = null;
        // The model account's usage limit, hit in an executor outside a team (the planner, a reviewer, the merge), is not a workflow error:
        // it is thrown on as itself, so the caller ends the run as parked with its resume command (RunOutcomeFile).
        Factory.Harness.ModelUsageLimitException? limit = null;
        await foreach (WorkflowEvent evt in run.WatchStreamAsync(ct))
        {
            switch (evt)
            {
                case RequestInfoEvent request:
                    if (request.Request.TryGetDataAs<MergeApprovalRequest>(out var ma))
                        await run.SendResponseAsync(request.Request.CreateResponse(await human.ApproveAsync(ma, ct)));
                    break;

                case WorkflowOutputEvent output when output.Data is RunFinished finished:
                    return finished;

                case ExecutorFailedEvent failed:
                    Console.Error.WriteLine($"[{failed.ExecutorId}] failed: {failed.Data}");
                    failure ??= $"{failed.ExecutorId} failed: {Describe(failed.Data)}";
                    limit ??= Factory.Harness.ModelUsageLimitException.In(failed.Data as Exception);
                    break;

                case WorkflowErrorEvent error:
                    ct.ThrowIfCancellationRequested(); // a stopped run is cancelled, not an error
                    Console.Error.WriteLine($"workflow error: {error.Data}");
                    if (limit is not null) throw limit;
                    return new RunFinished(start.RunId, "error", failure ?? Describe(error.Data));
            }
        }
        ct.ThrowIfCancellationRequested(); // the stream ended because the run was stopped: say so, not "no result"
        if (limit is not null) throw limit;
        return failure is null ? null : new RunFinished(start.RunId, "error", failure);
    }

    /// "Type: message" of the innermost exception (handlers are invoked by reflection), else the data as text.
    private static string Describe(object? data)
    {
        if (data is not Exception x) return data?.ToString() ?? "unknown";
        while (x.InnerException is { } inner) x = inner;
        return $"{x.GetType().Name}: {x.Message}";
    }
}
