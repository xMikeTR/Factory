using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Verify;
using Factory.Integration.Tests.Support;
using Microsoft.FSharp.Collections;
using Xunit;

namespace Factory.Integration.Tests.Verify;

public class AcceptanceVerifyTests
{
    private const string Spec = "tests/acceptance/booking-form/AC-0107.spec.ts";

    private const string Report = """
        { "suites": [
            { "title": "AC-0107.spec.ts", "file": "booking-form/AC-0107.spec.ts", "suites": [
                { "title": "AC-0107 Booking Form", "file": "booking-form/AC-0107.spec.ts", "specs": [
                    { "title": "ready", "ok": true, "file": "booking-form/AC-0107.spec.ts", "tests": [] },
                    { "title": "error", "ok": false, "file": "booking-form/AC-0107.spec.ts", "tests": [
                        { "results": [ { "attachments": [ { "name": "trace", "path": "test-results/trace.zip" } ] } ] } ] } ] } ] },
            { "title": "other", "file": "booking-api/AC-0200.spec.ts", "specs": [
                { "title": "ok", "ok": true, "file": "booking-api/AC-0200.spec.ts", "tests": [] } ] } ] }
        """;

    [Fact]
    public void A_failing_spec_is_reported_once_at_its_frozen_path_with_its_trace()
    {
        var failures = PlaywrightReport.Failures(Report, [Spec, "tests/acceptance/booking-api/AC-0200.spec.ts"]);

        var f = Assert.Single(failures);
        Assert.Equal(Spec, f.File);
        Assert.Equal("test-results/trace.zip", f.Trace);
    }

    [Fact]
    public void A_report_with_only_passing_specs_has_no_failures()
    {
        Assert.Empty(PlaywrightReport.Failures("""{"suites":[{"file":"a.spec.ts","specs":[{"ok":true,"file":"a.spec.ts","tests":[]}]}]}""", []));
    }

    [Fact]
    public void Acceptance_files_are_hashed_like_designc_hashed_them()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-ac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "tests", "acceptance", "booking-form"));
        File.WriteAllText(Path.Combine(dir, Spec), "// GENERATED\n");

        var hashes = AcceptanceFiles.Hashes(dir);

        Assert.Equal([(Spec, DesigncHandoverReader.Hash16("// GENERATED\n"))], hashes);
        Assert.Empty(AcceptanceFiles.Hashes(Path.Combine(dir, "nowhere")));
    }

    [Fact]
    public void A_failing_acceptance_row_is_projected_on_the_work_item_and_validates_against_designc()
    {
        var handover = new HandoverRef("20261013-aa", [], "W-1");
        var run = new List<LedgerEvent>
        {
            new("run-1", "S2", "integration_verify", LedgerKinds.UiAcceptanceFailed, TaskId: "T-001", Element: "Fares/Booking Form",
                Outcome: "failed", Payload: """{"ac":"AC-0107","spec":"tests/acceptance/booking-form/AC-0107.spec.ts","commit":"abcdef1234"}""") { TraceId = null },
            new("run-1", "S2", "integration_verify", LedgerKinds.UiAcceptanceFailed, TaskId: "T-003", Element: "Fares/Booking Form",
                Outcome: "failed", Payload: """{"ac":"AC-0107","spec":"tests/acceptance/booking-form/AC-0107.spec.ts","commit":"abcdef1234"}""") { TraceId = null },
        };

        // stage_verdict rows are covered by StageVerdictTests; this one is about the ui_acceptance_failed row
        var rows = RegistryLedgerProjector.Project(run, handover, new Factory.Core.Limits(8, 3)).Where(r => !r.Line.Contains("stage_verdict")).ToList();

        var row = Assert.Single(rows);
        Assert.Equal("pipeline.jsonl", row.Stream);
        Assert.Empty(DesigncSchema.Validate(row.Line));
        Assert.Contains("\"task\":\"W-1\"", row.Line);
        Assert.DoesNotContain(RegistryLedgerProjector.Project(run, new HandoverRef("20261013-aa", []), new Factory.Core.Limits(8, 3)), r => !r.Line.Contains("stage_verdict"));
    }

    [Fact]
    public void A_skipped_test_is_counted_as_skipped_never_as_passed()
    {
        const string json = """
            { "suites": [ { "file": "a/AC-1.spec.ts", "specs": [
                { "ok": true, "file": "a/AC-1.spec.ts", "tests": [ { "status": "skipped" }, { "status": "skipped" } ] } ] },
              { "file": "b/AC-2.spec.ts", "specs": [
                { "ok": true, "file": "b/AC-2.spec.ts", "tests": [ { "status": "expected" }, { "status": "skipped" }, { "status": "unexpected" } ] } ] } ] }
            """;

        var counts = PlaywrightReport.Counts(json, ["tests/acceptance/a/AC-1.spec.ts", "tests/acceptance/b/AC-2.spec.ts"]);

        Assert.Equal(new Factory.Core.TestCounts(0, 0, 2), counts[0].Counts);
        Assert.True(Factory.Core.Core.ProvedNothing(counts[0].Counts));
        Assert.Equal(new Factory.Core.TestCounts(1, 1, 1), counts[1].Counts);
        Assert.False(Factory.Core.Core.ProvedNothing(counts[1].Counts));
    }

    [Fact]
    public void A_skipped_junit_testcase_is_not_a_passed_test()
    {
        var results = Factory.S2.Verify.JUnit.Parse("<testsuite><testcase classname='A' name='x'/><testcase classname='A' name='y'><skipped/></testcase></testsuite>");

        Assert.Equal(["A.x"], results.Select(r => r.Name));
    }

    [Fact]
    public void A_test_with_no_status_or_an_unknown_one_is_never_counted_as_passed()
    {
        const string json = """
            { "suites": [ { "file": "a/AC-1.spec.ts", "specs": [
                { "ok": true, "file": "a/AC-1.spec.ts", "tests": [ { "results": [] }, { "status": "interrupted" }, { "status": 7 } ] } ] } ] }
            """;

        var counts = PlaywrightReport.Counts(json, ["tests/acceptance/a/AC-1.spec.ts"]);

        Assert.Equal(new Factory.Core.TestCounts(0, 0, 3), Assert.Single(counts).Counts);
    }
}
