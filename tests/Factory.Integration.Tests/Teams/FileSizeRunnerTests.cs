using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Teams;

/// A real task, blocked by the file-size ratchet and then passing once the agent splits the file.
public class FileSizeRunnerTests
{
    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";
    private const string Sibling = "src/Fares.Data/BookingStatusNames.cs";

    private static string Body(int lines) => string.Concat(Enumerable.Range(1, lines).Select(i => $"// part {i}\n")) + "public enum BookingStatus { Draft }\n";

    [Fact]
    public async Task A_task_that_writes_a_file_over_the_limit_is_blocked_and_passes_once_it_splits_it()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = Body(7) }), Call("declare_done", new { summary = "one big file" }), Say("done"),
            Call("write_file", new { path = NewFile, content = Body(2) }), Call("write_file", new { path = Sibling, content = "// the names\n// moved here\n" }),
            Call("declare_done", new { summary = "split it" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3),
            shapeSettings: s => s with { Verify = s.Verify with { FileSize = new FileSizePolicy(QualityMode.Block, 5) } });

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId)
            .RunAsync(TeamHarness.TeamOf(Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"))), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Equal(0, model.Remaining);
        var blocked = Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "file_size" && e.Outcome == "blocked");
        Assert.Contains(NewFile, blocked.Payload);
        Assert.Contains("NewOver", blocked.Payload);
    }

    [Fact]
    public async Task In_report_mode_the_same_file_is_reported_and_the_task_passes()
    {
        var model = new ScriptedChatClient(
            Say("Approach: add BookingStatus.cs"),
            Call("declare_done", new { summary = "tests" }), Say("done"),
            Call("write_file", new { path = NewFile, content = Body(7) }), Call("declare_done", new { summary = "one big file" }), Say("done"));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3),
            shapeSettings: s => s with { Verify = s.Verify with { FileSize = new FileSizePolicy(QualityMode.Report, 5) } });

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId)
            .RunAsync(TeamHarness.TeamOf(Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"))), NoAnswers, default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Contains(h.Rows(LedgerKinds.Verify), e => e.Stage == "file_size" && e.Outcome == "reported");
    }
}
