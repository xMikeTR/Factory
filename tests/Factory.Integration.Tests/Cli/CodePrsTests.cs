using Factory.Core;
using Factory.Harness;
using Factory.S2;
using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Cli;

public class CodePrsTests
{
    [Fact]
    public void Unset_empty_or_host_is_host_local_is_local_anything_else_is_refused()
    {
        Assert.False(CodePrs.IsLocal(null));
        Assert.False(CodePrs.IsLocal(""));
        Assert.False(CodePrs.IsLocal("host"));
        Assert.True(CodePrs.IsLocal("local"));
        Assert.Contains("host|local", Assert.Throws<ArgumentException>(() => CodePrs.IsLocal("both")).Message);
        Assert.Equal("host", Defaults.Of("FACTORY_CODE_PRS", new Dictionary<string, string>()));
        Assert.Contains("FACTORY_CODE_PRS", SettingsCatalog.Names);
        Assert.Null(SettingsCatalog.Refusal("FACTORY_CODE_PRS", "local"));
        Assert.NotNull(SettingsCatalog.Refusal("FACTORY_CODE_PRS", "maybe"));
    }

    private static readonly Dictionary<string, string> Github = new() { ["github"] = "" };
    private static readonly Dictionary<string, string> Claude = new() { ["FACTORY_PROVIDER"] = "claude-code", ["FACTORY_REVIEWER_SAME_FAMILY"] = "allow" };

    [Fact]
    public void Local_with_github_keeps_code_prs_dry_run_while_the_registry_still_uses_the_host()
    {
        var code = CodePrs.Host(Github, "/repo", local: true);
        Assert.Null(code); // Program falls back to DryRunPullRequests
        Assert.IsType<GhCliPullRequests>(CliOptions.PullRequestHost(Github, "/registry")); // registry approval source unchanged
        Assert.NotNull(CodePrs.StartLine(Github, true));
        Assert.Null(CodePrs.StartLine(new Dictionary<string, string>(), true));
        Assert.Null(CodePrs.StartLine(Github, false));
        Assert.IsType<GhCliPullRequests>(CodePrs.Host(Github, "/repo", local: false));

        // the same-family rule is unchanged: it is satisfied only because merges are then dry-run
        Assert.Equal(Independence.SameFamily, ModelGateways.FromEnvironment(Claude, mergesAreDryRun: code is null).ReviewerIndependence);
    }

    [Fact]
    public void Host_with_github_and_a_same_family_reviewer_still_refuses()
    {
        var code = CodePrs.Host(Github, "/repo", local: false);
        Assert.NotNull(code);
        Assert.Throws<FactoryRejectedException>(() => ModelGateways.FromEnvironment(Claude, mergesAreDryRun: code is null));
    }
}

public class CodePrsSettingTests : SetupTestBase
{
    [Fact]
    public async Task Config_show_set_wizard_and_doctor_report_the_setting_and_where_it_came_from()
    {
        Assert.Contains("FACTORY_CODE_PRS=host  (default)", (await Run("config", "", "show")).Out);
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_CODE_PRS", "local")).Exit);
        Assert.Contains("FACTORY_CODE_PRS=local  (file)", (await Run("config", "", "show")).Out);
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_CODE_PRS", "nope")).Exit);
        Assert.Contains("code PRs: local (FACTORY_CODE_PRS=local, from file)", (await Run("doctor", "")).Out);
        Env["FACTORY_CODE_PRS"] = "host";
        Assert.Contains("FACTORY_CODE_PRS=host  (env)", (await Run("config", "", "show")).Out);
        Assert.Contains("code PRs: host (FACTORY_CODE_PRS=host, from env)", (await Run("doctor", "")).Out);

        Env.Remove("FACTORY_CODE_PRS");
        Assert.Equal(0, (await Run("setup", "local\n", "--section", "code-prs")).Exit);
        Assert.Equal("local", Saved().Env["FACTORY_CODE_PRS"]);
        Assert.Equal(0, (await Run("setup", "", "--section", "code-prs", "--code-prs", "host", "--yes")).Exit);
        Assert.False(Saved().Env.ContainsKey("FACTORY_CODE_PRS"));
        Assert.Contains("code PRs: host (FACTORY_CODE_PRS=host, from default)", (await Run("doctor", "")).Out);
    }
}
