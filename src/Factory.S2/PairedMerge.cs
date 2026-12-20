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
/// `RegistryAtMerge` is the registry commit the run was pinned to when the code merged; a later pin to another commit needs the full check.
public sealed record CodeMerge(string Pr, string Head, string[] By, bool SingleOperator, string? RegistryAtMerge = null);

/// A change run ships two PRs: the code PR, then the registry PR at the approved commit S. Code first, so a registry that says "built"
/// is never ahead of the code. Both merges are pinned (the host refuses if either head moved). The code merge writes a `code_merged`
/// row; a re-run with --run-id finds it and only completes the registry PR (it never rebuilds). One `merged` row carries both PRs.
public static class PairedMerge
{
    public const string CodeMergedOutcome = "code_merged";
    public const string CheckedOutcome = "registry_checked";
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
                    doc.RootElement.TryGetProperty("single_operator", out var so) && so.ValueKind == JsonValueKind.True,
                    doc.RootElement.TryGetProperty("registry_commit", out var rc) ? rc.GetString() : null);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        return found;
    }

    /// The code merge of this run: the `code_merged` row, or, when the process died between the host merging the code PR and the row being
    /// written, the PR url the run recorded when it opened it, if the host says it is completed (the row is then written from the host's head).
    public static async Task<CodeMerge?> RecoverCodeMergedAsync(FactoryServices svc, string runId, string registryAtMerge, CancellationToken ct)
    {
        if (await CodeMergedAsync(svc.Ledger, runId, ct) is { } known) return known;
        string? url = null;
        await foreach (var e in svc.Ledger.ReadAsync(runId, ct))
        {
            if (e is not { Kind: LedgerKinds.Merge, Payload: { } p } || e.Outcome == CodeMergedOutcome) continue;
            try
            {
                using var doc = JsonDocument.Parse(p);
                if (doc.RootElement.TryGetProperty("tier", out _) && doc.RootElement.TryGetProperty("url", out var u) && u.GetString() is { Length: > 0 } s) url = s;
            }
            catch (JsonException) { }
        }
        if (url is null || svc.PullRequests is not IPullRequestState state || svc.PullRequests is not IApprovalComments host) return null;
        if (!await state.IsCompletedAsync(url, ct)) return null;
        var code = new CodeMerge(url, await host.HeadAsync(url, ct), ["recovered: the host shows the code PR completed"], false, registryAtMerge);
        await RecordCodeMergedAsync(svc, runId, code, ct);
        return code;
    }

    public static ValueTask RecordCodeMergedAsync(FactoryServices svc, string runId, CodeMerge code, CancellationToken ct) =>
        svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: CodeMergedOutcome,
            payload: JsonSerializer.Serialize(new { code = new { pr = code.Pr, head = code.Head }, by = code.By, single_operator = code.SingleOperator, registry_commit = code.RegistryAtMerge }), ct: ct);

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

            // The design was re-pinned to S2 after the code merged: registry main must be built and verified, so the full check runs against S2
            // on code main as it is now (the code is merged there) before anything merges to registry main.
            if (code.RegistryAtMerge is { } atMerge && !string.Equals(atMerge, reg.Commit, StringComparison.OrdinalIgnoreCase)
                && !await CheckedAsync(svc.Ledger, runId, reg.Commit, ct)
                && await FullCheckOnCodeMainAsync(svc, runId, ct) is { Count: > 0 } failed)
            {
                var text = $"the code PR {code.Pr} is already merged (at {code.Head}) and the registry PR {reg.Pr} is not. The full check of code main against the re-approved design " +
                    $"{reg.Commit[..Math.Min(10, reg.Commit.Length)]} failed ({UnitReport.OneLine(Teams.Briefs.Failures(failed))}). The registry PR stays open. " +
                    $"Next: fix this in a follow-up change; re-running with --run-id {runId} runs the full check again before the registry PR is completed";
                await Checkpoint.LogAsync(svc, runId, "full_check", reg.Change, text, ct: ct);
                return new RunFinished(runId, Checkpoint.Status, text);
            }

            if (code.RegistryAtMerge is not null && !string.Equals(code.RegistryAtMerge, reg.Commit, StringComparison.OrdinalIgnoreCase))
                await svc.LogAsync(runId, "merge", LedgerKinds.Merge, outcome: CheckedOutcome, payload: JsonSerializer.Serialize(new { commit = reg.Commit }), ct: ct);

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

    /// The failures of the full check run on a fresh checkout of the code repo's base branch (origin's when it has one), empty when it passes.
    private static async Task<List<VerifyOutcome>> FullCheckOnCodeMainAsync(FactoryServices svc, string runId, CancellationToken ct)
    {
        var baseBranch = svc.Settings.BaseBranch;
        await ProcessRunner.RunAsync("git", ["-c", "core.hooksPath=/dev/null", "fetch", "origin", baseBranch], svc.Git.RepoPath, TimeSpan.FromMinutes(5), ct: ct);
        var remote = await ProcessRunner.RunAsync("git", ["rev-parse", "--verify", "-q", $"refs/remotes/origin/{baseBranch}"], svc.Git.RepoPath, TimeSpan.FromMinutes(1), ct: ct);
        await using var checkout = await svc.Git.BaselineCheckoutAsync(runId, ct, remote.Succeeded ? $"origin/{baseBranch}" : baseBranch);
        return (await Executors.IntegrationVerifyExecutor.RunFullCheckAsync(svc, runId, checkout.Path, ct)).Where(o => o.ExitCode != 0).ToList();
    }

    private static async Task<bool> CheckedAsync(ILedger ledger, string runId, string commit, CancellationToken ct)
    {
        await foreach (var e in ledger.ReadAsync(runId, ct))
            if (e is { Kind: LedgerKinds.Merge, Outcome: CheckedOutcome, Payload: { } p } && p.Contains(commit, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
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
