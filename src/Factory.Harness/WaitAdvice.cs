namespace Factory.Harness;

/// What to tell a person when a run parked only because a person has to act (not a failure). Shared by the park messages and `explain`, which must agree.
public static class WaitAdvice
{
    public const string MergeOutcome = "awaiting_merge";
    public const string ApprovalOutcome = "awaiting_approval";
    public const string ManualPrefix = "waiting on a manual check: ";

    /// The park message of a finished build whose merge answer needs a terminal that is not there.
    public static string MergeMessage(string? url, string command) =>
        $"{MergeOutcome}{(url is null ? "" : " " + url)}: the build is finished and every check passed; nothing failed. A person must approve the merge, and this run has no terminal to ask on. " +
        $"Nothing was merged. {MergeNext(command)}";

    public static string MergeNext(string command) =>
        $"To answer, run this where you can type: {command}. It goes straight to the merge question; nothing is built again.";

    /// The command that records a manual check. `repo` is left out when the caller does not have a path to show.
    public static string RecordCheckCommand(string? repo, string runId, string check) =>
        $"factory-s2 verify {(repo is null ? "" : $"--repo {repo} ")}--run-id {runId} --check \"{check}\" --by <you> [--outcome deferred --note \"why\"]";
}
