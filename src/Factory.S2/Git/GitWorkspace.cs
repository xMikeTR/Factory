using Factory.Harness;

namespace Factory.S2.Git;

/// Branch layout for a run:
///   factory/{run}/integration        one per run, cut from the base branch; the PR head
///   factory/{run}/{team}             one per team, cut from integration at the start of its wave
/// Worktrees live under {stateDir}/worktrees/{run}/... so parallel teams never share a checkout.
/// Every method is idempotent so a restarted run can call it again safely.
///
/// A split project has one GitWorkspace per repo; `repoName` (Api, Ui) puts that repo's worktrees one level deeper
/// ({stateDir}/worktrees/{run}/{repoName}/...), so two repos' integration worktrees never share a folder. Branch names are
/// the same in each repo (they are separate repositories). Null is the single-repo layout, unchanged.
public sealed class GitWorkspace(string repoPath, string stateDir, string? repoName = null) : IDisposable
{
    /// Releases the merge lock. Dispose once no merge is in flight.
    public void Dispose() => _mergeLock.Dispose();

    public string RepoPath => repoPath;
    public string? RepoName => repoName;
    private string RunRoot(string runId) => repoName is null
        ? Path.Combine(stateDir, "worktrees", runId) : Path.Combine(stateDir, "worktrees", runId, repoName);

    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _mergeLock = new(1, 1);

    /// The change a run builds (its handover's `change`), or null for a run that is not one. Set once by ServiceWiring from the run's
    /// stored handover; the branch name is needed by static callers that only have the run id.
    public static Func<string, string?> ChangeOf { get; set; } = _ => null;

    /// `change/<name>` when the run's handover names a change (one branch and one PR per change), else `factory/{run}/integration`.
    public static string IntegrationBranch(string runId) =>
        ChangeOf(runId) is { Length: > 0 } change ? ChangeBranch(change) : $"factory/{runId}/integration";
    public static string ChangeBranch(string change) => $"change/{change}";
    public static string TeamBranch(string runId, string teamId) => $"factory/{runId}/{teamId}";

    /// A brand-new project has no repository yet. A missing or empty folder becomes one, and a repository with no
    /// commit gets one: a baseline commit on the base branch holding only a .gitignore for build output (unless the
    /// folder has its own), so a run can branch from it and a first build never commits bin/ or obj/. Returns what was
    /// done, or null when the repository already has commits. A folder holding files that is not a repository is
    /// refused and left untouched.
    public static async Task<string?> EnsureRepoAsync(string repoPath, string baseBranch, CancellationToken ct)
    {
        var path = Path.GetFullPath(repoPath);
        var isRepo = Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"));
        if (isRepo && (await RawGitAsync(path, ct, check: false, "rev-parse", "--verify", "--quiet", "HEAD")).ExitCode == 0) return null;
        if (!isRepo && Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new Factory.Core.FactoryRejectedException($"cannot use {path} as the repository",
                [$"{path} holds files but is not a git repository: run git init and commit them, or point --repo at an empty or new folder"]);

        Directory.CreateDirectory(path);
        if (isRepo) await RawGitAsync(path, ct, "symbolic-ref", "HEAD", $"refs/heads/{baseBranch}");
        else await RawGitAsync(path, ct, "init", "-q", "-b", baseBranch);
        var ignore = Path.Combine(path, ".gitignore");
        if (!File.Exists(ignore))
        {
            await File.WriteAllTextAsync(ignore, string.Concat(BuildCaches.Order(StringComparer.Ordinal).Select(d => d + "/\n")), ct);
            await RawGitAsync(path, ct, "add", "--", ".gitignore");
        }
        await RawGitAsync(path, ct, "-c", "user.name=factory-s2", "-c", "user.email=factory-s2@localhost.invalid",
            "commit", "-q", "--allow-empty", "-m", "Empty baseline for a new project (factory-s2)");
        return isRepo ? $"{path} had no commit: added an empty baseline on {baseBranch}"
            : $"created {path} as a git repository with an empty baseline on {baseBranch}";
    }

    public string IntegrationPath(string runId) => Path.Combine(RunRoot(runId), "integration");
    public string TeamPath(string runId, string teamId) => Path.Combine(RunRoot(runId), teamId);

    /// A change's branch (`change/<name>`) is one branch for every run of that change, so a new run id continues it, but git allows a branch in
    /// one worktree only. The older run's integration worktree is then detached where it stands: same commit, same files, nothing deleted or
    /// reset, uncommitted work stays in its folder. A run that is still alive is never touched (see RunLiveness), and neither is a checkout
    /// that is not a Factory run folder. The detached run cannot be resumed (two runs cannot both move the branch): it says so and names its successor.
    public async Task<string> EnsureIntegrationAsync(string runId, string baseBranch, CancellationToken ct)
    {
        var path = IntegrationPath(runId);
        if (Directory.Exists(path)) return await ResumeIntegrationAsync(runId, path, ct);
        await using var _ = await WorktreeGate.EnterAsync(repoPath, ct);
        if (Directory.Exists(path)) return path; // another caller made it while this one waited
        var branch = IntegrationBranch(runId);
        if (await BranchExistsAsync(branch, ct))
        {
            await FreeBranchAsync(runId, branch, baseBranch, ct);
            await GitAsync(repoPath, ct, "worktree", "add", path, branch);
        }
        else
            await GitAsync(repoPath, ct, "worktree", "add", "-b", branch, path, baseBranch);
        return path;
    }

    private async Task<string> ResumeIntegrationAsync(string runId, string path, CancellationToken ct)
    {
        if ((await GitAsync(path, ct, check: false, "symbolic-ref", "-q", "HEAD")).Succeeded) return path;
        var branch = IntegrationBranch(runId);
        var successor = (await BranchHolderAsync(branch, ct)) is { } holder ? RunOfIntegration(holder) : null;
        var loose = (await ChangedPathsAsync(path, ct)).Take(5).ToList();
        throw new Factory.Core.FactoryRejectedException($"run {runId} cannot be resumed: a newer run took over the branch {branch}",
        [
            $"only one run can move {branch}, and its commits are all still on it; run {runId}'s folder {path} is kept as it was",
            .. loose.Count > 0 ? [$"files not committed in that folder (kept there): {string.Join(", ", loose)}"] : Array.Empty<string>(),
            successor is { } next ? $"continue with run {next}: re-run with --run-id {next}" : $"continue with the newer run (re-run it with its own --run-id), or start again with a new run id",
        ]);
    }

    /// Makes `branch` free to check out in a new worktree: reads which worktree holds it (inside the worktree gate) and, when that is an older,
    /// not-running Factory run, detaches it. Throws, changing nothing, when the holder is alive, is not a Factory run folder, or cannot be detached.
    private async Task FreeBranchAsync(string runId, string branch, string baseBranch, CancellationToken ct)
    {
        var holder = await BranchHolderAsync(branch, ct);
        if (holder is { } h && !Directory.Exists(h))
        {
            await GitAsync(repoPath, ct, "worktree", "prune"); // a run folder deleted by hand: git still lists it
            holder = await BranchHolderAsync(branch, ct);
        }
        if (holder is not { } held) return;
        var other = RunOfIntegration(held);
        if (other is null || other == runId)
            throw new Factory.Core.FactoryRejectedException($"cannot start run {runId}: the branch {branch} is already checked out in {held}",
                ["that folder is not one of this run's Factory folders, so the Factory leaves it alone",
                 $"switch that folder to another branch (for example git switch {baseBranch}), or remove it with git worktree remove, then start again"]);
        if (RunLiveness.IsAlive(Path.Combine(stateDir, "runs", other)))
            throw new Factory.Core.FactoryRejectedException($"cannot start run {runId}: run {other} is still running and has the branch {branch} checked out",
                [$"wait for run {other} to finish, or stop it (Ctrl+C in its terminal), then start again with a new run id"]);
        var detach = await GitAsync(held, ct, check: false, "checkout", "--detach");
        if (!detach.Succeeded)
            throw new Factory.Core.FactoryRejectedException($"cannot start run {runId}: the branch {branch} is held by the earlier run {other} and could not be released",
                [$"git said: {detach.Tail()}", $"nothing was changed; fix or commit the work in {held}, then start again with a new run id"]);
    }

    /// The worktree that has `branch` checked out, if any.
    private async Task<string?> BranchHolderAsync(string branch, CancellationToken ct)
    {
        var listed = await GitAsync(repoPath, ct, "worktree", "list", "--porcelain");
        string? current = null;
        foreach (var line in listed.Output.Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal)) current = line["worktree ".Length..].TrimEnd('\r');
            else if (current is not null && line.TrimEnd('\r') == $"branch refs/heads/{branch}") return current;
        }
        return null;
    }

    /// The run whose integration worktree this is, or null for any other folder.
    private string? RunOfIntegration(string worktreePath)
    {
        var root = Path.GetFullPath(Path.Combine(stateDir, "worktrees")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(worktreePath);
        if (!full.StartsWith(root, PathComparison)) return null;
        var run = full[root.Length..].Split(Path.DirectorySeparatorChar)[0];
        return run.Length > 0 && string.Equals(full, IntegrationPath(run), PathComparison) ? run : null;
    }

    public async Task<string> EnsureTeamAsync(string runId, string teamId, CancellationToken ct)
    {
        var path = TeamPath(runId, teamId);
        if (Directory.Exists(path)) return path;
        await using var _ = await WorktreeGate.EnterAsync(repoPath, ct);
        if (Directory.Exists(path)) return path; // another caller made it while this one waited
        var branch = TeamBranch(runId, teamId);
        if (await BranchExistsAsync(branch, ct))
            await GitAsync(repoPath, ct, "worktree", "add", path, branch);
        else
            await GitAsync(repoPath, ct, "worktree", "add", "-b", branch, path, IntegrationBranch(runId));
        return path;
    }

    /// Where a team's work started: the newest commit its branch shares with the integration branch. Teams of one wave are cut from the same
    /// point and merge as they finish, so the integration tip moves under a team that is still working; a check of "what did this task take away"
    /// measured against the tip would read a sibling's merged files as this task deleting them. Falls back to the integration branch.
    public async Task<string> TaskBaseAsync(string runId, string worktree, CancellationToken ct)
    {
        var integration = IntegrationBranch(runId);
        var r = await RawGitAsync(worktree, ct, check: false, "merge-base", integration, "HEAD");
        return r.ExitCode == 0 && r.Output.Trim() is { Length: > 0 } sha ? sha : integration;
    }

    /// A throwaway checkout of the integration branch (or of `branch`, e.g. the base branch for QA), apart from every team worktree, to measure the code as it was
    /// before the run's tasks (the mutation baseline). Removed when disposed.
    public async Task<BaselineCheckout> BaselineCheckoutAsync(string runId, CancellationToken ct, string? branch = null)
    {
        var path = Path.Combine(RunRoot(runId), $"baseline-{Guid.NewGuid():N}");
        await using (await WorktreeGate.EnterAsync(repoPath, ct))
            await GitAsync(repoPath, ct, "worktree", "add", "--detach", path, branch ?? IntegrationBranch(runId));
        return new BaselineCheckout(path, async () =>
        {
            await using (await WorktreeGate.EnterAsync(repoPath, CancellationToken.None))
                await GitAsync(repoPath, CancellationToken.None, check: false, "worktree", "remove", "--force", path);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        });
    }

    /// Dedicated checkout for a development session. The caller retains it after startup so user edits survive.
    public async Task<(string Path, string Commit)> CreateDevelopmentCheckoutAsync(string sessionId, string revision, CancellationToken ct)
    {
        await using var gate = await WorktreeGate.EnterAsync(repoPath, ct);
        var commit = (await GitAsync(repoPath, ct, "rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}")).Output.Trim();
        var path = Path.Combine(RunRoot(sessionId), "development");
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("The development checkout already exists.");
        try
        {
            await GitAsync(repoPath, ct, "worktree", "add", "--detach", "--", path, commit);
            return (path, commit);
        }
        catch
        {
            await GitAsync(repoPath, CancellationToken.None, check: false, "worktree", "remove", "--force", path);
            throw;
        }
    }

    /// A closed run's checkouts and local branches (factory/{run}/*). The ledger and .factory/runs/{run} stay as its
    /// record, and remote branches are left alone. Idempotent.
    public async Task RemoveRunAsync(string runId, CancellationToken ct)
    {
        var root = RunRoot(runId);
        await using var _ = await WorktreeGate.EnterAsync(repoPath, ct); // remove, prune and the branch deletes all read every worktree entry
        if (Directory.Exists(root))
        {
            foreach (var dir in Directory.GetDirectories(root))
                await GitAsync(repoPath, ct, check: false, "worktree", "remove", "--force", dir);
            Directory.Delete(root, recursive: true);
        }
        await GitAsync(repoPath, ct, "worktree", "prune");
        var branches = await GitAsync(repoPath, ct, "for-each-ref", "--format=%(refname:short)", $"refs/heads/factory/{runId}/");
        foreach (var branch in branches.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await GitAsync(repoPath, ct, "branch", "-D", branch);
        if (ChangeOf(runId) is not null && await BranchExistsAsync(IntegrationBranch(runId), ct))
            await GitAsync(repoPath, ct, "branch", "-D", IntegrationBranch(runId)); // the change branch is this run's integration branch too
    }

    /// Build output: never a changed path, never committed, never work, even when a commit already tracks it.
    /// A fixed list; nothing an agent writes widens it.
    public static bool IsBuildCache(string path) => path.Split('/').Any(BuildCaches.Contains);

    private static readonly HashSet<string> BuildCaches = ["bin", "obj", "node_modules"];

    /// Pathspecs for the whole worktree minus build output.
    private static readonly string[] Work = [".", .. BuildCaches.Select(d => $":(exclude,glob)**/{d}/**")];

    /// Paths changed in the worktree since its last commit, tracked and untracked, build output left out.
    /// With `noRenames`, a move is reported as a deletion and an addition, so both ends are seen.
    public async Task<List<string>> ChangedPathsAsync(string worktree, CancellationToken ct, bool noRenames = false)
    {
        var r = await GitAsync(worktree, ct, noRenames
            ? ["status", "--porcelain=v1", "-uall", "-z", "--no-renames"]
            : ["status", "--porcelain=v1", "-uall", "-z"]);
        // -z: entries separated by NUL; a rename entry is followed by its source path as its own entry.
        var entries = r.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var paths = new List<string>();
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            if (e.Length < 4) continue;
            if (!IsBuildCache(e[3..])) paths.Add(e[3..]);
            if (e[0] is 'R' or 'C') i++; // skip the rename source
        }
        return paths;
    }

    /// The worktree's top-level folder: git status paths are relative to it, whichever subfolder git runs in.
    public async Task<string> TopLevelAsync(string dir, CancellationToken ct) =>
        Path.GetFullPath(Line((await GitAsync(dir, ct, "rev-parse", "--show-toplevel")).Output));

    /// A folder as git sees it (symlinks resolved): its top level and its path below it, or null when it is not in a git worktree.
    public static async Task<(string Top, string Prefix)?> RealFolderAsync(string dir, CancellationToken ct)
    {
        if (!Directory.Exists(dir)) return null;
        var r = await RawGitAsync(dir, ct, check: false, "rev-parse", "--show-toplevel", "--show-prefix");
        if (!r.Succeeded) return null;
        var lines = r.Output.Split('\n');
        return lines.Length < 2 ? null : (Path.GetFullPath(lines[0].TrimEnd('\r')), lines[1].TrimEnd('\r'));
    }

    /// Only git's line terminator goes: a folder name may end in a space.
    private static string Line(string output) => output.Split('\n')[0].TrimEnd('\r');

    /// Every file git knows in the worktree (tracked, plus untracked that are not ignored).
    public async Task<List<string>> RepoFilesAsync(string worktree, CancellationToken ct)
    {
        var r = await GitAsync(worktree, ct, "ls-files", "--cached", "--others", "--exclude-standard", "-z");
        return r.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// Everything the task has written on its team branch: committed since it was cut from the
    /// integration branch (the TestAuthor's tests), plus what is changed in the worktree now.
    public async Task<List<string>> TaskPathsAsync(string worktree, string runId, CancellationToken ct)
    {
        var committed = await GitAsync(worktree, ct, "diff", "--name-only", "-z", $"{IntegrationBranch(runId)}...HEAD"); // -z: git quotes a non-ASCII name otherwise
        return committed.Output.TrimEnd('\n').Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(p => !IsBuildCache(p))
            .Concat(await ChangedPathsAsync(worktree, ct))
            .Distinct().ToList();
    }

    /// The task's whole diff against where it was cut, committed and uncommitted, new files included (listed as intent-to-add
    /// for git to see them). Factory state is left out. Read through a private index, never the worktree's own.
    public async Task<string> TaskDiffAsync(string worktree, string runId, CancellationToken ct)
    {
        var from = await TaskBaseAsync(runId, worktree, ct); // not the tip: a sibling's merged files are not this task's deletions
        return (await DiffWithOwnIndexAsync(worktree, ct, ["diff", from, "--", .. Work, ":(exclude).factory"])).Output;
    }

    /// The task's files that exist now and differ from where it was cut, as (path, path at the base). A file git sees as
    /// renamed or moved (-M) carries its old path; a new file has none. Same private index as TaskDiffAsync.
    public async Task<List<(string Path, string? From)>> TaskChangesAsync(string worktree, string runId, CancellationToken ct)
    {
        var from = await TaskBaseAsync(runId, worktree, ct);
        var r = await DiffWithOwnIndexAsync(worktree, ct, ["diff", "-M", "--name-status", "-z", from, "--", .. Work, ":(exclude).factory"]);
        var e = r.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<(string, string?)>();
        for (var i = 0; i < e.Length; i++)
        {
            var status = e[i][0];
            if (status is 'R' or 'C' && i + 2 < e.Length) { changes.Add((e[i + 2], status == 'R' ? e[i + 1] : null)); i += 2; }
            else if (i + 1 < e.Length) { if (status != 'D') changes.Add((e[i + 1], null)); i++; }
        }
        return changes;
    }

    /// Runs one `git diff` that must see new files: the worktree's index is copied to a private temporary file, the new files are added
    /// there as intent-to-add, and the diff reads that copy. Checks run side by side, so the shared index (one lock, and a reset that could
    /// land between another call's add and diff) is never written. Because the shared index never holds an entry for a new file,
    /// RevertPathsAsync still sees it as untracked. The copy is deleted whether the diff succeeds, fails or is cancelled.
    private async Task<ProcessResult> DiffWithOwnIndexAsync(string worktree, CancellationToken ct, string[] diffArgs)
    {
        await CheckGitLinkAsync(worktree, ct);
        var shared = Path.GetFullPath((await GitAsync(worktree, ct, "rev-parse", "--path-format=absolute", "--git-path", "index")).Output.Trim());
        var own = Path.Combine(Path.GetTempPath(), $"factory-index-{Guid.NewGuid():N}");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = own };
        Task<ProcessResult> Run(string[] args) => RunOwnIndexAsync(worktree, env, ct, args);
        try
        {
            if (File.Exists(shared)) File.Copy(shared, own); // keeps git's file stamps, so unchanged files are not read again
            else await Run(["read-tree", "HEAD"]);
            await Run(["add", "-A", "-N", "--", .. Work]);
            return await Run(diffArgs);
        }
        finally
        {
            foreach (var f in new[] { own, own + ".lock" }) try { File.Delete(f); } catch (IOException) { }
        }
    }

    private async Task<ProcessResult> RunOwnIndexAsync(string worktree, IReadOnlyDictionary<string, string> env, CancellationToken ct, string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", .. WorktreeFlags, .. args], worktree, GitTimeout, env, ct);
        if (!r.Succeeded) throw new InvalidOperationException($"git {string.Join(' ', args)} failed in {worktree}:\n{r.Tail()}");
        return r;
    }

    /// The subject every Factory commit of frozen acceptance specs carries (AcceptanceSeed writes it).
    public const string AcceptanceSeedSubject = "factory: seed acceptance specs for ";

    /// Whether the copy of `path` in a worktree is one the Factory seeded earlier, judged from what any clone holds (git), never from .factory
    /// or the ledger, which exist on one machine only. The file must be committed with no uncommitted change (its record too). Two kinds of
    /// evidence, in this order. (1) The seed record committed beside it (AcceptanceSeed.RecordPath): it survives the squash merges the Factory's
    /// own PRs go through; the committed bytes must hash to what it says, and a record that is unreadable or does not fit refuses outright.
    /// (2) With no record (a repo built before records existed): every non-merge commit that ever touched the path has the Factory's seed subject
    /// and touches nothing outside tests/acceptance/, and the committed bytes are exactly what one of them wrote. Git's own view is used, not
    /// the file in the folder, so a CRLF checkout of an untouched file is untouched. Anything less is `WhyNot`, in plain words.
    /// `Unchanged`: the committed copy already equals `frozenHash`.
    public async Task<(bool Unchanged, string? WhyNot)> SeededCopyAsync(string worktree, string path, string frozenHash, CancellationToken ct)
    {
        var spec = $":(literal){path}";
        var record = AcceptanceSeed.RecordPath(path);
        if (!(await GitAsync(worktree, ct, check: false, "ls-files", "--error-unmatch", "--", spec)).Succeeded)
            return (false, "it is in the folder but not committed, so nothing shows the Factory wrote it");
        if ((await GitAsync(worktree, ct, "status", "--porcelain=v1", "--", spec, $":(literal){record}")).Output.Trim().Length > 0)
            return (false, "it (or its seed record) has changes that are not committed (changed after the Factory wrote it, or not written by it)");
        var head = await GitAsync(worktree, ct, check: false, "show", $"HEAD:{path}");
        if (head.Succeeded && Factory.Harness.Registry.DesigncHandoverReader.Hash16(head.Output) == frozenHash) return (true, null);

        // The seed record committed with the file survives a squash merge, which drops the seed commit; when there is one it alone decides (a
        // record that does not fit is a refusal, never a reason to fall back to history).
        var written = await GitAsync(worktree, ct, check: false, "show", $"HEAD:{record}");
        if (written.Succeeded)
        {
            if (AcceptanceSeed.ParseRecord(written.Output, path) is not { } recorded)
                return (false, $"its seed record {record} cannot be read, so nothing shows what the Factory wrote");
            return head.Succeeded && Factory.Harness.Registry.DesigncHandoverReader.Hash16(head.Output) == recorded ? (false, null)
                : (false, $"it differs from what the Factory recorded writing ({record}), so it was changed after the Factory wrote it");
        }

        var headBlob = (await GitAsync(worktree, ct, "rev-parse", $"HEAD:{path}")).Output.Trim();
        var log = await GitAsync(worktree, ct, "log", "--full-history", "--no-merges", "--format=%H%x09%s", "--", spec);
        var commits = log.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t', 2)).Where(c => c.Length == 2).Select(c => (Sha: c[0], Subject: c[1].Trim())).ToList();
        var seeds = new List<string>();
        string? foreign = null, mixed = null;
        foreach (var c in commits)
        {
            if (!c.Subject.StartsWith(AcceptanceSeedSubject, StringComparison.Ordinal) || c.Subject.Length == AcceptanceSeedSubject.Length) { foreign ??= $"{c.Sha[..7]} \"{c.Subject}\""; continue; }
            var files = (await GitAsync(worktree, ct, "diff-tree", "--no-commit-id", "--name-only", "-r", "--root", "-z", c.Sha)).Output
                .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (files.Any(f => !f.StartsWith("tests/acceptance/", StringComparison.Ordinal))) { mixed ??= c.Sha[..7]; continue; }
            var blob = await GitAsync(worktree, ct, check: false, "rev-parse", $"{c.Sha}:{path}");
            if (blob.Succeeded) seeds.Add(blob.Output.Trim());
        }
        if (seeds.Count == 0 && foreign is not null && mixed is null)
            return (false, $"the Factory did not write it (the commit that added it is {foreign}, not a Factory seed commit)");
        if (foreign is not null) return (false, $"the Factory wrote an earlier version, but it was changed after: {foreign}");
        if (mixed is not null) return (false, $"commit {mixed} has the Factory's message but also changed other files, so it is not clearly the Factory's");
        if (!seeds.Contains(headBlob)) return (false, "no Factory commit holds exactly these contents, so it was changed after the Factory wrote it");
        return (false, null);
    }

    /// Whether a path is committed and has no uncommitted change.
    public async Task<bool> IsCommittedCleanAsync(string worktree, string path, CancellationToken ct) =>
        (await GitAsync(worktree, ct, check: false, "ls-files", "--error-unmatch", "--", $":(literal){path}")).Succeeded
        && (await GitAsync(worktree, ct, "status", "--porcelain=v1", "--", $":(literal){path}")).Output.Trim().Length == 0;

    /// The (path, hash) of every file under tests/acceptance on the commit this run's integration branch was cut from: where it
    /// leaves `baseBranch`, which stays put however far the base branch moves later (a feature merged since is not on it). Empty when
    /// there is no such commit. Read from git objects, not a worktree, so it is the same on a resumed run.
    public async Task<List<(string Path, string Hash)>> AcceptanceOnBaseAsync(string runId, string baseBranch, CancellationToken ct)
    {
        var mb = await RawGitAsync(repoPath, ct, check: false, "merge-base", baseBranch, IntegrationBranch(runId));
        if (mb.ExitCode != 0 || mb.Output.Trim() is not { Length: > 0 } sha) return [];
        var listed = await RawGitAsync(repoPath, ct, check: false, "ls-tree", "-r", "--name-only", "-z", sha, "--", "tests/acceptance/");
        var files = new List<(string, string)>();
        if (listed.ExitCode != 0) return files;
        foreach (var path in listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(p => !Factory.Harness.Registry.AcceptanceFiles.IsRecord(p)))
        {
            var blob = await RawGitAsync(repoPath, ct, check: false, "show", $"{sha}:{path}");
            if (blob.ExitCode == 0) files.Add((path, Factory.Harness.Registry.DesigncHandoverReader.Hash16(blob.Output)));
        }
        return files;
    }

    /// The files the working tree changed since a ref (committed, staged, unstaged and untracked), repo-relative with forward slashes.
    /// For `arch check --since`, where there is no task base to measure from.
    public async Task<List<string>> PathsSinceAsync(string rev, CancellationToken ct)
    {
        var changed = await GitAsync(repoPath, ct, "diff", "--name-only", "--no-renames", "-z", rev, "--");
        var untracked = await GitAsync(repoPath, ct, "ls-files", "--others", "--exclude-standard", "-z");
        return [.. changed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Concat(untracked.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)).Distinct()];
    }

    /// A file as it was where the task was cut (the base `TaskDiffAsync` and `TaskChangesAsync` measure from, not the integration tip a sibling
    /// has moved since); null when it did not exist there.
    public async Task<string?> BaseFileAsync(string worktree, string runId, string path, CancellationToken ct)
    {
        var r = await GitAsync(worktree, ct, check: false, "show", $"{await TaskBaseAsync(runId, worktree, ct)}:{path}");
        return r.Succeeded ? r.Output : null;
    }

    /// Whether the base branch of the repo itself (not a worktree, not the working tree) has this file committed.
    public async Task<bool> BaseHasFileAsync(string baseBranch, string path, CancellationToken ct) =>
        (await GitAsync(repoPath, ct, check: false, "cat-file", "-e", $"{baseBranch}:{path}")).ExitCode == 0;

    /// The commit a worktree is at.
    public async Task<string> HeadAsync(string worktree, CancellationToken ct) =>
        (await GitAsync(worktree, ct, "rev-parse", "HEAD")).Output.Trim();

    /// The worktree as a git tree (what `commit -a` would record), so a later review can ask what the
    /// fix changed since this one. Written into the object store only; no commit, no ref.
    public async Task<string> SnapshotAsync(string worktree, CancellationToken ct)
    {
        await GitAsync(worktree, ct, ["add", "-A", "--", .. Work]);
        var tree = (await GitAsync(worktree, ct, "write-tree")).Output.Trim();
        await GitAsync(worktree, ct, "reset", "-q");
        return tree;
    }

    /// What changed in the worktree since `tree` (a SnapshotAsync result), new files included.
    public async Task<string> DiffSinceAsync(string worktree, string tree, CancellationToken ct)
    {
        await GitAsync(worktree, ct, ["add", "-A", "--", .. Work]);
        var diff = (await GitAsync(worktree, ct, ["diff", "--cached", tree, "--", .. Work, ":(exclude).factory"])).Output;
        await GitAsync(worktree, ct, "reset", "-q");
        return diff;
    }

    /// Undo changes to specific paths: restore tracked files, delete untracked ones.
    public async Task RevertPathsAsync(string worktree, IEnumerable<string> paths, CancellationToken ct)
    {
        foreach (var p in paths)
        {
            var tracked = await GitAsync(worktree, ct, check: false, "ls-files", "--error-unmatch", "--", p);
            if (tracked.ExitCode == 0)
                await GitAsync(worktree, ct, "checkout", "HEAD", "--", p);
            else
                File.Delete(Path.Combine(worktree, p));
        }
    }

    /// Checks leave the worktree as they found it: disposing reverts every path that was not
    /// changed before (generated sources, logs), so only what the agents wrote is ever committed.
    /// A path already changed before is left alone, even if the check rewrote it.
    /// Directories the check created are removed whole, git-ignored contents included (`p compile`
    /// generates a project with its own obj/, which the project around it would compile); build
    /// caches (bin/, obj/, node_modules/) are kept so the next build stays incremental.
    public async Task<IAsyncDisposable> LeaveAsFoundAsync(string worktree, CancellationToken ct)
    {
        var before = (await ChangedPathsAsync(worktree, ct)).ToHashSet();
        var dirs = Directories(worktree).ToHashSet();
        return new Restore(async () =>
        {
            var added = (await ChangedPathsAsync(worktree, CancellationToken.None)).Where(p => !before.Contains(p)).ToList();
            await RevertPathsAsync(worktree, added, CancellationToken.None);
            var created = Directories(worktree).Where(d => !dirs.Contains(d)).ToList();
            foreach (var d in created.Where(d => Directory.Exists(d) && !BuildCaches.Contains(Path.GetFileName(d))))
                Directory.Delete(d, recursive: true);
            return added.Count > 0 || created.Count > 0;
        });
    }


    /// Every directory in the worktree, not descending into .git or build caches. A directory
    /// is only yielded after its parent, so a created tree is removed from its top.
    private static IEnumerable<string> Directories(string root)
    {
        var pending = new Queue<string>([root]);
        while (pending.Count > 0)
            foreach (var d in Directory.EnumerateDirectories(pending.Dequeue()))
            {
                yield return d;
                if (Path.GetFileName(d) is not ".git" && !BuildCaches.Contains(Path.GetFileName(d))) pending.Enqueue(d);
            }
    }

    /// Take the implementation out of the worktree for the stashed-impl check: copy `paths` aside
    /// under the state dir, then revert them to HEAD. Disposing puts them back. Not `git stash`:
    /// the stash is shared by every worktree of the repo and teams run in parallel. A crash
    /// between the two leaves the copy and its manifest behind for RestoreStashAsync.
    public async Task<IAsyncDisposable> StashImplAsync(string worktree, IReadOnlyCollection<string> paths, string key, CancellationToken ct)
    {
        var dir = StashDir(key);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        var files = Path.Combine(dir, "files");
        Directory.CreateDirectory(files);
        var manifest = new List<StashEntry>();
        foreach (var p in paths)
        {
            var src = Path.Combine(worktree, p);
            var exists = File.Exists(src);
            if (exists)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(files, p))!);
                File.Copy(src, Path.Combine(files, p));
            }
            manifest.Add(new StashEntry(p, exists));
        }
        await File.WriteAllTextAsync(Path.Combine(dir, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(manifest), ct);
        await RevertPathsAsync(worktree, paths, ct);
        return new Restore(() => RestoreStashAsync(worktree, key, CancellationToken.None));
    }

    /// Put back a stash left by StashImplAsync. False when there is none.
    public async Task<bool> RestoreStashAsync(string worktree, string key, CancellationToken ct)
    {
        var dir = StashDir(key);
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); // crashed before the revert: nothing was taken
            return false;
        }
        var manifest = System.Text.Json.JsonSerializer.Deserialize<List<StashEntry>>(await File.ReadAllTextAsync(manifestPath, ct))!;
        foreach (var e in manifest)
        {
            var dst = Path.Combine(worktree, e.Path);
            if (e.Existed)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(Path.Combine(dir, "files", e.Path), dst, overwrite: true);
            }
            else if (File.Exists(dst)) File.Delete(dst);
        }
        Directory.Delete(dir, recursive: true);
        return true;
    }

    private string StashDir(string key) => Path.Combine(stateDir, "stash", key);

    private sealed record StashEntry(string Path, bool Existed);

    private sealed class Restore(Func<Task<bool>> restore) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await restore();
    }

    /// Fingerprint of uncommitted work, used to detect turns that changed nothing.
    public async Task<string> WorkFingerprintAsync(string worktree, CancellationToken ct)
    {
        var diff = await GitAsync(worktree, ct, ["diff", "HEAD", "--", .. Work]);
        var status = await GitAsync(worktree, ct, ["status", "--porcelain=v1", "-uall", "--", .. Work]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(diff.Output + "\n" + status.Output)));
    }

    public async Task<bool> CommitAllAsync(string worktree, string message, CancellationToken ct)
    {
        await GitAsync(worktree, ct, ["add", "-A", "--", .. Work]);
        var staged = await GitAsync(worktree, ct, check: false, "diff", "--cached", "--quiet");
        if (staged.ExitCode == 0) return false;
        await GitAsync(worktree, ct, "commit", "-m", message);
        return true;
    }

    /// Commit only `paths` (the TestAuthor's tests), leaving any other change in the worktree.
    public async Task<bool> CommitPathsAsync(string worktree, IReadOnlyCollection<string> paths, string message, CancellationToken ct)
    {
        if (paths.Count == 0) return false;
        var work = paths.Where(p => !IsBuildCache(p)).ToList();
        if (work.Count == 0) return false;
        await GitAsync(worktree, ct, ["add", "-A", "--", .. work]);
        var staged = await GitAsync(worktree, ct, check: false, "diff", "--cached", "--quiet");
        if (staged.ExitCode == 0) return false;
        await GitAsync(worktree, ct, "commit", "-m", message);
        return true;
    }

    /// Merge a finished team branch into integration. Serialised: teams in a wave finish in
    /// parallel, but only one merge touches the integration worktree at a time. Teams never
    /// overlap on declared writes, so a conflict here means something wrote outside its scope.
    public async Task MergeTeamAsync(string runId, string teamId, CancellationToken ct)
    {
        await _mergeLock.WaitAsync(ct);
        try
        {
            using var noStopMidMerge = RunGuard.Critical(runId); // a stop request waits until the merge is whole or aborted
            var integration = IntegrationPath(runId);
            var branch = TeamBranch(runId, teamId);
            var already = await GitAsync(integration, ct, check: false, "merge-base", "--is-ancestor", branch, "HEAD");
            if (already.ExitCode == 0) return;
            var merge = await GitAsync(integration, ct, check: false, "merge", "--no-ff", "-m", $"factory: merge {teamId}", branch);
            if (merge.ExitCode != 0)
                await FailMergeAsync(integration, branch, "integration", "--no-ff", $"merge of {branch} into integration conflicted:\n{merge.Tail()}", ct);
        }
        finally { _mergeLock.Release(); }
    }

    /// True when `worktree`'s HEAD already holds everything on the team's branch.
    public async Task<bool> HasTeamAsync(string runId, string teamId, string worktree, CancellationToken ct) =>
        (await GitAsync(worktree, ct, check: false, "merge-base", "--is-ancestor", TeamBranch(runId, teamId), "HEAD")).ExitCode == 0;

    /// Merge another team's finished branch into this team's worktree (a task of an earlier team was fixed after this team was cut). Idempotent.
    /// The caller sets uncommitted work aside first: nothing here touches it.
    public async Task MergeTeamIntoAsync(string runId, string teamId, string worktree, string ownTeam, CancellationToken ct)
    {
        if (await HasTeamAsync(runId, teamId, worktree, ct)) return;
        using var noStopMidMerge = RunGuard.Critical(runId);
        var merge = await GitAsync(worktree, ct, check: false, "merge", "--no-edit", "-m", $"factory: take the fix of {teamId}", TeamBranch(runId, teamId));
        if (merge.ExitCode == 0) return;
        await FailMergeAsync(worktree, TeamBranch(runId, teamId), TeamBranch(runId, ownTeam), "--no-edit", $"merge of {TeamBranch(runId, teamId)} into {worktree} conflicted:\n{merge.Tail()}", ct);
    }

    /// A merge that exited non-zero. Unmerged paths are read before the abort: only they make it a content conflict (a person can resolve it), not
    /// git's wording. The abort leaves no merge state behind; any other failure (a missing branch, a lock, a broken repository) is thrown as itself.
    private async Task FailMergeAsync(string dir, string branch, string into, string flag, string failure, CancellationToken ct)
    {
        var unmerged = await GitAsync(dir, ct, check: false, "diff", "--name-only", "-z", "--diff-filter=U");
        var files = unmerged.ExitCode == 0 ? unmerged.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];
        await GitAsync(dir, ct, check: false, "merge", "--abort");
        throw files.Length > 0 ? new MergeConflictException(new MergeConflict(branch, into, dir, flag, files), failure) : new InvalidOperationException(failure);
    }

    /// Lines changed and files changed between the base branch and integration.
    public async Task<(int Lines, List<string> Files)> DiffStatsAsync(string runId, string baseBranch, CancellationToken ct)
    {
        var r = await GitAsync(repoPath, ct, "diff", "--numstat", $"{baseBranch}...{IntegrationBranch(runId)}");
        var lines = 0;
        var files = new List<string>();
        foreach (var row in r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = row.Split('\t');
            if (cols.Length < 3) continue;
            lines += (int.TryParse(cols[0], out var a) ? a : 0) + (int.TryParse(cols[1], out var d) ? d : 0);
            files.Add(cols[2]);
        }
        return (lines, files);
    }

    /// The trailer line a commit of one unit of a change carries (TeamRunner writes it).
    public static string UnitTrailer(string unit) => $"factory-unit: {unit}";

    public Task PushAsync(string branch, CancellationToken ct) =>
        GitAsync(repoPath, ct, "push", "--force-with-lease", "origin", branch);

    /// Brings origin/{branch} up to date, e.g. the base branch a PR was merged into on GitHub.
    public Task FetchAsync(string branch, CancellationToken ct) =>
        GitAsync(repoPath, ct, "fetch", "origin", branch);

    /// Whether `rev` (a branch, remote branch or tag) names a commit in this repo. Exit 1 is "no such ref"; any other failure
    /// (not a repo, git broken) throws, so it is never mistaken for a missing ref.
    public async Task<bool> BaseHasRefAsync(string rev, CancellationToken ct)
    {
        var r = await GitAsync(repoPath, ct, check: false, "rev-parse", "--verify", "--quiet", $"{rev}^{{commit}}");
        return r.ExitCode switch
        {
            0 => true,
            1 => false,
            _ => throw new InvalidOperationException($"git rev-parse {rev} failed in {repoPath} (exit {r.ExitCode}): {r.Tail(300)}"),
        };
    }

    private async Task<bool> BranchExistsAsync(string branch, CancellationToken ct) =>
        (await GitAsync(repoPath, ct, check: false, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}")).ExitCode == 0;

    private Task<ProcessResult> GitAsync(string dir, CancellationToken ct, params string[] args) =>
        GitAsync(dir, ct, check: true, args);

    private async Task<ProcessResult> GitAsync(string dir, CancellationToken ct, bool check, params string[] args)
    {
        await CheckGitLinkAsync(dir, ct);
        // Factory worktrees only: the person's own checkout keeps its settings (a different autocrlf would make it look modified).
        var own = args is ["worktree", "add", ..] || IsFactoryWorktree(dir);
        return await RawGitAsync(dir, ct, check, own ? [.. WorktreeFlags, .. args] : args);
    }

    /// Worktrees the Factory creates are checked out and read without line-ending conversion (a Windows `core.autocrlf=true` would turn LF into CRLF,
    /// which breaks shell scripts and changes the hash of frozen files) and with long paths (node_modules goes deeper than 260 characters).
    public static readonly string[] WorktreeFlags = ["-c", "core.autocrlf=false", "-c", "core.longpaths=true"];

    private bool IsFactoryWorktree(string dir) =>
        (Path.GetFullPath(dir) + Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(Path.Combine(stateDir, "worktrees")) + Path.DirectorySeparatorChar, PathComparison);

    /// Windows paths differ in case (a drive letter) between what git writes and what the OS returns.
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// A sandbox can write everything in its worktree, the .git link included, and git runs here on the host: a link to a
    /// git directory the sandbox wrote would run that directory's hooks and config outside the container. So a worktree
    /// must still link into this repository's own worktrees folder, which is not mounted in any sandbox.
    private async Task CheckGitLinkAsync(string dir, CancellationToken ct)
    {
        var root = Path.GetFullPath(Path.Combine(stateDir, "worktrees")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(dir);
        if (!full.StartsWith(root, PathComparison) || !Directory.Exists(full)) return;

        var link = Path.Combine(full, ".git");
        var info = new FileInfo(link);
        var text = info.Exists && info.LinkTarget is null ? await File.ReadAllTextAsync(link, ct) : "";
        var worktrees = Path.Combine(await GitCommonDirAsync(ct), "worktrees") + Path.DirectorySeparatorChar;
        if (!text.StartsWith("gitdir: ", StringComparison.Ordinal)
            || !Path.GetFullPath(text["gitdir: ".Length..].Trim(), full).StartsWith(worktrees, PathComparison)
            || !LinksBack(Path.GetFullPath(text["gitdir: ".Length..].Trim(), full), link))
            throw new InvalidOperationException($"{link} no longer links into its own entry under {worktrees}: refusing to run git there");
    }

    /// Being inside the worktrees folder is not enough: a link repointed at another team's entry would pass. An entry
    /// names the worktree it belongs to in its `gitdir` file (outside every sandbox), so the link must be this worktree's own.
    private static bool LinksBack(string entry, string link)
    {
        var back = Path.Combine(entry, "gitdir");
        if (!File.Exists(back)) return false;
        return string.Equals(Path.GetFullPath(File.ReadAllText(back).Trim()), Path.GetFullPath(link), PathComparison); // as git wrote it, like the prefix check above
    }

    private string? _gitCommonDir;

    private async Task<string> GitCommonDirAsync(CancellationToken ct)
    {
        if (_gitCommonDir is null)
        {
            var r = await RawGitAsync(repoPath, ct, check: true, "rev-parse", "--path-format=absolute", "--git-common-dir");
            _gitCommonDir = Path.GetFullPath(r.Output.Trim());
        }
        return _gitCommonDir;
    }

    private static Task<ProcessResult> RawGitAsync(string dir, CancellationToken ct, params string[] args) =>
        RawGitAsync(dir, ct, check: true, args);

    /// No hooks and no fsmonitor, whatever the config says: a repository's core.hooksPath can point at tracked files, which
    /// agents write. The factory's own gates stand in for a repository's hooks.
    private static async Task<ProcessResult> RawGitAsync(string dir, CancellationToken ct, bool check, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", .. args], dir, GitTimeout, ct: ct);
        if (check && !r.Succeeded)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed in {dir}:\n{r.Tail()}");
        return r;
    }
}

/// A detached checkout of the integration branch; disposing removes it.
public sealed class BaselineCheckout(string path, Func<Task> remove) : IAsyncDisposable
{
    public string Path { get; } = path;
    public async ValueTask DisposeAsync() => await remove();
}
