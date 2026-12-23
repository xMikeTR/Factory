using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using YamlDotNet.Serialization;

namespace Factory.S2;

using Core = Factory.Core.Core;

/// A change handover is built only from a registry commit a person approved on the PR host. `Code` is one of
/// registry_not_pushed, registry_head_moved, registry_not_approved, registry_pr_merged, registry_pr_closed, registry_pr_auto_merge (or registry_handover_missing).
public sealed record RegistryRefusal(string Code, string Message)
{
    public override string ToString() => $"{Code}: {Message}";
}

/// What the run recorded about its registry: the change, its PR and the approved commit S (registry.json in the run folder).
/// `ReapprovedFrom` is set only on the result of a resume that found the PR head moved and approved: the commit the run started from.
public sealed record ApprovedRegistry(string Change, string Pr, string Commit, string Worktree)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReapprovedFrom { get; init; }
}

/// designc sends a change by pushing `change/<id>` and opening a registry PR; its `change_sent` row carries the PR url and the pushed commit S.
/// Before a change run starts the Factory checks that S is the PR head on the host and that the PR is approved at S, then reads the
/// handover from a detached worktree of the registry at S, never from the working folder.
public static class RegistryApproval
{
    public const string RecordFile = "registry.json";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    /// The `change` a frozen handover directory names (handover.yaml), or null for a single-item handover or anything unreadable.
    public static string? ChangeOf(string handoverDir)
    {
        try
        {
            var file = Path.Combine(handoverDir, "handover.yaml");
            if (!File.Exists(file)) return null;
            var m = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(File.ReadAllText(file)) ?? [];
            return m.TryGetValue("change", out var c) && c?.ToString() is { Length: > 0 } s ? s : null;
        }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static string RecordPath(string runDir) => Path.Combine(runDir, RecordFile);
    public static string WorktreePath(string runDir) => Path.Combine(runDir, "registry-at-commit");

    public static ApprovedRegistry? Recorded(string runDir)
    {
        try
        {
            return File.Exists(RecordPath(runDir)) ? JsonSerializer.Deserialize<ApprovedRegistry>(File.ReadAllText(RecordPath(runDir))) : null;
        }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    /// The change_sent row to build from: `--registry-pr` and `--registry-commit` when both are given, else the newest `change_sent` of the
    /// change in designc's ledger (the change branch's copy first: send-off commits the row on the branch). A row from before registry PRs
    /// (`merge_commit`, no `pr`) is a legacy change: `Legacy` is true and no check applies.
    public static async Task<(string? Pr, string? Commit, bool Legacy)> SentAsync(
        string registryPath, string change, string? prFlag, string? commitFlag, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(prFlag) && !string.IsNullOrWhiteSpace(commitFlag)) return (prFlag, commitFlag, false);
        string? text = null;
        foreach (var rev in new[] { $"refs/heads/change/{change}", $"refs/remotes/origin/change/{change}" })
        {
            var r = await GitAsync(registryPath, ct, "show", $"{rev}:ledger/designc.jsonl");
            if (r.Succeeded) { text = r.Output; break; }
        }
        var file = Path.Combine(registryPath, "ledger", "designc.jsonl");
        text ??= File.Exists(file) ? await File.ReadAllTextAsync(file, ct) : null;
        if (text is null) return (prFlag, commitFlag, false);
        string? pr = null, commit = null;
        var legacy = false;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                if (Str(e, "kind") != "change_sent" || Str(e, "change") != change) continue;
                (pr, commit, legacy) = (Str(e, "pr"), Str(e, "commit"), Str(e, "pr") is null && Str(e, "merge_commit") is not null);
            }
            catch (JsonException) { }
        }
        return (prFlag ?? pr, commitFlag ?? commit, legacy && prFlag is null);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    /// Null when `commit` is the PR's head on the host and the PR is approved at it; else the refusal. Azure DevOps asks its branch
    /// policies; any other host counts allow-listed `/approve <sha>` comments against `commit` (one approval, from `approvers`).
    public static async Task<RegistryRefusal?> VerifyAsync(IApprovalComments host, string pr, string commit, IReadOnlyList<string> approvers, CancellationToken ct)
    {
        var head = await host.HeadAsync(pr, ct);
        if (!string.Equals(head, commit, StringComparison.OrdinalIgnoreCase))
            return new("registry_head_moved", $"the registry PR {pr} is at {head} on the host, but the design was sent at {commit}. " +
                "Someone pushed to the change branch (or the host is catching up). Send the change again from designc, approve the new head, then re-run.");
        if (host is IPolicyApprovals policies)
        {
            var p = await policies.ApprovedPerPolicyAsync(pr, ct);
            return p.Approved ? null : new("registry_not_approved",
                p.PolicyMissing ? $"{pr}: {p.Why}" : $"the registry PR {pr} is not approved at {commit}: {p.Why}. Approve it on Azure DevOps, then re-run.");
        }
        if (approvers.Count == 0)
            return new("registry_not_approved", $"{pr}: no approvers are configured (Merge.approvals in .factory/policy.yaml), so a registry PR comment cannot count as approval");
        var a = Core.Approvals(MergeTier.OneApproval, Core.ToList(approvers), commit, await host.CommentsAsync(pr, ct));
        return a.Approved ? null : new("registry_not_approved",
            $"the registry PR {pr} has no /approve from {string.Join(", ", approvers)} at {commit}. Comment on it: {Core.ApproveLine(commit)}");
    }

    /// A registry PR is for a person to approve, then the Factory completes it after the build. Null when the PR is open and has no auto-merge;
    /// else the refusal. A PR the Factory itself completed (the run's ledger has a `merged` row for this PR, or a `code_merged` row: the run is
    /// past the code merge and `PairedMerge.FinishAsync` owns the registry PR) is not refused, so a resume or re-run with --run-id keeps working.
    /// A host that cannot say (no IPullRequestLifecycle) is not asked.
    public static async Task<RegistryRefusal?> LifecycleRefusalAsync(IApprovalComments host, string pr, string runId, ILedger? ledger, CancellationToken ct)
    {
        if (host is not IPullRequestLifecycle lifecycle) return null;
        var life = await lifecycle.LifecycleAsync(pr, ct);
        if (life.State == "merged")
            return await FactoryCompletedAsync(ledger, runId, pr, ct) ? null : new("registry_pr_merged",
                $"the registry PR {pr} is already merged, and not by this run, so the design it holds was not built by the Factory. " +
                "Do not run it. If the design is wrong or still wanted, make a new change in designc, send it, approve the new PR, then run that");
        if (life.State == "closed")
            return new("registry_pr_closed", $"the registry PR {pr} is closed without being merged. Send the change again from designc (it opens a new PR), approve that PR, then re-run");
        if (life.AutoMerge)
            return new("registry_pr_auto_merge", $"the registry PR {pr} has auto-merge/auto-complete set, which would merge it before the build. " +
                "Turn auto-merge (GitHub) or auto-complete (Azure DevOps) off on the PR, leave the merge to the Factory, then re-run");
        return null;
    }

    private static async Task<bool> FactoryCompletedAsync(ILedger? ledger, string runId, string pr, CancellationToken ct)
    {
        if (ledger is null) return false;
        await foreach (var e in ledger.ReadAsync(runId, ct))
        {
            if (e is not { Kind: LedgerKinds.Merge, Payload: { } p }) continue;
            if (e.Outcome == PairedMerge.CodeMergedOutcome) return true;
            if (e.Outcome != "merged") continue;
            try
            {
                using var doc = JsonDocument.Parse(p);
                if (doc.RootElement.TryGetProperty("registry", out var r) && r.TryGetProperty("pr", out var rp) && rp.GetString() == pr) return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    /// Checks out the registry at `commit`, detached, in `dest` (reused when it is already there). Fetches `change/<id>` when the commit
    /// is not known locally; a commit still missing was never pushed.
    public static async Task<(string? Worktree, RegistryRefusal? Refusal)> CheckoutAsync(string registryPath, string change, string commit, string dest, CancellationToken ct)
    {
        if (!(await GitAsync(registryPath, ct, "cat-file", "-e", $"{commit}^{{commit}}")).Succeeded)
        {
            await GitAsync(registryPath, ct, "fetch", "origin", $"change/{change}");
            if (!(await GitAsync(registryPath, ct, "cat-file", "-e", $"{commit}^{{commit}}")).Succeeded)
                return (null, new("registry_not_pushed", $"commit {commit} is not in the registry at {registryPath} and is not on origin change/{change}: send the change from designc (it pushes the branch), then re-run"));
        }
        var full = (await GitAsync(registryPath, ct, "rev-parse", $"{commit}^{{commit}}")).Output.Trim();
        if (Directory.Exists(dest))
        {
            var there = await GitAsync(dest, ct, "rev-parse", "HEAD");
            if (there.Succeeded && there.Output.Trim() == full) return (dest, null);
            await using var removing = await Factory.S2.Git.WorktreeGate.EnterAsync(registryPath, ct);
            await GitAsync(registryPath, ct, "worktree", "remove", "--force", dest);
            if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        await using var adding = await Factory.S2.Git.WorktreeGate.EnterAsync(registryPath, ct);
        await GitAsync(registryPath, ct, "worktree", "prune"); // a deleted run folder leaves the worktree registered
        var add = await GitAsync(registryPath, ct, "worktree", "add", "--detach", dest, full);
        return add.Succeeded ? (dest, null) : (null, new("registry_not_pushed", $"could not check out {commit}: {add.Tail()}"));
    }

    /// The whole start-of-run check for a change handover. Returns the approved registry to build from, or the refusal.
    /// `host` is the PR host bound to the registry repo (null on a dry run, which cannot show an approval).
    public static async Task<(ApprovedRegistry? Approved, RegistryRefusal? Refusal, bool Skipped)> StartAsync(
        string handoverDir, string registryPath, string runDir, IApprovalComments? host, IReadOnlyList<string> approvers,
        string? prFlag, string? commitFlag, CancellationToken ct, ILedger? ledger = null, string? runId = null)
    {
        runId ??= Path.GetFileName(Path.TrimEndingDirectorySeparator(runDir));
        if (ChangeOf(handoverDir) is not { } change) return (null, null, true); // a single-item handover: as before
        var dest = WorktreePath(runDir);
        if (Recorded(runDir) is { } recorded && recorded.Change == change)
        {
            // A resume asks the host again: the PR head S2 must be approved. Same head as recorded: carry on from S. A new head (the design
            // was fixed after a checkpoint): the run is re-pinned to S2 and the caller runs the full check before the next unit.
            if (host is null)
                return (null, new("registry_not_approved", $"{recorded.Pr}: a resume needs the registry PR host to show the approval; pass --azdo or --github"), false);
            if (await LifecycleRefusalAsync(host, recorded.Pr, runId, ledger, ct) is { } over) return (null, over, false);
            var head = await host.HeadAsync(recorded.Pr, ct);
            var (wt, refusal) = await CheckoutAsync(registryPath, change, string.IsNullOrWhiteSpace(head) ? recorded.Commit : head, dest, ct);
            if (wt is null) return (null, refusal, false);
            var s2 = (await GitAsync(wt, ct, "rev-parse", "HEAD")).Output.Trim();
            if (await VerifyAsync(host, recorded.Pr, s2, approvers, ct) is { } notApproved) return (null, notApproved, false);
            if (string.Equals(s2, recorded.Commit, StringComparison.OrdinalIgnoreCase)) return (recorded with { Worktree = wt }, null, false);
            var moved = recorded with { Commit = s2, Worktree = wt };
            await File.WriteAllTextAsync(RecordPath(runDir), JsonSerializer.Serialize(moved), ct);
            return (moved with { ReapprovedFrom = recorded.Commit }, null, false);
        }
        var (pr, commit, legacy) = await SentAsync(registryPath, change, prFlag, commitFlag, ct);
        if (legacy) return (null, null, true); // sent before registry PRs: the design was merged locally, nothing to check
        if (pr is null || commit is null)
            return (null, new("registry_not_pushed", $"change {change} has no registry PR: designc's change_sent row names no pr and commit. Send the change from designc, or pass --registry-pr <url> --registry-commit <sha>"), false);
        if (host is null)
            return (null, new("registry_not_approved", $"{pr}: a change run needs the registry PR host to show the approval; pass --azdo or --github"), false);
        if (await LifecycleRefusalAsync(host, pr, runId, ledger, ct) is { } finished) return (null, finished, false);
        var (worktree, pushed) = await CheckoutAsync(registryPath, change, commit, dest, ct);
        if (worktree is null) return (null, pushed, false);
        var full = (await GitAsync(worktree, ct, "rev-parse", "HEAD")).Output.Trim(); // the flag or row may be abbreviated
        if (await VerifyAsync(host, pr, full, approvers, ct) is { } refused) return (null, refused, false);
        var approved = new ApprovedRegistry(change, pr, full, worktree);
        Directory.CreateDirectory(runDir);
        await File.WriteAllTextAsync(RecordPath(runDir), JsonSerializer.Serialize(approved), ct);
        return (approved, null, false);
    }

    /// The commits on the registry's main that S does not have, as "short-sha subject": someone else's design merged after this change
    /// branched. Empty when main has not moved, or when there is no main to compare with. Fetches origin's main first (best effort).
    public static async Task<List<string>> DriftAsync(string registryPath, string commit, CancellationToken ct)
    {
        if (!Directory.Exists(registryPath)) return [];
        var main = await MainRefAsync(registryPath, ct);
        if (main is null) return [];
        await GitAsync(registryPath, ct, "fetch", "origin", main.Value.Branch);
        var log = await GitAsync(registryPath, ct, "log", "--format=%h %s", $"{commit}..{main.Value.Ref}");
        return log.Succeeded ? [.. log.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : [];
    }

    /// origin's default branch of the registry (origin/HEAD), else `main`; null when origin has no such branch.
    private static async Task<(string Branch, string Ref)?> MainRefAsync(string registryPath, CancellationToken ct)
    {
        var head = await GitAsync(registryPath, ct, "symbolic-ref", "--short", "refs/remotes/origin/HEAD");
        var branch = head.Succeeded && head.Output.Trim().StartsWith("origin/") ? head.Output.Trim()["origin/".Length..] : "main";
        var origin = await GitAsync(registryPath, ct, "ls-remote", "--heads", "origin", branch);
        if (origin.Succeeded && origin.Output.Trim().Length > 0) return (branch, $"origin/{branch}");
        return (await GitAsync(registryPath, ct, "rev-parse", "--verify", "-q", $"refs/remotes/origin/{branch}")).Succeeded ? (branch, $"origin/{branch}") : null;
    }

    /// Where `handoverDir` lives inside the worktree (same folder name under `handovers/`), or null when commit S has no such handover.
    public static string? InWorktree(string handoverDir, string worktree)
    {
        var path = Path.Combine(worktree, "handovers", Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(handoverDir))));
        return Directory.Exists(path) ? path : null;
    }

    private static Task<ProcessResult> GitAsync(string dir, CancellationToken ct, params string[] args) =>
        ProcessRunner.RunAsync("git", ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", .. args], dir, GitTimeout, ct: ct);
}
