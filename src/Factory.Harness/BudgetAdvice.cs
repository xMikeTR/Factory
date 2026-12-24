namespace Factory.Harness;

/// What to tell a person when a task ended because it used up its turns or its verify attempts. Neither is a design
/// problem: the same run id carries on from the ledger once the limit is raised (replay applies the new limit), and the
/// task's uncommitted changes stay in its worktree. Shared by the checkpoint message and `explain`, which must agree.
public static class BudgetAdvice
{
    /// "turns" or "verify" when the failure text (`T-004: TurnBudgetExhausted 8`) says the task ran out of that; otherwise null.
    public static string? Kind(string? why) =>
        why is null ? null
        : why.Contains("TurnBudgetExhausted", StringComparison.Ordinal) ? "turns"
        : why.Contains("VerifyBudgetExhausted", StringComparison.Ordinal) ? "verify"
        : null;

    public static string NextStep(string kind, string runId) => kind == "turns"
        ? $"the task used all its turns before it passed, so the design does not need to change; re-run with --run-id {runId} and a higher FACTORY_MAX_TURNS (default 8): it carries on from where it stopped and keeps its uncommitted changes"
        : $"the task used all its verify attempts without passing; re-run with --run-id {runId} and a higher FACTORY_MAX_VERIFY_ATTEMPTS (default 3) to give it more attempts, and if the same check keeps failing, fix that check or the design first";
}
