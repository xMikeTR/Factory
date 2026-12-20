using System.Text.Json;

namespace Factory.S2;

/// What Azure DevOps says about a PR's branch policies at the commit it evaluated.
public sealed record PolicyApproval(bool Approved, bool PolicyMissing, string Why);

/// A PR host whose approval is the host's own branch policy (Azure DevOps), not allow-listed comments.
public interface IPolicyApprovals
{
    /// Whether every blocking policy on the PR passes (and a required-reviewer policy exists). The caller checks the head separately.
    Task<PolicyApproval> ApprovedPerPolicyAsync(string url, CancellationToken ct);
}

/// Reads `az repos pr policy list` and `az repos policy list` output. Pure, so the shapes are tested without Azure DevOps.
public static class AzdoPolicies
{
    /// "Required reviewers" and "Minimum number of reviewers" policy types.
    private static readonly string[] ReviewerTypeIds = ["fd2167ab-b0be-447a-8ec8-39368250530e", "fa4e907d-c16b-4a4c-9dfa-4906e5d171dd"];

    /// `az repos pr policy list --id N` (one evaluation per policy). Approved only when a blocking reviewer policy exists
    /// and every blocking policy is `approved`. A blocking policy that does not apply to this PR is ignored, except a reviewer one.
    public static PolicyApproval Evaluate(string json)
    {
        var evals = Items(json);
        var blocking = evals.Where(e => Config(e) is { } c && Flag(c, "isEnabled") && Flag(c, "isBlocking")).ToList();
        var reviewers = blocking.Where(e => IsReviewer(Config(e)!.Value)).ToList();
        if (reviewers.Count == 0)
            return new(false, true, "the PR has no blocking required-reviewer policy, so ADO approval cannot be read; add a required reviewers / minimum reviewers policy (blocking) to the target branch");
        var notPassing = blocking.Where(e => Status(e) != "approved" && !(Status(e) == "notapplicable" && !IsReviewer(Config(e)!.Value))).ToList();
        if (notPassing.Count > 0)
            return new(false, false, string.Join("; ", notPassing.Select(e => $"{Name(e)} is {Status(e)}")));
        return new(true, false, "");
    }

    /// `az repos policy list --branch B --detect true`: null when the branch has a blocking reviewer policy that resets votes on push.
    public static string? BranchProblem(string json, string branch)
    {
        var reviewers = Items(json).Where(p => Flag(p, "isEnabled") && Flag(p, "isBlocking") && IsReviewer(p)).ToList();
        if (reviewers.Count == 0)
            return $"{branch} has no blocking required-reviewer policy on Azure DevOps, so the Factory will never treat a PR as approved";
        if (!reviewers.Any(p => p.TryGetProperty("settings", out var s) && Flag(s, "resetOnSourcePush")))
            return $"the reviewer policy on {branch} does not reset votes on new pushes (resetOnSourcePush), so an approval could carry over to code nobody read";
        return null;
    }

    private static List<JsonElement> Items(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList() : [];
    }

    private static JsonElement? Config(JsonElement e) => e.TryGetProperty("configuration", out var c) && c.ValueKind == JsonValueKind.Object ? c : null;

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool IsReviewer(JsonElement policy) =>
        policy.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Object
        && t.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && ReviewerTypeIds.Contains(id.GetString()!, StringComparer.OrdinalIgnoreCase);

    private static string Status(JsonElement e) => (e.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "unknown").ToLowerInvariant();

    private static string Name(JsonElement e) =>
        Config(e) is { } c && c.TryGetProperty("type", out var t) && t.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "a policy";
}
