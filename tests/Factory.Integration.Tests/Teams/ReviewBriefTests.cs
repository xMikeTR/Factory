using FactoryCore = global::Factory.Core.Core;
using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Teams;

public class ReviewBriefTests
{
    private static PlannedTask BackendOnly(bool withTestWrites)
    {
        var t = Plans.Task("T-001", Plans.Auto("totals-add-up", "dotnet test"), Plans.Manual("rounding"));
        return withTestWrites ? t : new PlannedTask(t.Id, t.Title, t.Instructions, t.Elements, t.Writes,
            Microsoft.FSharp.Collections.FSharpList<PathPattern>.Empty, t.DependsOn, t.Covers, t.Verify, t.Unit);
    }

    private static async Task<Handover> PlainAsync() =>
        await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config([]), CancellationToken.None);

    private static async Task<Handover> UiAsync()
    {
        var h = UiHandoverDir.Create();
        var json = await HandoverInput.ResolveAsync(h.Dir, Directory.CreateTempSubdirectory("review-brief-state").FullName, default);
        return FactoryCore.ParseHandover(await File.ReadAllTextAsync(json));
    }

    [Fact]
    public async Task A_task_that_writes_a_page_is_told_its_generated_page_test_judges_it()
    {
        var handover = await UiAsync();
        var writer = new PlannedTask(TaskId.NewTaskId("T-ui"), "title", "instructions", FactoryCore.ToList<ElementId>([]), FactoryCore.ToList([Plans.Pattern("src/BordereauxList.tsx")]),
            FactoryCore.ToList<PathPattern>([]), FactoryCore.ToList<TaskId>([]), FactoryCore.ToList<DecisionId>([]), FactoryCore.ToList<VerifyEntry>([]), Microsoft.FSharp.Core.FSharpOption<string>.None);
        var text = ReviewBrief.Text(handover, writer, "BRIEF");
        Assert.Contains("generated page test for screen `" + handover.Ui.Single().Screen + "`", text);
    }

    [Fact]
    public async Task A_task_with_testWrites_gets_the_brief_unchanged()
    {
        var plain = await PlainAsync();
        Assert.Equal("BRIEF", ReviewBrief.Text(plain, BackendOnly(true), "BRIEF"));
    }

    [Fact]
    public async Task A_task_without_testWrites_is_told_tests_are_frozen_and_which_checks_judge_it()
    {
        var plain = await PlainAsync();
        var text = ReviewBrief.Text(plain, BackendOnly(false), "BRIEF");
        Assert.StartsWith("BRIEF", text);
        Assert.Contains("cannot add or edit tests", text);
        Assert.Contains("- totals-add-up", text);
        Assert.Contains("- rounding (manual)", text);
        Assert.Contains("real behaviour bugs", text);
        Assert.DoesNotContain("generated page test", text);
    }

    [Fact]
    public async Task An_unmapped_element_of_a_frozen_task_is_not_called_covered_only_by_its_own_tests()
    {
        var plain = await PlainAsync();
        var handover = plain.WithTests(TestMaps.Map([], ("Fares Platform/Bookings DB", "no existing test references its code")));
        var brief = Briefs.Task(handover, BackendOnly(false), [], null, null, null).Text;
        Assert.Contains("No mapped existing test covers Fares Platform/Bookings DB. This task may not write tests", brief);
        Assert.DoesNotContain("only cover", brief);
    }
}
