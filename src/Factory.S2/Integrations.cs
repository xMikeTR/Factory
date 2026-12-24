using System.Text.Json;
using Factory.Core;
using Factory.Harness;

namespace Factory.S2;

public interface IPullRequests
{
    /// Idempotent: returns the existing PR for `head` if there is one.
    Task<string> EnsurePullRequestAsync(string head, string baseBranch, string title, string body, CancellationToken ct);
    /// Hands the merge to the host once its own checks pass. `headSha` is the commit the Factory evaluated: GitHub refuses to merge if
    /// the PR head has moved off it. (Azure DevOps cannot pin auto-complete to a commit; see AzCliPullRequests.)
    Task EnableAutoMergeAsync(string url, string headSha, CancellationToken ct);
}

/// A real PR host (not dry-run) that can say a person merged the run's PR: `factory-s2 close` asks it.
public interface IMergedPullRequests
{
    /// The url of the merged PR from `head`, or null when none is merged.
    Task<string?> MergedPullRequestAsync(string head, CancellationToken ct);
}

/// A PR host whose comments carry approvals (`/approve <reason>`, `/verified <check>`). Tiered
/// mode reads them on every run: too few parks the run, enough merges it. Without this the
/// merge-approval port asks a human instead (dry-run).
public interface IApprovalComments
{
    Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct);
    /// The commit the PR branch is at on the host right now (full sha). Can lag a push by a moment.
    Task<string> HeadAsync(string url, CancellationToken ct);
    /// Merges only if the PR head is still `headSha`; the host refuses (throws) if someone pushed since.
    Task MergeAsync(string url, string headSha, CancellationToken ct);
}

/// What a PR host says about a PR's life: `State` is open | merged | closed (completed | abandoned on Azure DevOps), `AutoMerge` is
/// true while host auto-merge (GitHub) or auto-complete (Azure DevOps) is set on it.
public sealed record PullRequestLifecycle(string State, bool AutoMerge);

/// A PR host that can say whether a PR is still open for a person's approval, or was merged, closed or handed to auto-merge.
public interface IPullRequestLifecycle
{
    Task<PullRequestLifecycle> LifecycleAsync(string url, CancellationToken ct);
}

/// GitHub via the gh CLI, authenticated as the operator. Who may approve is the policy's
/// allow-list (Merge.approvals), never "whoever commented".
public sealed class GhCliPullRequests(string repoPath, string gh = "gh") : IPullRequests, IApprovalComments, IMergedPullRequests, IPullRequestState, IPullRequestLifecycle
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public async Task<string> EnsurePullRequestAsync(string head, string baseBranch, string title, string body, CancellationToken ct)
    {
        var existing = await Gh(ct, "pr", "list", "--head", head, "--state", "open", "--json", "url", "--jq", ".[0].url");
        if (!string.IsNullOrWhiteSpace(existing)) return existing;

        var bodyFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(bodyFile, body, ct);
        try { return await Gh(ct, "pr", "create", "--head", head, "--base", baseBranch, "--title", title, "--body-file", bodyFile); }
        finally { File.Delete(bodyFile); }
    }

    public Task EnableAutoMergeAsync(string url, string headSha, CancellationToken ct) => Gh(ct, "pr", "merge", url, "--auto", "--squash", "--match-head-commit", headSha);

    public Task MergeAsync(string url, string headSha, CancellationToken ct) => Gh(ct, "pr", "merge", url, "--squash", "--match-head-commit", headSha);

    public Task<string> HeadAsync(string url, CancellationToken ct) => Gh(ct, "pr", "view", url, "--json", "headRefOid", "--jq", ".headRefOid");

    public async Task<bool> IsCompletedAsync(string url, CancellationToken ct) =>
        await Gh(ct, "pr", "view", url, "--json", "state", "--jq", ".state") == "MERGED";

    public async Task<PullRequestLifecycle> LifecycleAsync(string url, CancellationToken ct) =>
        ParseLifecycle(await Gh(ct, "pr", "view", url, "--json", "state,autoMergeRequest"));

    /// `{"state":"OPEN|CLOSED|MERGED","autoMergeRequest":null|{...}}`.
    public static PullRequestLifecycle ParseLifecycle(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var state = r.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString()!.ToLowerInvariant() : "open";
        var auto = r.TryGetProperty("autoMergeRequest", out var a) && a.ValueKind == JsonValueKind.Object;
        return new(state is "merged" or "closed" ? state : "open", auto);
    }

    public async Task<string?> MergedPullRequestAsync(string head, CancellationToken ct)
    {
        var url = await Gh(ct, "pr", "list", "--head", head, "--state", "merged", "--json", "url", "--jq", ".[0].url");
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    public async Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct)
    {
        return ParseComments(await Gh(ct, "pr", "view", url, "--json", "comments"));
    }

    /// A comment with no author (a deleted account) or no body is kept with empty text, so it can never count as an approval.
    public static IReadOnlyList<PrComment> ParseComments(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("comments", out var comments) || comments.ValueKind != JsonValueKind.Array) return [];
        static string Text(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return comments.EnumerateArray()
            .Select(c => new PrComment(
                c.ValueKind == JsonValueKind.Object && c.TryGetProperty("author", out var a) ? Text(a, "login") : "",
                Text(c, "body")))
            .ToList();
    }

    private async Task<string> Gh(CancellationToken ct, params string[] args)
    {
        var r = await ProcessRunner.RunAsync(gh, args, repoPath, Timeout, ct: ct);
        if (!r.Succeeded) throw new InvalidOperationException($"gh {string.Join(' ', args)} failed:\n{r.Tail()}");
        return r.Output.Trim();
    }
}

/// Azure DevOps Repos via the az CLI (azure-devops extension), signed in as the operator. The organisation,
/// project and repository come from the repo's origin remote (az's --detect), so nothing about them is configured.
/// Approval is the branch policy (required reviewers, reset votes on push) at the head the Factory built, never comments or a Factory allow-list.
public sealed class AzCliPullRequests(string repoPath, string az = "az") : IPullRequests, IMergedPullRequests, IApprovalComments, IPolicyApprovals, IPullRequestState, IPullRequestLifecycle
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// Azure DevOps refuses a PR description over 4000 characters.
    public const int MaxDescription = 4000;

    /// "<repository web url>/pullrequest/<id>" for the first PR of a list or a created one.
    private const string UrlOf = "join('/pullrequest/', [repository.webUrl, to_string(pullRequestId)])";

    public async Task<string> EnsurePullRequestAsync(string head, string baseBranch, string title, string body, CancellationToken ct)
    {
        var existing = await Az(ct, "repos", "pr", "list", "--source-branch", head, "--status", "active", "--query", $"[0].{UrlOf}", "-o", "tsv");
        if (!string.IsNullOrWhiteSpace(existing)) return existing;
        return await Az(ct, "repos", "pr", "create", "--source-branch", head, "--target-branch", baseBranch,
            "--title", title, "--description", Description(body), "--query", UrlOf, "-o", "tsv");
    }

    /// `headSha` is not used: `az repos pr update --auto-complete` takes no commit to match, so a push after this call is completed
    /// without the Factory's gates unless a branch policy (reset votes on push, build validation) stops it. The caller still parks on a moved head before calling.
    public Task EnableAutoMergeAsync(string url, string headSha, CancellationToken ct) =>
        Az(ct, "repos", "pr", "update", "--id", IdOf(url), "--auto-complete", "true", "--squash", "true");

    public async Task<string?> MergedPullRequestAsync(string head, CancellationToken ct)
    {
        var url = await Az(ct, "repos", "pr", "list", "--source-branch", head, "--status", "completed", "--query", $"[0].{UrlOf}", "-o", "tsv");
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    /// No comments are read on Azure DevOps: an approval is a policy evaluation, not a `/approve` line.
    public Task<IReadOnlyList<PrComment>> CommentsAsync(string url, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrComment>>([]);

    public async Task<string> HeadAsync(string url, CancellationToken ct) => (await ShowAsync(url, ct)).Head;

    public async Task<PullRequestLifecycle> LifecycleAsync(string url, CancellationToken ct) =>
        ParseLifecycle(await Az(ct, "repos", "pr", "show", "--id", IdOf(url), "-o", "json"));

    /// `{"status":"active|abandoned|completed","autoCompleteSetBy":{...}|absent}`.
    public static PullRequestLifecycle ParseLifecycle(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var status = r.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString()!.ToLowerInvariant() : "active";
        var auto = r.TryGetProperty("autoCompleteSetBy", out var a) && a.ValueKind == JsonValueKind.Object;
        return new(status switch { "completed" => "merged", "abandoned" => "closed", _ => "open" }, auto);
    }

    public async Task<bool> IsCompletedAsync(string url, CancellationToken ct) =>
        await Az(ct, "repos", "pr", "show", "--id", IdOf(url), "--query", "status", "-o", "tsv") == "completed";

    public async Task<PolicyApproval> ApprovedPerPolicyAsync(string url, CancellationToken ct) =>
        AzdoPolicies.Evaluate(await Az(ct, "repos", "pr", "policy", "list", "--id", IdOf(url), "-o", "json"));

    /// Completes (squash) only while the source is still `headSha`: ADO rejects a stale lastMergeSourceCommit. `az repos pr update`
    /// cannot pin a commit, so this is the REST call through `az devops invoke`.
    public async Task MergeAsync(string url, string headSha, CancellationToken ct)
    {
        var pr = await ShowAsync(url, ct);
        var bodyFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(bodyFile, JsonSerializer.Serialize(new
        {
            status = "completed",
            lastMergeSourceCommit = new { commitId = headSha },
            completionOptions = new { mergeStrategy = "squash" },
        }), ct);
        try
        {
            await Az(ct, "devops", "invoke", "--area", "git", "--resource", "pullRequests",
                "--route-parameters", $"project={pr.Project}", $"repositoryId={pr.RepositoryId}", $"pullRequestId={IdOf(url)}",
                "--http-method", "PATCH", "--in-file", bodyFile, "--api-version", "7.1", "--detect", "true", "-o", "none");
        }
        finally { File.Delete(bodyFile); }
    }

    private async Task<(string Head, string Project, string RepositoryId)> ShowAsync(string url, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Az(ct, "repos", "pr", "show", "--id", IdOf(url), "-o", "json"));
        var root = doc.RootElement;
        return (root.GetProperty("lastMergeSourceCommit").GetProperty("commitId").GetString()!,
            root.GetProperty("repository").GetProperty("project").GetProperty("name").GetString()!,
            root.GetProperty("repository").GetProperty("id").GetString()!);
    }

    /// The body as is when it fits, else cut with a note pointing at the full one in the run folder.
    public static string Description(string body)
    {
        const string cut = "\n\n(cut to fit Azure DevOps; the full body is in the run's ledger and .factory/runs/<id>/)";
        return body.Length <= MaxDescription ? body : body[..(MaxDescription - cut.Length)] + cut;
    }

    public static string IdOf(string url) => url.TrimEnd('/')[(url.TrimEnd('/').LastIndexOf('/') + 1)..];

    private async Task<string> Az(CancellationToken ct, params string[] args)
    {
        var r = await ProcessRunner.RunAsync(az, args, repoPath, Timeout, ct: ct);
        if (!r.Succeeded) throw new InvalidOperationException($"az {string.Join(' ', args)} failed:\n{r.Tail()}");
        return r.Output.Trim();
    }
}

/// Local runs: writes the PR body to the run directory instead of calling GitHub.
public sealed class DryRunPullRequests(string runDirRoot) : IPullRequests
{
    public async Task<string> EnsurePullRequestAsync(string head, string baseBranch, string title, string body, CancellationToken ct)
    {
        var path = Path.Combine(runDirRoot, head.Replace('/', '_') + ".pr.md");
        Directory.CreateDirectory(runDirRoot);
        await File.WriteAllTextAsync(path, $"# {title}\n\n{head} -> {baseBranch}\n\n{body}", ct);
        return new Uri(path).AbsoluteUri;
    }

    public Task EnableAutoMergeAsync(string url, string headSha, CancellationToken ct) => Task.CompletedTask;
}

/// Where merge-approval requests go. Console for the Phase 2 slice; a GitHub webhook in production.
/// Needs-decisions do not come here: they park the run in the registry (see WaveExecutor).
public interface IHumanChannel
{
    Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct);
}

public sealed class ConsoleHumanChannel(Func<string?>? readLine = null) : IHumanChannel
{
    private readonly Func<string?> _readLine = readLine ?? Console.ReadLine;

    public Task<MergeApprovalResponse> ApproveAsync(MergeApprovalRequest request, CancellationToken ct)
    {
        Console.WriteLine($"\n[merge-approval] {request.Tier}: {request.PullRequestUrl}");
        foreach (var r in request.Reasons) Console.WriteLine($"  - {r}");
        Console.Write("  Type 'merged <your name>' once approved and merged, anything else to stop: ");
        // No line at all (no terminal, or the input has ended) means nobody answered: that is not a "no".
        var typed = _readLine();
        return Task.FromResult(typed is null ? new MergeApprovalResponse(request.RunId, false, null, NoAnswer: true) : Answer(request.RunId, typed));
    }

    /// `merged` alone, or `merged <name>`. A word that only starts with it ("mergedd", "merged-not-yet") stops the run.
    public static MergeApprovalResponse Answer(string runId, string typed)
    {
        var line = typed.Trim();
        var merged = line.Equals("merged", StringComparison.OrdinalIgnoreCase)
            || (line.StartsWith("merged", StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(line[6]));
        return new MergeApprovalResponse(runId, merged, merged && line.Length > 6 ? line[6..].Trim() : null);
    }
}
