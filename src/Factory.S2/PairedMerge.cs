using System.Text.Json;
using Factory.Core;
using Factory.Harness;

namespace Factory.S2;

/// A PR host that can say a PR is already completed (merged), so finishing a paired merge twice is harmless.
public interface IPullRequestState
{
    Task<bool> IsCompletedAsync(string url, CancellationToken ct);
}

/// The code PR that merged, pinned at `Head`.
public sealed record CodeMerge(string Pr, string Head, string[] By, bool SingleOperator);

/// A change run ships two PRs: the code PR, then the registry PR at the approved commit S. Code first, so a registry that says "built"
/// is never ahead of the code. Both merges are pinned (the host refuses if either head moved). The code merge writes a `code_merged`
/// row; a re-run with --run-id finds it and only completes the registry PR (it never rebuilds). One `merged` row carries both PRs.
public static class PairedMerge
{
    public const string CodeMergedOutcome = "code_merged";
    public const string RefusedCode = "registry_merge_refused";

    public static async Task<CodeMerge?> CodeMergedAsync(ILedger ledger, string runId, CancellationToken ct)
    {
        CodeMerge? found = null;
        await foreach (var e in ledger.ReadAsync(runId, ct))
        {
            if (e is not { Kind: LedgerKinds.Merge, Outcome: CodeMergedOutcome, Payload: { } p }) continue;
            try
            {
                using var doc = JsonDocument.Parse(p);
                var code = doc.RootElement.GetProperty("code");
                found = new CodeMerge(code.GetProperty("pr").GetString()!, code.GetProperty("head").GetString()!,
                    doc.RootElement.TryGetProperty("by", out var by) ? [.. by.EnumerateArray().Select(x => x.GetString() ?? "")] : [],
                    doc.RootElement.TryGetProperty("single_operator", out var so) && so.ValueKind == JsonValueKind.True);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        return found;
    }

    public static ValueTask RecordCodeMergedAsync(FactoryServices svc, string runId, CodeMerge code, CancellationToken ct) =>
        svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: CodeMergedOutcome,
            payload: JsonSerializer.Serialize(new { code = new { pr = code.Pr, head = code.Head }, by = code.By, single_operator = code.SingleOperator }), ct: ct);

    /// Completes the registry PR at S after the code PR merged. Ends the run `merged`, or parks it: `checkpoint_drift` (registry main
    /// moved) or `registry_merge_refused` (the host would not complete the PR at S). Both leave the code merge in place.
    public static async Task<RunFinished> FinishAsync(FactoryServices svc, string runId, ApprovedRegistry reg, CodeMerge code, CancellationToken ct)
    {
        var s = svc.Settings;
        var host = svc.RegistryHost;
        if (host is null)
            return await RefusedAsync(svc, runId, reg, code, "no registry PR host is configured (pass --azdo or --github)", ct);
        try
        {
            // Already completed (an earlier attempt got this far before it was recorded): at S it is done, at another commit it is not ours.
            if (host is IPullRequestState state && await state.IsCompletedAsync(reg.Pr, ct))
            {
                var done = await host.HeadAsync(reg.Pr, ct);
                if (!string.Equals(done, reg.Commit, StringComparison.OrdinalIgnoreCase))
                    return await RefusedAsync(svc, runId, reg, code, $"the registry PR is already completed, but at {done}, not at {reg.Commit}", ct);
                return await MergedAsync(svc, runId, reg, code, ct);
            }

            // Registry main moved while the code was built or merged: the registry PR is no longer the design that was approved.
            if (await RegistryApproval.DriftAsync(s.RegistryPath, reg.Commit, ct) is { Count: > 0 } drift)
            {
                var text = $"the code PR {code.Pr} is already merged (at {code.Head}), but registry main has moved since the design was approved; " +
                    $"new on main: {string.Join("; ", drift.Take(5))}{(drift.Count > 5 ? $"; and {drift.Count - 5} more" : "")}. " +
                    $"Registry PR {reg.Pr} is not merged. Next: bring main into change/{reg.Change} (designc), re-send, approve the registry PR again, " +
                    $"then re-run with --run-id {runId}; the re-run only completes the registry PR, nothing is rebuilt";
                await Checkpoint.LogAsync(svc, runId, "drift", reg.Change, text, commits: drift, ct: ct);
                return new RunFinished(runId, Checkpoint.DriftStatus, text);
            }

            var approvers = s.MergePolicy?.Enforcement is MergeEnforcement.Tiered t ? [.. t.approvers] : new List<string>();
            if (await RegistryApproval.VerifyAsync(host, reg.Pr, reg.Commit, approvers, ct) is { } refusal)
                return await RefusedAsync(svc, runId, reg, code, refusal.ToString(), ct);
            await host.MergeAsync(reg.Pr, reg.Commit, ct);
        }
        catch (InvalidOperationException e)
        {
            return await RefusedAsync(svc, runId, reg, code, e.Message, ct);
        }
        return await MergedAsync(svc, runId, reg, code, ct);
    }

    private static async Task<RunFinished> MergedAsync(FactoryServices svc, string runId, ApprovedRegistry reg, CodeMerge code, CancellationToken ct)
    {
        await svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: "merged",
            payload: JsonSerializer.Serialize(new
            {
                url = code.Pr, head = code.Head, by = code.By, single_operator = code.SingleOperator,
                code = new { pr = code.Pr, head = code.Head },
                registry = new { pr = reg.Pr, commit = reg.Commit },
            }), ct: ct);
        return new RunFinished(runId, "merged", string.Join(", ", code.By));
    }

    private static async Task<RunFinished> RefusedAsync(FactoryServices svc, string runId, ApprovedRegistry reg, CodeMerge code, string why, CancellationToken ct)
    {
        var text = $"{RefusedCode} {reg.Pr}: the host would not complete the registry PR at {reg.Commit}: {why}. " +
            $"The code PR {code.Pr} is already merged (at {code.Head}). Fix the registry PR (approve it, or bring it up to date), then re-run with --run-id {runId}; " +
            "the re-run only completes the registry PR, nothing is rebuilt";
        await svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: RefusedCode,
            payload: JsonSerializer.Serialize(new { code = new { pr = code.Pr, head = code.Head }, registry = new { pr = reg.Pr, commit = reg.Commit }, why }), ct: ct);
        return new RunFinished(runId, "parked", text);
    }
}
