using Factory.Core;
using Factory.Harness.Policy;
using Xunit;

namespace Factory.Integration.Tests.Policy;

public class QualityPolicyFileTests
{
    private static string RepoWith(string? yaml)
    {
        var repo = Path.Combine(Path.GetTempPath(), "s2-qpolicy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, ".factory"));
        if (yaml is not null) File.WriteAllText(Path.Combine(repo, ".factory", "policy.yaml"), yaml);
        return repo;
    }

    [Fact]
    public void No_quality_section_reports_with_the_default_thresholds_and_blocks_nothing()
    {
        var p = QualityPolicyFile.Load(RepoWith(null));

        Assert.Equal(QualityMode.Report, p.Mode);
        Assert.Equal(15, p.Thresholds.MaxCyclomatic);
    }

    [Fact]
    public void The_file_sets_the_mode_and_the_thresholds()
    {
        var p = QualityPolicyFile.Load(RepoWith("quality:\n  mode: block\n  maxCyclomatic: 8\n  maxCrap: 20\n  maxLines: 40\n"));

        Assert.Equal(QualityMode.Block, p.Mode);
        Assert.Equal((8, 20.0, 40), (p.Thresholds.MaxCyclomatic, p.Thresholds.MaxCrap, p.Thresholds.MaxLines));
    }

    [Fact]
    public void Coverage_is_off_unless_the_file_turns_it_on()
    {
        Assert.False(QualityPolicyFile.Load(RepoWith(null)).Coverage);
        Assert.True(QualityPolicyFile.Load(RepoWith("quality:\n  coverage: true\n")).Coverage);
    }

    [Fact]
    public void Forbidden_dependencies_are_read_from_the_quality_section_and_a_bad_glob_is_rejected()
    {
        Assert.Empty(QualityPolicyFile.Load(RepoWith(null)).Forbid);

        var f = Assert.Single(QualityPolicyFile.Load(RepoWith(
            "quality:\n  forbid:\n    - from: src/Domain/**\n      to: src/Infra/**\n      why: domain is pure\n")).Forbid);
        Assert.Equal(("src/Domain/**", "src/Infra/**", "domain is pure"), (f.From.Value, f.To.Value, f.Why));

        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  forbid:\n    - from: src/Domain/**\n")));
    }

    [Fact]
    public void Mutation_is_off_unless_the_file_turns_it_on_and_wants_eighty_percent()
    {
        Assert.Equal(QualityMode.Off, QualityPolicyFile.Load(RepoWith(null)).Mutation!.Mode);

        var m = QualityPolicyFile.Load(RepoWith("quality:\n  mutation: block\n")).Mutation!;
        Assert.Equal((QualityMode.Block, 0.8), (m.Mode, m.Thresholds.MinScore));
        Assert.Equal(0.6, QualityPolicyFile.Load(RepoWith("quality:\n  mutation: report\n  mutationMinScore: 0.6\n")).Mutation!.Thresholds.MinScore);
    }

    [Fact]
    public void An_unknown_mutation_mode_or_a_score_outside_zero_to_one_is_rejected()
    {
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  mutation: yolo\n")));
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  mutationMinScore: 1.5\n")));
    }

    [Fact]
    public void An_unknown_mode_or_a_non_positive_limit_is_rejected()
    {
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  mode: yolo\n")));
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  maxCyclomatic: 0\n")));
    }

    [Fact]
    public void Merge_and_quality_share_the_file_without_disturbing_each_other()
    {
        var repo = RepoWith("merge:\n  enforcement: auto\nquality:\n  mode: off\n");

        Assert.Equal(QualityMode.Off, QualityPolicyFile.Load(repo).Mode);
        Assert.True(MergePolicyFile.Load(repo, new Dictionary<string, string>()).Enforcement.IsAuto);
    }

    [Fact]
    public void Commands_marked_flaky_are_read_and_default_to_none()
    {
        Assert.Empty(QualityPolicyFile.Load(RepoWith("quality:\n  mode: report\n")).Flaky);
        Assert.Equal(["dotnet test --filter Slow"], QualityPolicyFile.Load(RepoWith("quality:\n  flaky:\n    - dotnet test --filter Slow\n")).Flaky);
    }

    [Fact]
    public void Forbidden_namespaces_use_dotted_globs_and_are_kept_apart_from_project_rules()
    {
        var policy = QualityPolicyFile.Load(RepoWith(
            "quality:\n  forbidNamespaces:\n    - from: Fares.Domain.**\n      to: Fares.Infra.**\n      why: domain is pure\n"));

        var rule = Assert.Single(policy.ForbidNamespaces);
        Assert.Equal(("Fares/Domain/**", "Fares/Infra/**", "domain is pure"), (rule.From.Value, rule.To.Value, rule.Why));
        Assert.Empty(policy.Forbid);
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  forbidNamespaces:\n    - from: Fares.Domain.**\n")));
    }

    [Fact]
    public void The_ui_guard_is_off_unless_the_file_lists_a_ui_section_and_empty_globs_mean_the_defaults()
    {
        Assert.Null(QualityPolicyFile.Load(RepoWith("quality:\n  mode: report\n")).Ui);

        var defaults = QualityPolicyFile.Load(RepoWith("quality:\n  ui: {}\n")).Ui!;
        Assert.Empty(defaults.Globs);
        Assert.Empty(defaults.TestGlobs);

        var set = QualityPolicyFile.Load(RepoWith("quality:\n  ui:\n    globs: [\"web/src/**/*.tsx\"]\n    testGlobs: [\"web/e2e/**/*.ts\"]\n")).Ui!;
        Assert.Equal(["web/src/**/*.tsx"], set.Globs.Select(g => g.Value));
        Assert.Equal(["web/e2e/**/*.ts"], set.TestGlobs.Select(g => g.Value));
    }

    [Fact]
    public void A_bad_ui_glob_is_rejected()
    {
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  ui:\n    globs: [\"../x\"]\n")));
    }

    [Fact]
    public void A_policy_file_that_is_not_yaml_is_a_rejected_policy_naming_the_file()
    {
        var e = Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality: [unclosed\n  mode: block\n")));

        Assert.Contains("policy.yaml is invalid", e.Message.Split('\n')[0]);
    }

    [Fact]
    public void An_absent_allowList_inherits_the_global_mode()
    {
        Assert.Null(QualityPolicyFile.Load(RepoWith(null)).AllowList);
        var p = QualityPolicyFile.Load(RepoWith("quality:\n  mode: block\n"));
        Assert.Null(p.AllowList);
    }

    [Fact]
    public void An_allowList_word_applies_to_every_repo()
    {
        var a = QualityPolicyFile.Load(RepoWith("quality:\n  mode: block\n  allowList: report\n")).AllowList!;
        Assert.Equal(QualityMode.Report, a.ModeFor(null));
        Assert.Equal(QualityMode.Report, a.ModeFor("Api"));
    }

    [Fact]
    public void An_allowList_map_decides_per_repo_and_the_others_inherit_the_global_mode()
    {
        var a = QualityPolicyFile.Load(RepoWith("quality:\n  mode: report\n  allowList:\n    Api: block\n    \".\": block\n")).AllowList!;
        Assert.Equal(QualityMode.Block, a.ModeFor("Api"));
        Assert.Equal(QualityMode.Block, a.ModeFor(null));
        Assert.Equal(QualityMode.Report, a.ModeFor("Ui"));
        var b = QualityPolicyFile.Load(RepoWith("quality:\n  mode: block\n  allowList:\n    Ui: report\n")).AllowList!;
        Assert.Equal(QualityMode.Block, b.ModeFor("Api"));
        Assert.Equal(QualityMode.Report, b.ModeFor("Ui"));
    }

    [Fact]
    public void A_bad_allowList_word_and_a_blank_repo_name_are_rejected()
    {
        var word = Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  allowList:\n    Api: x\n")));
        Assert.Contains("quality.allowList.Api: 'x' is not report|block", word.Errors);
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  allowList: off\n")));
        var blank = Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  allowList:\n    \"\": block\n")));
        Assert.Contains(blank.Errors, e => e.Contains("blank"));
    }

    [Fact]
    public void AllowList_repos_must_be_repos_of_the_run()
    {
        var p = QualityPolicyFile.Load(RepoWith("quality:\n  allowList:\n    Api: block\n    Nope: report\n"));
        var split = QualityPolicyFile.UnknownAllowListRepos(p, ["Api", "Ui"]);
        Assert.Contains("Nope", Assert.Single(split));
        Assert.Equal(2, QualityPolicyFile.UnknownAllowListRepos(p, []).Count);
        var single = QualityPolicyFile.Load(RepoWith("quality:\n  allowList:\n    \".\": block\n"));
        Assert.Empty(QualityPolicyFile.UnknownAllowListRepos(single, []));
        Assert.Single(QualityPolicyFile.UnknownAllowListRepos(single, ["Api"]));
        Assert.Empty(QualityPolicyFile.UnknownAllowListRepos(null, ["Api"]));
    }

    [Fact]
    public void Depth_reports_by_default_and_the_file_sets_the_mode_and_thresholds()
    {
        var d = QualityPolicyFile.Load(RepoWith(null));
        Assert.Equal(QualityMode.Report, d.DepthMode);
        Assert.Equal((8.0, 5), (d.DepthLimits.Ratio, d.DepthLimits.MinSurface));

        var p = QualityPolicyFile.Load(RepoWith("quality:\n  depth: off\n  depthRatio: 12\n  depthMinSurface: 3\n"));
        Assert.Equal(QualityMode.Off, p.DepthMode);
        Assert.Equal((12.0, 3), (p.DepthLimits.Ratio, p.DepthLimits.MinSurface));
    }

    [Fact]
    public void Depth_cannot_block_and_bad_thresholds_are_rejected()
    {
        var e = Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  depth: block\n")));
        Assert.Contains(e.Errors, x => x.Contains("depth is report-only"));
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  depth: loud\n")));
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  depthRatio: 0\n")));
        Assert.Throws<FactoryRejectedException>(() => QualityPolicyFile.Load(RepoWith("quality:\n  depthMinSurface: -1\n")));
    }
}
