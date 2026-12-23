using System.Text.Json;
using Factory.Core;
using Factory.Harness.Policy;
using Factory.S2.Git;
using FsCore = Factory.Core.Core;

namespace Factory.S2.Quality;

/// The UI regression guard over a task's worktree: what the UI offered where this task started (its branch point on the integration branch, not a sibling's later merge) and what
/// the human-owned contract lists, against what the worktree offers now. Names only (see UiInventory); no build, so it is cheap.
public static class UiGate
{
    public static async Task<IReadOnlyList<UiViolation>> CheckAsync(
        GitWorkspace git, string worktree, string runId, UiPolicy policy, IReadOnlyList<UiItem> contract, IReadOnlyList<UiItem> authorised, CancellationToken ct) =>
        (await CheckWithBaselineAsync(git, worktree, runId, policy, contract, authorised, ct)).Violations;

    /// The violations and what the baseline offered, so a caller can tell a contract item that was never there from one the task removed.
    public static async Task<(IReadOnlyList<UiViolation> Violations, IReadOnlySet<UiItem> Baseline)> CheckWithBaselineAsync(
        GitWorkspace git, string worktree, string runId, UiPolicy policy, IReadOnlyList<UiItem> contract, IReadOnlyList<UiItem> authorised, CancellationToken ct)
    {
        var (globs, testGlobs) = Globs(policy);
        await using var checkout = await git.BaselineCheckoutAsync(runId, ct, await git.TaskBaseAsync(runId, worktree, ct));
        var baseline = UiInventory.Scan(checkout.Path, globs, testGlobs);
        var violations = UiGuard.check(FsCore.ToList(contract), FsCore.ToList(authorised), FsCore.ToList(baseline), FsCore.ToList(UiInventory.Scan(worktree, globs, testGlobs))).ToList();
        return (violations, baseline.ToHashSet());
    }

    /// The files the guard scans: the policy's globs, else the defaults. The plan check reads with the same ones.
    public static (IReadOnlyList<PathPattern> Ui, IReadOnlyList<PathPattern> Test) Globs(UiPolicy? policy) =>
        (policy is { Globs.Count: > 0 } ? policy.Globs : UiInventory.DefaultGlobs, policy is { TestGlobs.Count: > 0 } ? policy.TestGlobs : UiInventory.DefaultTestGlobs);

    /// What a designer reads (and the agent is told to restore).
    public static string Line(UiViolation v) => v switch
    {
        UiViolation.Removed r => $"- {Describe(r.Item)} existed and is gone",
        UiViolation.NowSkipped s => $"- {Describe(s.Item)} is now skipped",
        UiViolation.ContractMissing c when c.Item.Kind.Tag == UiItemKind.Tags.PlacementId => $"- {Describe(c.Item)} is a placement of the approved spec for this page and is missing",
        UiViolation.ContractMissing c => $"- {Describe(c.Item)} is in .factory/ui-contract.yaml and is missing",
        _ => throw new ArgumentOutOfRangeException(nameof(v)),
    };

    public static UiItem ItemOf(UiViolation v) => v switch
    {
        UiViolation.Removed r => r.Item,
        UiViolation.NowSkipped s => s.Item,
        UiViolation.ContractMissing c => c.Item,
        _ => throw new ArgumentOutOfRangeException(nameof(v)),
    };

    public static string Describe(UiItem i) => i.Kind.Tag switch
    {
        var t when t == UiItemKind.Tags.TestId => $"data-testid \"{i.Id}\"",
        var t when t == UiItemKind.Tags.Route => $"route \"{i.Id}\"",
        var t when t == UiItemKind.Tags.PlacementId => $"data-ui-id \"{i.Id}\"",
        _ => $"UI test \"{i.Id}\"",
    };

    /// The ledger payload of an accepted removal.
    public static string Encode(IEnumerable<UiItem> items, string? note) =>
        JsonSerializer.Serialize(new { items = items.Select(i => new { kind = i.Kind.ToString(), id = i.Id }), note });

    public static IReadOnlyList<UiItem> Decode(string payload) =>
        JsonDocument.Parse(payload).RootElement.GetProperty("items").EnumerateArray()
            .Select(e => new UiItem(e.GetProperty("kind").GetString() switch
            {
                "TestId" => UiItemKind.TestId,
                "Route" => UiItemKind.Route,
                "SkippedTest" => UiItemKind.SkippedTest,
                "PlacementId" => UiItemKind.PlacementId,
                _ => UiItemKind.UiTest,
            }, e.GetProperty("id").GetString()!)).ToList();
}
