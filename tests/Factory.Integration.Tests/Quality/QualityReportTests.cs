using Factory.S2.Quality;
using Xunit;

namespace Factory.Integration.Tests.Quality;

public class QualityReportTests
{
    private static QualityRow Row(string stage, string task, string outcome, string payload) => new(stage, task, outcome, payload);

    [Fact]
    public void The_last_row_per_task_and_stage_decides_so_a_later_clean_attempt_clears_the_finding()
    {
        var section = QualityReport.Section(
        [
            Row("quality", "T-001", "reported", """{"attempt":1,"violations":["- a.cs:3 F: cyclomatic 14"]}"""),
            Row("quality", "T-001", "clean", """{"attempt":2}"""),
            Row("quality", "T-002", "reported", """{"attempt":1,"violations":["- b.cs:9 G: crap 40"]}"""),
            Row("mutation", "T-002", "reported", """{"attempt":1,"survivors":["- b.cs:9 Block (file scored 50%, needs 80%)"]}"""),
        ])!;

        Assert.DoesNotContain("a.cs", section);
        Assert.Contains("T-002", section);
        Assert.Contains("b.cs:9 G: crap 40", section);
        Assert.Contains("b.cs:9 Block", section);
        Assert.Contains("report mode", section);
    }

    [Fact]
    public void Nothing_reported_is_no_section()
    {
        Assert.Null(QualityReport.Section([Row("quality", "T-001", "clean", "{}")]));
    }

    [Fact]
    public void Depth_findings_show_like_the_others_and_existing_debt_is_listed_apart()
    {
        var section = QualityReport.Section(
        [
            Row("depth", "T-001", "reported", """{"attempt":1,"violations":["- src/A.cs: 2 pass-through function(s)"],"debt":["- src/Old.cs: shallow: 3.0 body lines per public member"]}"""),
        ])!;

        Assert.Contains("T-001 (depth) src/A.cs: 2 pass-through", section);
        Assert.Contains("Depth debt", section);
        Assert.Contains("src/Old.cs", section);
        Assert.Null(QualityReport.Section([Row("depth", "T-001", "clean", """{"attempt":1,"violations":[],"debt":["- src/Old.cs: x"]}""")]));
    }
}
