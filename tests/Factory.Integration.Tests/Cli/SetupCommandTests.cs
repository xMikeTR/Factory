#pragma warning disable CA1416 // file modes: these tests run on Linux/macOS
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// Everything points at a temp dir (FACTORY_CONFIG-style path, HOME), so no test touches the real ~/.config; stdin is scripted, gcloud and PATH are faked, no model is called.
public abstract class SetupTestBase : IDisposable
{
    protected readonly string Root = Directory.CreateTempSubdirectory("factory-setup").FullName;
    protected string Config => Path.Combine(Root, "cfg", "factory.json");
    protected string Home => Path.Combine(Root, "home");
    protected Dictionary<string, string> Env = new();
    protected string? Gcloud = "my-gcp-project";
    protected HashSet<string> OnPath = ["node", "gcloud", "docker", "podman"];
    protected List<string> Tested = [];
    public void Dispose() { Directory.Delete(Root, true); GC.SuppressFinalize(this); }

    protected void GiveAdc()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".config", "gcloud"));
        File.WriteAllText(Path.Combine(Home, ".config", "gcloud", "application_default_credentials.json"), "{}");
    }

    protected SetupContext Ctx() => new(Env, Config, Home, _ => Task.FromResult<string?>(Gcloud), OnPath.Contains,
        (env, _) => { Tested.Add(env.GetValueOrDefault("FACTORY_PROVIDER", "")); return Task.FromResult("ok"); })
    { AzdoBranchPolicies = (_, _) => Task.FromResult<string?>(null) };

    protected async Task<(int Exit, string Out, string Err)> Run(string cmd, string stdin, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = await SetupCommands.RunAsync(cmd, args, Ctx(), new StringReader(stdin), o, e, CancellationToken.None);
        return (exit, o.ToString(), e.ToString());
    }

    protected FactoryConfigFile Saved() => FactoryConfigFile.Load(Config);
}

public class ConfigFileTests : SetupTestBase
{
    [Fact]
    public void A_real_variable_beats_the_file_which_beats_the_default_and_empty_counts_as_unset()
    {
        var f = new FactoryConfigFile();
        f.Env["FACTORY_PROVIDER"] = "vertex";
        f.Env["FACTORY_VERTEX_PROJECT"] = "from-file";
        f.Env["FACTORY_VERTEX_REGION"] = "eu";
        var merged = f.Overlay(new Dictionary<string, string> { ["FACTORY_PROVIDER"] = "anthropic", ["FACTORY_VERTEX_REGION"] = "" });
        Assert.Equal("anthropic", merged["FACTORY_PROVIDER"]);
        Assert.Equal("from-file", merged["FACTORY_VERTEX_PROJECT"]);
        Assert.Equal("eu", merged["FACTORY_VERTEX_REGION"]);
        Assert.False(merged.ContainsKey("FACTORY_MODEL_STANDARD")); // untouched: FromEnvironment's built-in default applies
    }

    [Fact]
    public void The_file_is_saved_owner_only_round_trips_and_keeps_profiles()
    {
        var f = new FactoryConfigFile();
        f.Env["FACTORY_PROVIDER"] = "vertex";
        f.Save(Config);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Config));
        Assert.Equal("vertex", Saved().Env["FACTORY_PROVIDER"]);
        Assert.Equal("factory.config/1", JsonNode.Parse(File.ReadAllText(Config))!["kind"]!.GetValue<string>());
        File.WriteAllText(Config, """{"kind":"factory.config/1","env":{"FACTORY_PROVIDER":"vertex"},"profiles":{"a":{"repo":"/r"}}}""");
        var g = Saved();
        g.Env["FACTORY_VERTEX_PROJECT"] = "p";
        g.Save(Config);
        Assert.Equal("/r", Saved().Profiles["a"]!["repo"]!.GetValue<string>());
    }

    [Fact]
    public void A_secret_can_never_be_saved_and_one_in_a_hand_edited_file_is_ignored()
    {
        var f = new FactoryConfigFile();
        f.Env["FACTORY_GATEWAY_KEY"] = "s3cr3t";
        Assert.Throws<InvalidOperationException>(() => f.Save(Config));
        Assert.False(File.Exists(Config));
        Assert.DoesNotContain("FACTORY_GATEWAY_KEY", f.Overlay(new Dictionary<string, string>()).Keys);
    }

    [Fact]
    public void A_broken_file_is_named_with_the_way_out()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, "{ nope");
        Assert.Contains("not valid JSON", Assert.Throws<ArgumentException>(() => FactoryConfigFile.Load(Config)).Message);
        File.WriteAllText(Config, """{"kind":"other"}""");
        Assert.Contains("factory.config/1", Assert.Throws<ArgumentException>(() => FactoryConfigFile.Load(Config)).Message);
    }
}

[Collection(Support.ProcessEnvCollection.Name)]
public class FamilyInferenceTests
{
    private static Dictionary<string, string> Vertex(params (string, string)[] more)
    {
        var d = new Dictionary<string, string> { ["FACTORY_PROVIDER"] = "vertex", ["FACTORY_VERTEX_PROJECT"] = "p" };
        foreach (var (k, v) in more) d[k] = v;
        return d;
    }

    [Theory]
    [InlineData("gemini-2.5-pro")]
    [InlineData("google/gemini-2.5-pro")]
    public void A_gemini_reviewer_on_vertex_is_independent_of_a_claude_implementer_with_no_declaration(string reviewer)
    {
        var g = ModelGateways.FromEnvironment(Vertex(("FACTORY_REVIEWER_MODEL_STANDARD", reviewer)), mergesAreDryRun: false);
        Assert.Equal(Independence.Independent, g.ReviewerIndependence);
    }

    [Fact]
    public void A_declared_family_still_wins()
    {
        var env = Vertex(("FACTORY_REVIEWER_MODEL_STANDARD", "gemini-2.5-pro"), ("FACTORY_REVIEWER_MODEL_FAMILY", "anthropic"));
        Assert.Throws<FactoryRejectedException>(() => ModelGateways.FromEnvironment(env, mergesAreDryRun: false));
    }

    [Fact]
    public void Two_claude_models_are_still_one_family()
    {
        Assert.Throws<FactoryRejectedException>(() =>
            ModelGateways.FromEnvironment(Vertex(("FACTORY_REVIEWER_MODEL_STANDARD", "claude-haiku-4-5")), mergesAreDryRun: false));
    }
}

public class ConfigCommandTests : SetupTestBase
{
    [Theory]
    [InlineData("FACTORY_GATEWAY_KEY")]
    [InlineData("FACTORY_REVIEWER_GATEWAY_KEY")]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("FACTORY_FEATURES_TOKEN")]
    [InlineData("FACTORY_SOME_SECRET")]
    public async Task Config_set_refuses_a_secret_and_writes_nothing(string name)
    {
        var (exit, o, e) = await Run("config", "", "set", name, "s3cr3t");
        Assert.Equal(2, exit);
        Assert.Contains("never stored in the config file", e);
        Assert.Contains("~/.profile", e);
        Assert.DoesNotContain("s3cr3t", o + e);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task Config_set_names_the_closest_setting_and_checks_enum_values()
    {
        var (exit, _, e) = await Run("config", "", "set", "FACTORY_PROVIDR", "vertex");
        Assert.Equal(2, exit);
        Assert.Contains("did you mean FACTORY_PROVIDER", e);
        var (exit2, _, e2) = await Run("config", "", "set", "FACTORY_PROVIDER", "azure");
        Assert.Equal(2, exit2);
        Assert.Contains("openai|anthropic|vertex|claude-code", e2);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public async Task Config_set_and_unset_round_trip_and_show_names_the_source()
    {
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_PROVIDER", "vertex")).Exit);
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_MAX_TURNS", "9")).Exit);
        Env["FACTORY_MAX_TURNS"] = "20";
        Env["FACTORY_GATEWAY_KEY"] = "s3cr3t";
        var (exit, o, _) = await Run("config", "", "show");
        Assert.Equal(0, exit);
        Assert.Contains("FACTORY_PROVIDER=vertex  (file)", o);
        Assert.Contains("FACTORY_MAX_TURNS=20  (env)", o);
        Assert.Contains("FACTORY_MODEL_STANDARD=claude-sonnet-5-5  (default)", o);
        Assert.Contains("FACTORY_GATEWAY_KEY=set", o);
        Assert.Contains("FACTORY_REVIEWER_GATEWAY_KEY=unset", o);
        Assert.DoesNotContain("s3cr3t", o);

        Assert.Equal(0, (await Run("config", "", "unset", "FACTORY_PROVIDER")).Exit);
        Assert.DoesNotContain("FACTORY_PROVIDER", Saved().Env.Keys);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Config));
    }
}

public class DoctorTests : SetupTestBase
{
    [Fact]
    public async Task Doctor_warns_when_the_azdo_branch_lacks_a_reviewer_policy_that_resets_votes()
    {
        async Task<string> Doctor(string? policies)
        {
            var o = new StringWriter();
            await SetupCommands.RunAsync("doctor", [], Ctx() with { AzdoBranchPolicies = (_, _) => Task.FromResult(policies) }, new StringReader(""), o, new StringWriter(), CancellationToken.None);
            return o.ToString();
        }
        Assert.DoesNotContain("Azure DevOps", await Doctor(null));
        Assert.Contains("WARNING  main has no blocking required-reviewer policy", await Doctor("[]"));
        Assert.Contains("does not reset votes", await Doctor(Support.AzdoFixtures.Policies(reset: false)));
        Assert.Contains("ok       Azure DevOps main has a blocking reviewer policy that resets votes on push", await Doctor(Support.AzdoFixtures.Policies(reset: true)));
    }

    [Fact]
    public async Task Doctor_names_the_pobserve_logs_folder_in_use()
    {
        var (_, o, _) = await Run("doctor", "");
        Assert.Contains("PObserve logs folder: artifacts/test-logs", o);
        Env["FACTORY_POBSERVE_LOGS"] = "out/logs";
        var (_, o2, _) = await Run("doctor", "");
        Assert.Contains("PObserve logs folder: out/logs", o2);
    }

    [Fact]
    public async Task A_vertex_setup_with_no_project_says_what_to_run()
    {
        Env["FACTORY_PROVIDER"] = "vertex";
        GiveAdc();
        var (exit, o, _) = await Run("doctor", "");
        Assert.Equal(1, exit);
        Assert.Contains("PROBLEM", o);
        Assert.Contains("fix: factory-s2 config set FACTORY_VERTEX_PROJECT <project>", o);
    }

    [Fact]
    public async Task No_adc_no_designc_scripts_no_node_and_no_key_are_each_one_problem_with_a_fix()
    {
        Env["FACTORY_PROVIDER"] = "vertex";
        Env["FACTORY_VERTEX_PROJECT"] = "p";
        Env["FACTORY_DESIGNC_DIR"] = Path.Combine(Root, "no-designc");
        OnPath.Remove("node");
        var (exit, o, _) = await Run("doctor", "");
        Assert.Equal(1, exit);
        Assert.Contains("fix: gcloud auth application-default login", o);
        Assert.Contains("scripts/feature-run.js", o);
        Assert.Contains("fix: factory-s2 config set FACTORY_DESIGNC_DIR <designc app dir>", o);
        Assert.Contains("node is not on the PATH", o);

        Env["FACTORY_PROVIDER"] = "openai";
        var (_, o2, _) = await Run("doctor", "");
        Assert.Contains("fix: export FACTORY_GATEWAY_KEY=", o2);
    }

    [Fact]
    public async Task No_config_file_and_no_provider_says_run_setup_first_and_skips_the_model_checks()
    {
        var (exit, o, _) = await Run("doctor", "");
        Assert.Equal(1, exit);
        Assert.StartsWith("PROBLEM  no Factory config yet\n  fix: factory-s2 setup\n", o.Replace("\r\n", "\n"));
        Assert.DoesNotContain("gateway key", o);
        Assert.DoesNotContain("model settings", o);
        Assert.DoesNotContain("Application Default Credentials", o);
        Assert.Contains("FACTORY_DESIGNC_DIR is not set", o); // the other checks still run
    }

    [Fact]
    public async Task A_provider_in_the_environment_keeps_the_model_checks_even_without_a_file()
    {
        Env["FACTORY_PROVIDER"] = "anthropic";
        var (exit, o, _) = await Run("doctor", "");
        Assert.Equal(1, exit);
        Assert.DoesNotContain("no Factory config yet", o);
        Assert.Contains("PROBLEM  no gateway key", o);
        Assert.Contains("fix: export ANTHROPIC_API_KEY=", o);
    }

    [Fact]
    public async Task A_healthy_vertex_setup_from_the_file_exits_zero_makes_no_model_call_and_prints_no_secret()
    {
        GiveAdc();
        var designc = Path.Combine(Root, "designc");
        Directory.CreateDirectory(Path.Combine(designc, "scripts"));
        File.WriteAllText(Path.Combine(designc, "scripts", "feature-run.js"), "");
        var f = new FactoryConfigFile();
        f.Env["FACTORY_PROVIDER"] = "vertex";
        f.Env["FACTORY_VERTEX_PROJECT"] = "p";
        f.Env["FACTORY_REVIEWER_MODEL_STANDARD"] = "gemini-2.5-pro";
        f.Env["FACTORY_DESIGNC_DIR"] = designc;
        f.Save(Config);
        Env["FACTORY_GATEWAY_KEY"] = "s3cr3t";
        var (exit, o, e) = await Run("doctor", "");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("PROBLEM", o);
        Assert.DoesNotContain("s3cr3t", o + e);
        Assert.Empty(Tested);
    }

    [Fact]
    public async Task A_same_family_reviewer_without_the_allow_flag_is_a_problem_and_a_secret_in_the_file_is_flagged()
    {
        GiveAdc();
        Env["FACTORY_PROVIDER"] = "vertex";
        Env["FACTORY_VERTEX_PROJECT"] = "p";
        var (exit, o, _) = await Run("doctor", "");
        Assert.Equal(1, exit);
        Assert.Contains("the reviewer is not independent", o);
        Assert.Contains("factory-s2 setup", o);

        Directory.CreateDirectory(Path.GetDirectoryName(Config)!);
        File.WriteAllText(Config, """{"kind":"factory.config/1","env":{"FACTORY_GATEWAY_KEY":"leak"}}""");
        var (_, o2, e2) = await Run("doctor", "");
        Assert.Contains("fix: factory-s2 config unset FACTORY_GATEWAY_KEY", o2);
        Assert.DoesNotContain("leak", o2 + e2);
    }
}

public class SetupWizardTests : SetupTestBase
{
    [Fact]
    public async Task The_pobserve_section_shows_the_default_and_pins_only_a_different_folder()
    {
        var (exit, o, _) = await Run("setup", "\n", "--section", "pobserve");
        Assert.Equal(0, exit);
        Assert.Contains("[artifacts/test-logs]", o);
        Assert.DoesNotContain("FACTORY_POBSERVE_LOGS", Saved().Env.Keys);
        Assert.Equal(0, (await Run("setup", "", "--section", "pobserve", "--pobserve-logs", "out/logs", "--yes")).Exit);
        Assert.Equal("out/logs", Saved().Env["FACTORY_POBSERVE_LOGS"]);
    }

    [Fact]
    public async Task Vertex_with_adc_accepts_every_default_and_writes_the_expected_file()
    {
        GiveAdc();
        // provider, project, region, frontier, standard, small, reviewer choice, reviewer model, confirm, test connection
        var (exit, o, e) = await Run("setup", "\n\n\n\n\n\n\n\n\n\n\n\n\n");
        Assert.Equal(0, exit);
        Assert.Equal("", e);
        Assert.Contains("[vertex]", o);
        Assert.Contains("[my-gcp-project]", o);
        Assert.Contains("[global]", o);
        var env = Saved().Env;
        Assert.Equal("vertex", env["FACTORY_PROVIDER"]);
        Assert.Equal("my-gcp-project", env["FACTORY_VERTEX_PROJECT"]);
        Assert.Equal("global", env["FACTORY_VERTEX_REGION"]);
        Assert.Equal("google/gemini-2.5-pro", env["FACTORY_REVIEWER_MODEL_STANDARD"]);
        Assert.Equal("google/gemini-2.5-pro", env["FACTORY_REVIEWER_MODEL_FRONTIER"]);
        Assert.Equal("google/gemini-2.5-pro", env["FACTORY_REVIEWER_MODEL_SMALL"]);
        Assert.DoesNotContain("FACTORY_MODEL_STANDARD", env.Keys); // the built-in default is not pinned
        Assert.DoesNotContain("FACTORY_REVIEWER_SAME_FAMILY", env.Keys);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Config));
        Assert.Empty(Tested); // Enter on "Test the connection now?" is no
    }

    [Fact]
    public async Task The_result_validates_with_the_factorys_own_start_up_checks()
    {
        GiveAdc();
        await Run("setup", "\n\n\n\n\n\n\n\n\n\n\n\n\n");
        var effective = Saved().Overlay(new Dictionary<string, string>());
        var g = ModelGateways.FromEnvironment(effective, mergesAreDryRun: false);
        Assert.Equal(Independence.Independent, g.ReviewerIndependence);
    }

    [Fact]
    public async Task No_adc_defaults_to_openai_and_the_vertex_path_prints_the_login_command()
    {
        var (_, o, _) = await Run("setup", "vertex\n\n\n\n\n\n\n\n\n\n\nn\n\n");
        Assert.Contains("gcloud auth application-default login", o);
    }

    [Fact]
    public async Task Same_family_sets_the_allow_flag_and_says_it_is_dry_run_only()
    {
        GiveAdc();
        var (exit, o, _) = await Run("setup", "\n\n\n\n\n\nsame\n\n\n\ny\n\n");
        Assert.Equal(0, exit);
        Assert.Contains("dry-run", o);
        var env = Saved().Env;
        Assert.Equal("allow", env["FACTORY_REVIEWER_SAME_FAMILY"]);
        Assert.DoesNotContain("FACTORY_REVIEWER_MODEL_STANDARD", env.Keys);
    }

    [Fact]
    public async Task A_second_run_shows_a_diff_and_declining_the_confirmation_writes_nothing()
    {
        GiveAdc();
        await Run("setup", "\n\n\n\n\n\n\n\n\n\n\n\n\n");
        var before = File.ReadAllText(Config);
        // keep provider, change the project, keep the rest, decline
        var (exit, o, _) = await Run("setup", "\nother-project\n\n\n\n\n\n\n\n\n\nn\n");
        Assert.Equal(0, exit);
        Assert.Contains("~ FACTORY_VERTEX_PROJECT: my-gcp-project -> other-project", o);
        Assert.Contains("nothing written", o);
        Assert.Equal(before, File.ReadAllText(Config));
        // and accepting it writes the change, leaving unmanaged keys alone
        var f = Saved();
        f.Env["FACTORY_MAX_TURNS"] = "9";
        f.Save(Config);
        await Run("setup", "\nother-project\n\n\n\n\n\n\n\n\n\ny\n\n");
        Assert.Equal("other-project", Saved().Env["FACTORY_VERTEX_PROJECT"]);
        Assert.Equal("9", Saved().Env["FACTORY_MAX_TURNS"]);
    }

    [Fact]
    public async Task Secrets_are_never_written_and_the_export_line_is_printed()
    {
        // provider, tiers x3, reviewer choice, confirm, test
        var (exit, o, e) = await Run("setup", "anthropic\n\n\n\n\n\n\n\n\n\n");
        Assert.Equal(0, exit);
        Assert.Contains("export ANTHROPIC_API_KEY=<your key>", o);
        Assert.DoesNotContain("KEY", File.ReadAllText(Config));
        Env["ANTHROPIC_API_KEY"] = "s3cr3t";
        var (_, o2, e2) = await Run("setup", "anthropic\n\n\n\n\n\n\n\n\n\n");
        Assert.DoesNotContain("s3cr3t", o + e + o2 + e2 + File.ReadAllText(Config));
    }

    [Fact]
    public async Task The_connection_test_is_only_run_on_yes()
    {
        GiveAdc();
        var (_, o, _) = await Run("setup", "\n\n\n\n\n\n\n\n\n\n\n\ny\n");
        Assert.Equal(["vertex"], Tested);
        Assert.Contains("connection ok", o);
    }

    [Fact]
    public async Task Flags_answer_every_question_and_yes_skips_the_confirmation_and_the_paid_test()
    {
        var (exit, o, _) = await Run("setup", "", "--provider", "vertex", "--project", "flag-proj", "--region", "europe-west1",
            "--model-small", "claude-haiku-4-5", "--reviewer-model", "gemini-2.5-pro", "--yes");
        Assert.Equal(0, exit);
        var env = Saved().Env;
        Assert.Equal(("vertex", "flag-proj", "europe-west1", "gemini-2.5-pro"),
            (env["FACTORY_PROVIDER"], env["FACTORY_VERTEX_PROJECT"], env["FACTORY_VERTEX_REGION"], env["FACTORY_REVIEWER_MODEL_STANDARD"]));
        Assert.DoesNotContain("FACTORY_MODEL_SMALL", env.Keys); // equals the built-in default
        Assert.Empty(Tested);
        Assert.DoesNotContain("Test the connection", o);

        var (exit2, _, e2) = await Run("setup", "", "--provider", "azure", "--yes");
        Assert.Equal(2, exit2);
        Assert.Contains("--provider", e2);
    }

    [Fact]
    public async Task Same_family_flag_and_ended_input()
    {
        var (exit, _, _) = await Run("setup", "", "--provider", "vertex", "--project", "p", "--reviewer-same-family", "--yes");
        Assert.Equal(0, exit);
        Assert.Equal("allow", Saved().Env["FACTORY_REVIEWER_SAME_FAMILY"]);

        File.Delete(Config);
        var (exit2, o2, e2) = await Run("setup", "vertex\n");
        Assert.Equal(2, exit2);
        Assert.Contains("input ended", e2);
        Assert.False(File.Exists(Config));
        _ = o2;
    }
}

public class SetupSectionTests : SetupTestBase
{
    [Fact]
    public async Task Optional_sections_write_sandbox_contracts_and_langfuse_and_print_the_keys_as_exports_only()
    {
        GiveAdc();
        // provider, project, region, f, s, sm, reviewer choice, reviewer model, sandbox y, choice, contracts y, choice, langfuse y, host, capture y, confirm, test
        var (exit, o, e) = await Run("setup", "\n\n\n\n\n\n\n\ny\nlocal\ny\nrequire\ny\nhttps://lf.example\ny\ny\nn\n");
        Assert.Equal(0, exit);
        var env = Saved().Env;
        Assert.Equal(("local", "require", "https://lf.example", "1"),
            (env["FACTORY_SANDBOX"], env["FACTORY_CONTRACTS"], env["LANGFUSE_HOST"], env["FACTORY_OTEL_CAPTURE_CONTENT"]));
        Assert.Contains("export LANGFUSE_PUBLIC_KEY=", o);
        Assert.Contains("export LANGFUSE_SECRET_KEY=", o);
        Assert.DoesNotContain(env.Keys, SettingsCatalog.IsSecret);
        Assert.Equal("", e);
    }

    [Fact]
    public async Task Section_reruns_only_that_section_and_leaves_the_rest_of_the_file_alone()
    {
        GiveAdc();
        await Run("setup", "\n\n\n\n\n\n\n\n\n\n\n\n\n");
        var before = Saved().Env.ToDictionary(x => x.Key, x => x.Value);
        var (exit, o, _) = await Run("setup", "local\ny\n\n", "--section", "sandbox");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("Provider", o);
        var after = Saved().Env;
        Assert.Equal("local", after["FACTORY_SANDBOX"]);
        foreach (var (k, v) in before) Assert.Equal(v, after[k]);
        Assert.Equal(0, (await Run("setup", "", "--section", "contracts", "--contracts", "off", "--yes")).Exit);
        Assert.Equal("off", Saved().Env["FACTORY_CONTRACTS"]);
        var (bad, _, e) = await Run("setup", "", "--section", "nope");
        Assert.Equal(2, bad);
        Assert.Contains("models|sandbox|contracts|pobserve|langfuse", e);
    }

    [Fact]
    public async Task Unset_langfuse_keys_are_printed_before_next()
    {
        GiveAdc();
        // provider..reviewer keep, sandbox n, contracts n, langfuse y, host, capture n, write? y
        var (exit, o, _) = await Run("setup", "\n\n\n\n\n\n\n\nn\nn\ny\nhttps://lf.example\nn\ny\nn\n");
        Assert.Equal(0, exit);
        Assert.Contains("export LANGFUSE_PUBLIC_KEY=<value>", o);
        Assert.Contains("export LANGFUSE_SECRET_KEY=<value>", o);
        Assert.True(o.IndexOf("export LANGFUSE_SECRET_KEY") < o.IndexOf("Next: factory-s2 doctor"));
        Env["LANGFUSE_PUBLIC_KEY"] = "pk";
        var (_, o2, _) = await Run("setup", "", "--section", "langfuse", "--langfuse-host", "https://lf.example", "--yes");
        Assert.DoesNotContain("export LANGFUSE_PUBLIC_KEY", o2);
        Assert.Contains("export LANGFUSE_SECRET_KEY=<value>", o2);
    }

    [Fact]
    public async Task Sandbox_offers_docker_as_the_engine_when_podman_is_missing()
    {
        OnPath.Remove("podman");
        var (exit, o, _) = await Run("setup", "docker\n\n\n", "--section", "sandbox");
        Assert.Equal(0, exit);
        Assert.Contains("Use docker as the container engine? (Y/n)", o);
        Assert.Equal("docker", Saved().Env["FACTORY_CONTAINER_ENGINE"]);
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_CONTAINER_ENGINE", "lxc")).Exit);
        OnPath.Add("podman");
        File.Delete(Config);
        var (_, o2, _) = await Run("setup", "docker\n\n", "--section", "sandbox");
        Assert.DoesNotContain("container engine?", o2);
    }

    [Fact]
    public async Task The_new_names_are_validated_and_the_keys_are_secrets()
    {
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_SANDBOX", "local")).Exit);
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_SANDBOX", "docker,local")).Exit);
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_SANDBOX", "vm")).Exit);
        Assert.Equal(0, (await Run("config", "", "set", "LANGFUSE_HOST", "https://x")).Exit);
        foreach (var k in new[] { "LANGFUSE_PUBLIC_KEY", "LANGFUSE_SECRET_KEY" })
            Assert.Equal(2, (await Run("config", "", "set", k, "pk")).Exit);
    }

    [Fact]
    public async Task Doctor_flags_langfuse_without_keys_and_a_bad_contracts_value()
    {
        GiveAdc();
        Env["FACTORY_PROVIDER"] = "vertex";
        Env["FACTORY_VERTEX_PROJECT"] = "p";
        Env["FACTORY_REVIEWER_SAME_FAMILY"] = "allow";
        Env["LANGFUSE_HOST"] = "https://x";
        Env["FACTORY_CONTRACTS"] = "maybe";
        var (exit, o, _) = await Run("doctor", "");
        Assert.Equal(1, exit);
        Assert.Contains("fix: export LANGFUSE_PUBLIC_KEY=", o);
        Assert.Contains("fix: factory-s2 config set FACTORY_CONTRACTS warn", o);
    }

    [Fact]
    public void The_config_path_honours_factory_config_then_xdg_then_home()
    {
        Assert.Equal("/x/f.json", SetupContext.ConfigPathFrom(new Dictionary<string, string> { ["FACTORY_CONFIG"] = "/x/f.json", ["XDG_CONFIG_HOME"] = "/xdg" }, "/h"));
        Assert.Equal("/xdg/factory/factory.json", SetupContext.ConfigPathFrom(new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = "/xdg" }, "/h"));
        Assert.Equal("/h/.config/factory/factory.json", SetupContext.ConfigPathFrom(new Dictionary<string, string>(), "/h"));
        Assert.Equal("/h/.config/factory/factory.json", SetupContext.ConfigPathFrom(new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = "relative" }, "/h"));
    }
}

public class WindowsSupportTests : SetupTestBase
{
    [Fact]
    public void Windows_tries_each_pathext_extension_and_finds_node_exe_and_gcloud_cmd()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\tools\node.exe", @"C:\sdk\bin\gcloud.cmd" };
        string? Find(string n, string? ext = ".COM;.EXE;.BAT;.CMD") => ExecutableLookup.Find(n, @"C:\Windows;C:\tools\;C:\sdk\bin", ext, true, files.Contains);
        Assert.Equal(@"C:\tools\node.exe", Find("node"), ignoreCase: true); // the file system is case-insensitive there
        Assert.Equal(@"C:\sdk\bin\gcloud.cmd", Find("gcloud"), ignoreCase: true);
        Assert.Null(Find("docker"));
        Assert.Equal(@"C:\tools\node.exe", Find("node", null), ignoreCase: true); // PATHEXT unset: default list
        Assert.Null(Find("gcloud", ".EXE")); // an explicit PATHEXT is honoured
    }

    [Fact]
    public void Elsewhere_only_the_exact_name_counts()
    {
        var files = new HashSet<string> { "/usr/bin/node", "/opt/x/tool.exe" };
        Assert.Equal("/usr/bin/node", ExecutableLookup.Find("node", "/bin:/usr/bin", ".EXE", false, files.Contains));
        Assert.Null(ExecutableLookup.Find("tool", "/opt/x", ".EXE", false, files.Contains));
    }

    [Fact]
    public void A_cmd_or_bat_is_started_through_cmd_exe_and_an_exe_directly()
    {
        void Check(string file, string[] args, bool win, string wantFile, string[] wantArgs)
        {
            var (f, a) = ExecutableLookup.Launch(file, args, win);
            Assert.Equal(wantFile, f);
            Assert.Equal(wantArgs, a.ToArray());
        }
        Check(@"C:\g\gcloud.cmd", ["config", "get-value", "project"], true, "cmd.exe", ["/c", @"C:\g\gcloud.cmd", "config", "get-value", "project"]);
        Check(@"C:\g\a.BAT", [], true, "cmd.exe", ["/c", @"C:\g\a.BAT"]);
        Check(@"C:\n\node.exe", ["-v"], true, @"C:\n\node.exe", ["-v"]);
        Check("/x/a.cmd", [], false, "/x/a.cmd", []);
    }

    [Fact]
    public async Task Adc_and_the_doctor_message_follow_the_operating_system()
    {
        var appdata = Path.Combine(Root, "AppData", "Roaming");
        Env["APPDATA"] = appdata;
        Env["FACTORY_PROVIDER"] = "vertex";
        var win = Ctx() with { IsWindows = true, EngineFor = _ => (_, _) => Task.FromResult((125, "")) };
        Assert.Equal(Path.Combine(appdata, "gcloud", "application_default_credentials.json"), win.DefaultAdcPath());
        Assert.False(win.AdcFound());
        Directory.CreateDirectory(Path.Combine(appdata, "gcloud"));
        File.WriteAllText(win.DefaultAdcPath(), "{}");
        Assert.True(win.AdcFound());
        Assert.False((Ctx() with { IsWindows = false }).AdcFound()); // the Unix path is not where this file is

        File.Delete(win.DefaultAdcPath());
        var o = new StringWriter();
        await SetupCommands.RunAsync("doctor", [], win, new StringReader(""), o, new StringWriter(), CancellationToken.None);
        Assert.Contains(@"%APPDATA%\gcloud\application_default_credentials.json", o.ToString());
        Assert.DoesNotContain("~/.config/gcloud", o.ToString());
        var u = new StringWriter();
        await SetupCommands.RunAsync("doctor", [], Ctx() with { IsWindows = false }, new StringReader(""), u, new StringWriter(), CancellationToken.None);
        Assert.Contains("~/.config/gcloud/application_default_credentials.json", u.ToString());
    }
}

public class PrivateFeedSettingTests : SetupTestBase
{
    private string NpmrcFile(string text = "@acme-test:registry=https://pkgs.example.test/npm/\n//pkgs.example.test/npm/:_authToken=tok-invented-777\n")
    {
        var p = Path.Combine(Root, "mine.npmrc");
        File.WriteAllText(p, text);
        return p;
    }

    [Fact]
    public async Task The_setting_is_known_stores_only_the_path_and_is_not_a_secret()
    {
        Assert.False(SettingsCatalog.IsSecret("FACTORY_NPMRC"));
        var p = NpmrcFile();
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_NPMRC", p)).Exit);
        Assert.Equal(p, Saved().Env["FACTORY_NPMRC"]);
        Assert.DoesNotContain("tok-invented-777", File.ReadAllText(Config));
        var (_, shown, _) = await Run("config", "", "show");
        Assert.Contains("FACTORY_NPMRC", shown);
        Assert.DoesNotContain("tok-invented-777", shown);
    }

    [Fact]
    public async Task A_missing_file_or_an_env_reference_or_http_is_refused_at_set_time()
    {
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_NPMRC", Path.Combine(Root, "nope"))).Exit);
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_NPMRC", NpmrcFile("//h.example.test/:_authToken=${X_TOKEN}\n"))).Exit);
        Assert.Equal(2, (await Run("config", "", "set", "FACTORY_NPMRC", NpmrcFile("registry=http://h.example.test/\n"))).Exit);
    }

    [Fact]
    public async Task The_wizard_asks_for_the_path_only_when_named_and_never_echoes_the_content()
    {
        var p = NpmrcFile();
        var (exit, o, e) = await Run("setup", p + "\ny\n", "--section", "npm");
        Assert.True(exit == 0, o + e);
        Assert.Equal(p, Saved().Env["FACTORY_NPMRC"]);
        Assert.DoesNotContain("tok-invented-777", o + e);
        File.Delete(Config);
        var (_, o2, _) = await Run("setup", "docker\n\n", "--section", "sandbox");
        Assert.DoesNotContain("npmrc", o2, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Doctor_reports_the_file_or_the_problem_with_a_fix()
    {
        Env["FACTORY_NPMRC"] = NpmrcFile();
        var (_, ok, _) = await Run("doctor", "");
        Assert.Contains("private npm feed", ok);
        Assert.DoesNotContain("tok-invented-777", ok);
        Env["FACTORY_NPMRC"] = Path.Combine(Root, "gone");
        var (exit, bad, _) = await Run("doctor", "");
        Assert.NotEqual(0, exit);
        Assert.Contains("does not exist", bad);
    }
}

public class DockerSandboxPreflightTests : SetupTestBase
{
    private async Task<(int Exit, string Out)> DoctorOnWindows(SandboxPreflight.EngineRun engine, PythonCommand? py = null, bool yaml = true)
    {
        var o = new StringWriter();
        var wired = Ctx() with { };
        wired = new SetupContext(wired.Env, wired.ConfigPath, wired.Home, wired.GcloudProject, wired.OnPath, wired.TestConnection)
        {
            IsWindows = true,
            EngineFor = _ => engine,
            FindPython = () => py,
            PyYamlLoads = (_, _) => Task.FromResult(yaml),
        };
        var exit = await SetupCommands.RunAsync("doctor", [], wired, new StringReader(""), o, new StringWriter(), CancellationToken.None);
        return (exit, o.ToString());
    }

    private static SandboxPreflight.EngineRun Stopped => (_, _) => Task.FromResult((125, ""));
    private static SandboxPreflight.EngineRun Healthy => (a, _) => Task.FromResult((0, a[0] == "info" ? "8589934592" : ""));

    [Fact]
    public async Task Doctor_warns_when_the_limit_probe_shows_a_dropped_limit_and_stays_quiet_when_they_match()
    {
        SandboxPreflight.EngineRun Engine(string limits) => (a, _) => Task.FromResult((0, a[0] == "info" ? "8589934592" : a[0] == "run" ? limits : ""));
        var (_, dropped) = await DoctorOnWindows(Engine("mem=max\ncpu=max 100000\npids=max"));
        Assert.Contains("WARNING  cgroup limits not verified (inconclusive", dropped);
        var (_, fine) = await DoctorOnWindows(Engine("mem=4294967296\ncpu=200000 100000\npids=1024"));
        Assert.DoesNotContain("cgroup limits not verified", fine);
    }

    [Fact]
    public async Task Doctor_on_native_Windows_no_longer_says_it_needs_WSL_and_names_a_stopped_machine()
    {
        var (exit, o) = await DoctorOnWindows(Stopped);
        Assert.NotEqual(0, exit);
        Assert.DoesNotContain("WSL", o);
        Assert.Contains("the podman machine is not running", o);
        Assert.Contains("fix: podman machine start", o);
    }

    [Fact]
    public async Task Doctor_on_Windows_with_a_healthy_machine_is_content_and_reports_python_and_PyYAML()
    {
        var (_, o) = await DoctorOnWindows(Healthy, new PythonCommand("py", ["-3"], "py -3"));
        Assert.Contains("ok       container engine podman is running, has the runner image and enough memory", o);
        Assert.Contains("ok       python: py -3, PyYAML loads", o);
    }

    private async Task<(int Exit, string Out)> DoctorWithBrowser(Func<string, string, CancellationToken, Task<Factory.Harness.Sandbox.SandboxProblem?>> probe)
    {
        var o = new StringWriter();
        var wired = Ctx() with { };
        wired = new SetupContext(wired.Env, wired.ConfigPath, wired.Home, wired.GcloudProject, wired.OnPath, wired.TestConnection)
        {
            IsWindows = true, EngineFor = _ => Healthy, FindPython = () => new PythonCommand("py", ["-3"], "py -3"), PyYamlLoads = (_, _) => Task.FromResult(true),
            BrowserProbe = probe,
        };
        var exit = await SetupCommands.RunAsync("doctor", [], wired, new StringReader(""), o, new StringWriter(), CancellationToken.None);
        return (exit, o.ToString());
    }

    [Fact]
    public async Task Doctor_warns_but_does_not_fail_when_the_browser_does_not_start_in_the_image()
    {
        // Doctor does not know whether the next handover binds UI pages; only a UI run needs the browser, so this is a note, not a problem.
        var (exit, o) = await DoctorWithBrowser((_, image, _) => Task.FromResult<Factory.Harness.Sandbox.SandboxProblem?>(SandboxProbe.BrowserFailure(image, "")));
        _ = exit;
        Assert.DoesNotContain("PROBLEM  the sandbox could not run", o);
        Assert.Contains("note     the sandbox could not run: the browser does not start in the runner image", o);
        Assert.Contains("only runs that bind UI pages need it", o);
    }

    [Fact]
    public async Task Doctor_is_content_when_the_browser_starts_in_the_image()
    {
        var (_, o) = await DoctorWithBrowser((_, _, _) => Task.FromResult<Factory.Harness.Sandbox.SandboxProblem?>(null));
        Assert.Contains("ok       container engine podman is running", o);
        Assert.DoesNotContain("sandbox could not run", o);
    }

    [Fact]
    public async Task Doctor_reports_python_without_PyYAML_and_no_python_at_all()
    {
        var (exit, o) = await DoctorOnWindows(Healthy, new PythonCommand("python", [], "python"), yaml: false);
        Assert.NotEqual(0, exit);
        Assert.Contains("python found (python) but PyYAML does not load", o);
        Assert.Contains("fix: python -m pip install pyyaml", o);
        var (_, none) = await DoctorOnWindows(Healthy, null);
        Assert.Contains("no python found (tried python3, python, py -3)", none);
    }

    [Fact]
    public async Task Doctor_on_Windows_with_the_local_sandbox_has_no_such_complaint()
    {
        Env["FACTORY_SANDBOX"] = "local";
        var (_, o) = await DoctorOnWindows(Stopped);
        Assert.DoesNotContain("podman machine", o);
        Assert.DoesNotContain("WSL", o);
    }

    [Fact]
    public async Task Doctor_checks_a_configured_container_user()
    {
        Env["FACTORY_CONTAINER_USER"] = "bob";
        var (exit, o) = await DoctorOnWindows(Healthy);
        Assert.NotEqual(0, exit);
        Assert.Contains("uid:gid", o);
        Env["FACTORY_CONTAINER_USER"] = "keep-id";
        Assert.Contains("ok       sandbox user keep-id", (await DoctorOnWindows(Healthy)).Out);
    }
}

public class NpmrcWithLocalSandboxTests : SetupTestBase
{
    [Fact]
    public async Task Doctor_warns_when_FACTORY_NPMRC_is_set_and_the_sandbox_includes_local_but_does_not_fail()
    {
        var f = Path.Combine(Path.GetTempPath(), "s2-localwarn-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(f, "registry=https://pkgs.example.test/npm/\n");
        try
        {
            Env["FACTORY_NPMRC"] = f;
            Env["FACTORY_SANDBOX"] = "local";
            var o = new StringWriter();
            await SetupCommands.RunAsync("doctor", [], Ctx(), new StringReader(""), o, new StringWriter(), CancellationToken.None);
            Assert.Contains("note     " + Factory.Harness.Sandbox.NpmFeed.LocalWarning, o.ToString());
            Env["FACTORY_SANDBOX"] = "docker";
            var o2 = new StringWriter();
            await SetupCommands.RunAsync("doctor", [], Ctx(), new StringReader(""), o2, new StringWriter(), CancellationToken.None);
            Assert.DoesNotContain(Factory.Harness.Sandbox.NpmFeed.LocalWarning, o2.ToString());
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public async Task Doctor_warns_when_the_sandbox_is_local()
    {
        Env["FACTORY_SANDBOX"] = "local";
        var o = new StringWriter();
        await SetupCommands.RunAsync("doctor", [], Ctx(), new StringReader(""), o, new StringWriter(), CancellationToken.None);
        Assert.Contains("FACTORY_SANDBOX=local: agent-written code runs on this machine with no isolation", o.ToString());
        Env["FACTORY_SANDBOX"] = "docker";
        var o2 = new StringWriter();
        await SetupCommands.RunAsync("doctor", [], Ctx(), new StringReader(""), o2, new StringWriter(), CancellationToken.None);
        Assert.DoesNotContain("no isolation", o2.ToString());
    }

    [Fact]
    public void The_warning_applies_only_with_a_feed_and_local_in_the_list()
    {
        var local = Factory.Harness.Sandbox.FallbackSandboxFactory.Parse("local");
        var docker = Factory.Harness.Sandbox.FallbackSandboxFactory.Parse("docker");
        Assert.Equal(Factory.Harness.Sandbox.NpmFeed.LocalWarning, Factory.Harness.Sandbox.NpmFeed.LocalProblem(true, local));
        Assert.Null(Factory.Harness.Sandbox.NpmFeed.LocalProblem(false, local));
        Assert.Null(Factory.Harness.Sandbox.NpmFeed.LocalProblem(true, docker));
    }
}

public class AzCliLauncherTests
{
    private const string Path = @"C:\Windows;C:\Program Files\Azure CLI\wbin";
    private static readonly string Cmd = @"C:\Program Files\Azure CLI\wbin\az.cmd";
    private static readonly string Py = @"C:\Program Files\Azure CLI\wbin\..\python.exe";

    [Fact]
    public void On_windows_az_runs_the_python_next_to_az_cmd_without_a_shell()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Cmd, Py };
        var (f, a) = AzCliLauncher.Resolve(["repos", "pr", "list"], Path, null, true, files.Contains);
        Assert.Equal(Py, f);
        Assert.Equal(["-IBm", "azure.cli", "repos", "pr", "list"], a.ToArray());
    }

    [Fact]
    public void A_missing_python_fails_naming_both_paths()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Cmd };
        var e = Assert.Throws<InvalidOperationException>(() => AzCliLauncher.Resolve([], Path, null, true, files.Contains));
        Assert.Contains(Cmd, e.Message);
        Assert.Contains(Py, e.Message);
    }

    [Fact]
    public void A_missing_az_cmd_fails_plainly()
    {
        var e = Assert.Throws<InvalidOperationException>(() => AzCliLauncher.Resolve([], Path, null, true, _ => false));
        Assert.Contains("az.cmd", e.Message);
    }

    [Fact]
    public void Elsewhere_az_is_unchanged()
    {
        var (f, a) = AzCliLauncher.Resolve(["account", "show"], "/usr/bin", null, false, _ => false);
        Assert.Equal("az", f);
        Assert.Equal(["account", "show"], a.ToArray());
    }
}
