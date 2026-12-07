using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

public class WorkRegistryReaderTests
{
    private static string Registry(Dictionary<string, string> files)
    {
        var root = Path.Combine(Path.GetTempPath(), "s2-work-" + Guid.NewGuid().ToString("N"));
        foreach (var (rel, text) in files)
        {
            var path = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        return root;
    }

    private const string Requirement = "id: REQ-1\nelements:\n  - Fares/Form\n";
    private const string Work = """
        id: W-1
        requirement: REQ-1
        elements: [Fares/Form]
        writes: [src/Form/**]
        depends_on: []
        done_when:
          - gate: dotnet test
        """;

    [Fact]
    public async Task A_valid_work_file_becomes_a_work_item()
    {
        var root = Registry(new() { ["requirements/REQ-1.yaml"] = Requirement, ["work/W-1.yaml"] = Work });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        Assert.Empty(reg.Problems);
        Assert.Equal("W-1", Assert.Single(reg.Items).Id.Value);
    }

    [Fact]
    public async Task A_jira_key_is_read_and_a_second_item_with_the_same_key_is_left_out()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work.Replace("id: W-1", "id: W-1\njira: ABC-123"),
            ["work/W-2.yaml"] = Work.Replace("id: W-1", "id: W-2\njira: ABC-123").Replace("src/Form/**", "src/Other/**"),
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        var item = Assert.Single(reg.Items);
        Assert.Equal("ABC-123", item.Jira.Value);
        Assert.Equal(["W-2: jira ABC-123 is already on W-1; one ticket per work item."], reg.Problems);
    }

    [Fact]
    public async Task Problems_are_plain_sentences_and_the_item_is_left_out()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work.Replace("REQ-1", "REQ-9"),
            ["work/W-2.yaml"] = Work.Replace("W-1", "W-2").Replace("depends_on: []", "depends_on: [W-7]").Replace("Fares/Form]", "Fares/Other]"),
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        Assert.Empty(reg.Items);
        Assert.Contains("W-1: requirement REQ-9 does not exist in requirements/.", reg.Problems);
        Assert.Contains("W-2: depends_on W-7 is not a work item.", reg.Problems);
        Assert.Contains(reg.Problems, p => p.StartsWith("W-2: Fares/Other is not an element of requirement REQ-1."));
    }

    [Fact]
    public async Task The_digest_reads_the_ledger_and_lists_a_failed_gate()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work,
            ["ledger/designc.jsonl"] = """{"kind":"item_pulled","item":"W-1","ts":1,"by":"mike"}""" + "\n",
            ["ledger/checks.jsonl"] =
                """{"kind":"item_gate","item":"W-1","gate":"dotnet test","outcome":"fail","source":"local","commit":"abcdef123","dirty":false,"ts":2,"by":"mike"}""" + "\n",
        });

        var (digest, problems) = await WorkDigestReport.BuildAsync(root, null, "main", 0, 3, CancellationToken.None);

        Assert.Empty(problems);
        Assert.Contains("W-1: gate \"dotnet test\" failed at abcdef1", WorkDigestReport.Render(digest, problems));
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Trim();
    }

    [Fact]
    public async Task Only_a_hex_commit_from_the_ledger_reaches_git_and_a_ref_name_is_not_judged()
    {
        var repo = Path.Combine(Path.GetTempPath(), "s2-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "a"), "1");
        Git(repo, "add", "."); Git(repo, "commit", "-q", "-m", "one");
        Git(repo, "checkout", "-q", "-b", "side");
        File.WriteAllText(Path.Combine(repo, "a"), "2");
        Git(repo, "commit", "-q", "-am", "two");
        var side = Git(repo, "rev-parse", "HEAD");

        async Task<string> Digest(string commit) => WorkDigestReport.Render((await WorkDigestReport.BuildAsync(Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work,
            ["ledger/designc.jsonl"] = """{"kind":"item_pulled","item":"W-1","ts":1,"by":"mike"}""" + "\n"
                + $$"""{"kind":"item_done","item":"W-1","commit":"{{commit}}","evidence":["gate"],"ts":2,"by":"mike"}""" + "\n",
        }), repo, "main", 0, 3, CancellationToken.None)).Digest, []);

        Assert.Contains("Claimed merged, not on main", await Digest(side));      // a full hash is checked
        Assert.Contains("Claimed merged, not on main", await Digest(side[..8])); // so is an abbreviation
        Assert.DoesNotContain("not on main", await Digest("side"));              // a branch name is not a hash: not judged
        Assert.DoesNotContain("not on main", await Digest("--upload-pack=x"));   // and an option never reaches git
    }

    [Fact]
    public async Task An_exceeded_budget_row_is_listed_as_waiting()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work,
            ["ledger/designc.jsonl"] = """{"kind":"item_pulled","item":"W-1","ts":1,"by":"mike"}""" + "\n",
            ["ledger/pipeline.jsonl"] =
                """{"kind":"item_budget","item":"W-1","status":"exceeded","limit_tokens":200000,"spent_tokens":260000,"ts":2,"by":"factory-s2"}""" + "\n",
        });

        var (digest, problems) = await WorkDigestReport.BuildAsync(root, null, "main", 0, 3, CancellationToken.None);

        Assert.Empty(problems);
        Assert.Contains("W-1 budget exceeded (260000 of 200000 tokens)", WorkDigestReport.Render(digest, problems));
    }

    [Fact]
    public async Task A_parity_result_row_with_designcs_additive_visual_field_is_still_read_by_its_tier_one_outcome()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work,
            ["ledger/pipeline.jsonl"] =
                """{"kind":"parity_result","scenario":"booking-list","commit":"abc1234","outcome":"pass","failures":[],"visual":{"ratio":0.5,"threshold":0.001,"outcome":"fail"},"ts":2,"by":"designc"}""" + "\n",
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        var row = Assert.IsType<Factory.Core.LedgerFact.ParityResult>(Assert.Single(reg.Facts).Fact);
        Assert.Equal(("booking-list", "abc1234", Factory.Core.ParityOutcome.ParityPass), (row.scenario, row.commit, row.outcome));
    }

    [Fact]
    public async Task Parity_scenario_ids_and_parity_result_rows_are_read()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work.Replace("- gate: dotnet test", "- gate: dotnet test\n  - parity: all"),
            ["parity/scenarios/booking-list.yaml"] = "id: booking-list\nsteps:\n  - goto: {path: /bookings}\n",
            ["parity/scenarios/broken.yaml"] = "steps: []\n",
            ["ledger/pipeline.jsonl"] =
                """{"kind":"parity_result","scenario":"booking-list","commit":"abc1234","outcome":"could_not_run","failures":[],"ts":2,"by":"factory-s2"}""" + "\n"
                + """{"kind":"parity_result","scenario":"booking-list","commit":"abc1234","outcome":"maybe","ts":3,"by":"factory-s2"}""" + "\n",
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        Assert.Equal(["booking-list"], reg.ParityScenarios);
        Assert.Contains("parity/scenarios/broken.yaml: has no id; parity: all leaves it out.", reg.Problems);
        Assert.Contains(Factory.Core.Check.NewParity("all"), Assert.Single(reg.Items).DoneWhen.ToList);
        var row = Assert.IsType<Factory.Core.LedgerFact.ParityResult>(Assert.Single(reg.Facts).Fact); // an unknown outcome is not a fact
        Assert.Equal(("booking-list", "abc1234", Factory.Core.ParityOutcome.ParityCouldNotRun), (row.scenario, row.commit, row.outcome));
    }

    private const string FeatureYaml = """
        id: a
        title: Submit
        entry_points:
          - id: menu
          - id: deep-link
        journeys:
          - id: submit-it
            steps:
              - entry
              - click: Save
              - see: Saved
            proves:
              effect:
                api: {method: POST, path: /api/save}
                expect:
                  status: 201
                  shape: {id: string}
        """;

    private static string FeatureWork(string v) => Work.Replace("- gate: dotnet test", $"- gate: dotnet test\n  - feature: {v}");

    [Fact]
    public async Task Only_the_bare_entry_string_is_the_marker()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = FeatureWork("c"),
            ["features/c.yaml"] = "id: c\njourneys:\n  - id: j\n    steps:\n      - entry: x\n      - click: Save\n",
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        var j = Assert.Single(Assert.Single(reg.Features).Journeys);
        Assert.False(j.HasEntryMarker);
        Assert.Equal(2, j.StepCount);
    }

    [Fact]
    public async Task Feature_files_are_read_for_what_the_runner_needs()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = FeatureWork("a"),
            ["features/a.yaml"] = FeatureYaml,
            ["features/b.yml"] = "id: b\njourneys:\n  - id: j\n    steps: [entry]\n",
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        Assert.Empty(reg.Problems);
        Assert.Equal(["a", "b"], reg.Features.Select(f => f.Id));
        var a = reg.Features[0];
        Assert.Equal(["menu", "deep-link"], a.EntryPoints);
        var j = Assert.Single(a.Journeys);
        Assert.Equal("submit-it", j.Id);
        Assert.Equal(3, j.StepCount);
        Assert.True(j.HasEntryMarker);
        Assert.Equal(("POST", "/api/save", 201), (j.Effect!.Method, j.Effect.Path, j.Effect.Status));
        Assert.Equal("""{"id":"string"}""", j.Effect.Shape!.Value.GetRawText());
        var b = reg.Features[1];
        Assert.Empty(b.EntryPoints);
        Assert.Null(Assert.Single(b.Journeys).Effect);
        Assert.Equal(1, b.Journeys[0].StepCount);
        Assert.Single(reg.Items);
    }

    [Fact]
    public async Task A_broken_feature_file_and_a_mismatched_id_are_problems_not_crashes()
    {
        var root = Registry(new()
        {
            ["features/broken.yaml"] = "id: [unclosed\n",
            ["features/list.yaml"] = "- not\n- a mapping\n",
            ["features/other.yaml"] = "id: different\njourneys: []\n",
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        Assert.Contains(reg.Problems, p => p.StartsWith("features/broken.yaml: not readable (") && p.EndsWith("); done_when: feature and the runner leave it out."));
        Assert.Contains(reg.Problems, p => p.StartsWith("features/list.yaml: not readable ("));
        Assert.Contains("features/other.yaml: id different is not the file name; done_when and the runner use the file name.", reg.Problems);
        Assert.Equal(["other"], reg.Features.Select(f => f.Id));
    }

    [Fact]
    public async Task A_feature_done_when_must_name_a_file_in_features()
    {
        var req = new Dictionary<string, string> { ["requirements/REQ-1.yaml"] = Requirement, ["features/a.yaml"] = FeatureYaml };

        var ok = await WorkRegistryReader.ReadAsync(Registry(new(req) { ["work/W-1.yaml"] = FeatureWork("a") }), CancellationToken.None);
        Assert.Contains(Factory.Core.Check.NewFeature("a"), Assert.Single(ok.Items).DoneWhen.ToList);

        var missing = await WorkRegistryReader.ReadAsync(Registry(new(req) { ["work/W-1.yaml"] = FeatureWork("missing") }), CancellationToken.None);
        Assert.Empty(missing.Items);
        Assert.Equal(["W-1: done_when entry 2 names feature missing, which is not in features/."], missing.Problems);

        var none = await WorkRegistryReader.ReadAsync(
            Registry(new() { ["requirements/REQ-1.yaml"] = Requirement, ["work/W-1.yaml"] = FeatureWork("a") }), CancellationToken.None);
        Assert.Empty(none.Items);
        Assert.Equal(["W-1: done_when entry 2 names feature a, which is not in features/."], none.Problems);
    }

    [Fact]
    public async Task Feature_result_rows_are_facts_unless_the_commit_or_outcome_is_unusable()
    {
        var root = Registry(new()
        {
            ["ledger/pipeline.jsonl"] =
                """{"kind":"feature_result","feature":"a","commit":"abc1234","outcome":"could_not_run","journeys":[],"ts":2,"by":"factory"}""" + "\n"
                + """{"kind":"feature_result","feature":"a","commit":"abc1234","outcome":"maybe","journeys":[],"ts":3,"by":"factory"}""" + "\n"
                + """{"kind":"feature_result","feature":"a","commit":null,"outcome":"pass","journeys":[],"ts":4,"by":"factory"}""" + "\n",
        });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        var row = Assert.IsType<Factory.Core.LedgerFact.FeatureResult>(Assert.Single(reg.Facts).Fact);
        Assert.Equal(("a", "abc1234", Factory.Core.ParityOutcome.ParityCouldNotRun), (row.feature, row.commit, row.outcome));
    }

    [Fact]
    public async Task Recheck_and_escape_rows_reach_the_metrics()
    {
        var root = Registry(new()
        {
            ["requirements/REQ-1.yaml"] = Requirement,
            ["work/W-1.yaml"] = Work,
            ["ledger/designc.jsonl"] =
                """{"kind":"item_recheck","item":"W-1","handover":"h","stale":true,"reasons":["moved"],"ts":1,"by":"mike"}""" + "\n" +
                """{"kind":"escape","id":"BUG-1","description":"x","origin":"spec_gap","ts":2,"by":"s2"}""" + "\n" +
                """{"kind":"item_conflict_deferred","item":"W-1","ts":3,"by":"s2"}""" + "\n",
        });

        var m = await WorkDigestReport.MetricsAsync(root, null, "main", CancellationToken.None);

        Assert.Equal(1, m.ConflictDeferrals);
        Assert.Equal(1.0, m.RecheckRate.Value);
        Assert.Equal([("spec_gap", 1)], m.EscapesByOrigin.Select(e => (e.Item1, e.Item2)));
    }

    [Fact]
    public async Task A_frozen_item_is_pulled_until_a_stale_recheck_defers_it()
    {
        var frozen = """{"kind":"handover","handover":"h1","revision":"r1","item":"W-1","ts":1,"by":"mike"}""" + "\n";
        var stale = """{"kind":"item_recheck","item":"W-1","handover":"h1","stale":true,"reasons":["Fares moved"],"ts":2,"by":"mike"}""" + "\n";

        var ready = await WorkDigestReport.PullPlanAsync(
            Registry(new() { ["requirements/REQ-1.yaml"] = Requirement, ["work/W-1.yaml"] = Work, ["ledger/designc.jsonl"] = frozen }),
            null, "main", 3, CancellationToken.None);
        Assert.Equal(["W-1"], ready.Pull.Select(i => i.Id.Value));

        var deferred = await WorkDigestReport.PullPlanAsync(
            Registry(new() { ["requirements/REQ-1.yaml"] = Requirement, ["work/W-1.yaml"] = Work, ["ledger/designc.jsonl"] = frozen + stale }),
            null, "main", 3, CancellationToken.None);
        Assert.Empty(deferred.Pull);
        Assert.Contains("needs a re-check: Fares moved", WorkDigestReport.RenderPullPlan(deferred));
    }

    [Fact]
    public async Task An_unparseable_requirement_file_is_named_in_the_problems()
    {
        var root = Registry(new() { ["requirements/REQ-1.yaml"] = "id: [unclosed\n", ["work/W-1.yaml"] = Work });

        var reg = await WorkRegistryReader.ReadAsync(root, CancellationToken.None);

        Assert.Contains(reg.Problems, p => p.StartsWith("requirements/REQ-1.yaml: not readable"));
    }
}
