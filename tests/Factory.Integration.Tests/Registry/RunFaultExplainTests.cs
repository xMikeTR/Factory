using System.Text.Json;
using Factory.Harness;
using Xunit;

namespace Factory.Integration.Tests.Registry;

/// What `explain` says for the faults seen in live runs: a git worktree race, request failures that are not "unlisted",
/// a first reply that was unreadable but recovered, and the output tail of a failed task check.
public class RunFaultExplainTests
{
    private const string Run = "r1";
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_797_948_454_000);
    private static LedgerEvent At(int s, LedgerEvent e) => e with { Ts = T0.AddSeconds(s), TraceId = null };
    private static LedgerEvent Started(int s) => At(s, new(Run, "S2", "start", LedgerKinds.RunStarted));
    private static LedgerEvent Ended(int s, string status, string detail) =>
        At(s, new(Run, "S2", "finalize", LedgerKinds.Run, Outcome: status, Payload: JsonSerializer.Serialize(new { RunId = Run, Status = status, Detail = detail })));
    private static LedgerEvent UiVerify(int s) =>
        At(s, new(Run, "S2", "ui", LedgerKinds.Verify, Outcome: "failed", Payload: """{"name":"ui:orders-grid","ExitCode":1,"kinds":["request"]}"""));
    private static LedgerEvent RequestFail(int s, string detail) =>
        At(s, new(Run, "S2", "integration_verify", LedgerKinds.UiCheckFailed, TaskId: "T-001", Outcome: "failed", Payload: JsonSerializer.Serialize(new { screen = "orders-grid", kind = "request", detail })));

    [Fact]
    public void A_git_worktree_add_that_failed_to_read_a_sibling_is_named_as_the_worktree_race()
    {
        var e = RunExplainer.Explain([Started(0), Ended(1, "failed", "team-T-002: git worktree add -b b /w/team-T-002 failed (128): fatal: failed to read .git/worktrees/team-T-001/commondir: Success")]);
        Assert.Equal("worktree_race", e.Cause);
        Assert.Equal("factory", e.FixIn);
        Assert.Contains(e.Evidence, l => l.Contains("commondir"));
    }

    [Fact]
    public void Other_git_failures_are_not_called_a_worktree_race()
    {
        var e = RunExplainer.Explain([Started(0), Ended(1, "failed", "git worktree add failed (128): fatal: 'x' is already checked out")]);
        Assert.NotEqual("worktree_race", e.Cause);
    }

    [Theory]
    [InlineData("never called: GET /api/orders", "never made")]
    [InlineData("request shape: POST /api/orders differs", "never made")]
    public void A_request_check_that_is_not_an_unlisted_request_does_not_claim_the_request_was_unlisted(string detail, string expectInNext)
    {
        var e = RunExplainer.Explain([Started(0), UiVerify(1), RequestFail(2, detail), Ended(3, "integration_failed", "x")]);
        Assert.Equal("tests_failed", e.Cause);
        Assert.Equal("code", e.FixIn);
        Assert.DoesNotContain(e.Evidence, l => l.Contains("neither the spec's data sources"));
        Assert.Contains(e.Evidence, l => l.StartsWith("request: " + detail[..detail.IndexOf(':')]));
        Assert.Contains(e.Next, n => n.Contains(expectInNext));
    }

    [Fact]
    public void A_request_check_with_no_per_request_rows_makes_no_unlisted_claim()
    {
        var e = RunExplainer.Explain([Started(0), UiVerify(1), Ended(2, "integration_failed", "x")]);
        Assert.DoesNotContain(e.Evidence, l => l.Contains("neither the spec's data sources"));
    }

    [Fact]
    public void A_reply_that_was_unreadable_but_recovered_on_retry_says_so_in_the_timeline()
    {
        var recovered = At(1, new(Run, "S2", "s2-implementer", LedgerKinds.ModelText, TaskId: "T-001", Outcome: "unreadable",
            Payload: """{"chars":30,"reply":"<invoke name=\"x\">","truncated":false,"retried":true,"recovered":true}"""));
        var e = RunExplainer.Explain([Started(0), recovered, Ended(2, "failed", "x")]);
        Assert.Contains(e.Timeline, t => t.Line.Contains("recovered on retry"));
    }

    [Fact]
    public void A_failed_task_check_shows_the_end_of_its_output()
    {
        var tail = string.Join("\n", Enumerable.Range(1, 12).Select(i => "line " + i));
        var verify = At(1, new(Run, "S2", "verify", LedgerKinds.Verify, TaskId: "T-001", TeamId: "team-T-001", Outcome: "failed",
            Payload: JsonSerializer.Serialize(new { attempt = 3, outcomes = new[] { new { Name = "acceptance", ExitCode = 1, DurationMs = 5, Tail = tail } } })));
        var e = RunExplainer.Explain([Started(0), verify, Ended(2, "failed", "T-001 ran out of verify attempts")]);
        Assert.Contains("check acceptance failed (exit 1)", e.Evidence);
        Assert.Contains("  line 12", e.Evidence);
        Assert.DoesNotContain("  line 1", e.Evidence);
    }
}
