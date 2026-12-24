using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Teams;

/// The stash check runs the task's checks with its implementation stashed, to see them fail. When the retry only changed the
/// implementation, the stashed tree is the one the last check already judged, so the answer is the same and the run is skipped.
/// Reused only when the stashed tree (commit and uncommitted files, by content), the checks (their commands) and the lockfiles are
/// identical, and the earlier answer was a real one: never an environmental failure, a refused restore or a timeout. When the identity
/// cannot be computed the check runs. Run inside the stash, outside the stash nothing is the stashed tree.
public sealed class StashCheckReuse
{
    private static readonly string[] Lockfiles = ["package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb", "packages.lock.json"];

    private (string Identity, int Attempt, List<VerifyOutcome> Outcomes)? _last;

    public async Task<List<VerifyOutcome>> RunAsync(FactoryServices svc, string runId, string teamId, PlannedTask task, int attempt, string worktree, CancellationToken ct)
    {
        var identity = await IdentityAsync(svc, task, worktree, ct);
        if (identity is not null && _last is { } last && last.Identity == identity)
        {
            await svc.LogAsync(runId, "stash_check_reuse", LedgerKinds.Verify, "reused",
                JsonSerializer.Serialize(new { attempt, reused_from_attempt = last.Attempt, identity }), teamId, task.Id.Value, ct);
            return last.Outcomes;
        }
        var outcomes = await svc.Verify.RunTaskAsync(runId, teamId, task, attempt, worktree, ct, "stash_check");
        _last = identity is not null && Reusable(outcomes) ? (identity, attempt, outcomes) : null;
        return outcomes;
    }

    /// An answer worth keeping: every check answered, none for the environment's sake.
    public static bool Reusable(IReadOnlyList<VerifyOutcome> outcomes) =>
        outcomes.Count > 0 && outcomes.All(o => o.ExitCode != 124) && RedRun.classify(ListModule.OfSeq(outcomes)).IsRed; // classify: refusals and environmental failures are not Red

    /// sha256 over: the commit, every changed file (path and bytes, or "gone"), the lockfiles' bytes and the task's checks. Null when it cannot be had.
    private static async Task<string?> IdentityAsync(FactoryServices svc, PlannedTask task, string worktree, CancellationToken ct)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string text) => hash.AppendData(Encoding.UTF8.GetBytes(text + "\n"));
            async Task AddFile(string rel)
            {
                var full = Path.Combine(worktree, rel);
                Add(rel);
                if (File.Exists(full)) hash.AppendData(await File.ReadAllBytesAsync(full, ct)); else Add("gone");
            }
            Add(await svc.Git.HeadAsync(worktree, ct));
            foreach (var p in (await svc.Git.ChangedPathsAsync(worktree, ct)).Order(StringComparer.Ordinal)) await AddFile(p);
            Add("lockfiles");
            foreach (var p in (await svc.Git.RepoFilesAsync(worktree, ct)).Where(f => Lockfiles.Contains(Path.GetFileName(f))).Order(StringComparer.Ordinal)) await AddFile(p);
            Add("checks");
            foreach (var e in task.Verify)
                if (e is VerifyEntry.Automated { Item: var a }) Add($"{a.Name}\t{a.TimeoutSeconds}\t{a.Run}\t{a.Cleanup?.Value}");
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }
}
