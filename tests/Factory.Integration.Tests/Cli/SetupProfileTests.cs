#pragma warning disable CA1416 // file modes: these tests run on Linux/macOS
using System.Text.Json.Nodes;
using Factory.S2;
using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Cli;

public class SetupProfileWizardTests : SetupTestBase
{
    private string Auth => Path.Combine(Root, "auth.json");

    // registry, repo, designc, start..., (blank), base url, api base url, auth, scope, params..., (blank), confirm
    private string Script(string auth, string scope) =>
        $"/reg\n/repo\n/designc\napi --port 5000\nui dev\n\nhttp://localhost:5174\nhttp://localhost:5000\n{auth}\n{scope}\nid=7\nmode=x\n\ny\n";

    [Fact]
    public async Task The_profile_is_saved_under_its_name_beside_the_env_block_and_asks_the_scope_only_with_an_auth_file()
    {
        File.WriteAllText(Auth, "{}");
        var f = new FactoryConfigFile();
        f.Env["FACTORY_PROVIDER"] = "vertex";
        f.Save(Config);

        var (exit, o, e) = await Run("setup", Script(Auth, "api://x/.default"), "profile", "portal");
        Assert.Equal(0, exit);
        Assert.Equal("", e);
        var p = Saved().Profiles["portal"]!;
        Assert.Equal("/reg", p["registry"]!.GetValue<string>());
        Assert.Equal(["api --port 5000", "ui dev"], p["start"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("http://localhost:5174", p["baseUrl"]!.GetValue<string>());
        Assert.Equal("http://localhost:5000", p["apiBaseUrl"]!.GetValue<string>());
        Assert.Equal(Auth, p["auth"]!.GetValue<string>());
        Assert.Equal("api://x/.default", p["apiScope"]!.GetValue<string>());
        Assert.Equal("7", p["params"]!["id"]!.GetValue<string>());
        Assert.Equal("vertex", Saved().Env["FACTORY_PROVIDER"]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Config));

        // no auth file: the scope is not asked, so the same answers shift by one line
        var (exit2, o2, _) = await Run("setup", "/reg\n/repo\n/designc\nui dev\n\nhttp://localhost:5174\n\n\n\ny\n", "profile", "plain");
        Assert.Equal(0, exit2);
        Assert.DoesNotContain("API scope", o2);
        Assert.Contains("API scope", o);
        Assert.Null(Saved().Profiles["plain"]!["auth"]);
    }

    [Fact]
    public async Task Rerunning_a_profile_keeps_defaults_and_a_dash_removes_a_start_command_or_param()
    {
        File.WriteAllText(Auth, "{}");
        await Run("setup", Script(Auth, "s"), "profile", "p");
        // registry, repo, designc, start1 keep, start2 remove, end, base, api, auth, scope keep, param1 keep, param2 remove, end, confirm
        var (exit, o, _) = await Run("setup", "\n\n\n\n-\n\n\n\n\n\n\n-\n\ny\n", "profile", "p");
        Assert.Equal(0, exit);
        Assert.Contains("- removes", o);
        var p = Saved().Profiles["p"]!;
        Assert.Equal(["api --port 5000"], p["start"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("7", p["params"]!["id"]!.GetValue<string>());
        Assert.False(p["params"]!.AsObject().ContainsKey("mode"));
    }

    [Fact]
    public async Task The_auth_file_must_be_absolute_and_exist_and_the_question_is_asked_again()
    {
        File.WriteAllText(Auth, "{}");
        var (exit, o, _) = await Run("setup", Script("relative.json", "").Replace("relative.json\n\n", "relative.json\n/nope/auth.json\n" + Auth + "\nscope\n"), "profile", "p");
        Assert.Equal(0, exit);
        Assert.Contains("must be an absolute path", o);
        Assert.Contains("does not exist", o);
        Assert.Equal(Auth, Saved().Profiles["p"]!["auth"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_param_that_looks_like_a_secret_is_refused_and_the_name_is_validated()
    {
        File.WriteAllText(Auth, "{}");
        var (_, o, _) = await Run("setup", Script(Auth, "s").Replace("id=7\n", "apiToken=abc\nid=7\n"), "profile", "p");
        Assert.Contains("secret", o);
        Assert.False(Saved().Profiles["p"]!["params"]!.AsObject().ContainsKey("apiToken"));
        Assert.DoesNotContain("abc", File.ReadAllText(Config));
        var (exit, _, e) = await Run("setup", "", "profile", "bad name!");
        Assert.Equal(2, exit);
        Assert.Contains("profile name", e);
    }

    [Fact]
    public async Task Config_show_profile_prints_it_and_declining_writes_nothing()
    {
        File.WriteAllText(Auth, "{}");
        await Run("setup", Script(Auth, "s").Replace("\ny\n", "\nn\n"), "profile", "p");
        Assert.False(File.Exists(Config));
        await Run("setup", Script(Auth, "s"), "profile", "p");
        var (exit, o, _) = await Run("config", "", "show", "--profile", "p");
        Assert.Equal(0, exit);
        Assert.Contains("registry: /reg", o);
        Assert.Contains("start: api --port 5000", o);
        Assert.Contains("start: ui dev", o);
        Assert.Contains($"auth: {Auth}", o);
        Assert.Contains("param: id=7", o);
        var (exit2, _, e2) = await Run("config", "", "show", "--profile", "nope");
        Assert.Equal(2, exit2);
        Assert.Contains("factory-s2 setup profile nope", e2);
    }
}

public class FeaturesProfileMergeTests : SetupTestBase
{
    private static FeaturesProfile Full() => FeaturesProfile.FromJson(JsonNode.Parse("""
        {"registry":"/reg","repo":"/repo","designc":"/designc","start":["api","ui"],"baseUrl":"http://localhost:5174","apiBaseUrl":"http://localhost:5000",
         "auth":"/a.json","apiScope":"scope","params":{"id":"7","mode":"profile"}}
        """)!.AsObject());

    [Fact]
    public void The_profile_fills_every_option_not_given()
    {
        var o = FeaturesCommand.Parse([], null, Full());
        Assert.Equal(("/reg", "/repo", "/designc", "http://localhost:5174", "http://localhost:5000"), (o.Registry, o.Repo, o.Designc, o.BaseUrl, o.ApiBaseUrl));
        Assert.Equal(["api", "ui"], o.Starts);
        Assert.Equal(("all", "web", 60), (o.Feature, o.Adapter, o.StartTimeoutSeconds));
        Assert.True(o.TokenFromAuth);
    }

    [Fact]
    public void The_command_line_wins_starts_replace_and_params_merge_per_name_with_the_command_line_winning()
    {
        var o = FeaturesCommand.Parse(["--repo", "/other", "--base-url", "http://x:1", "--start", "only", "--param", "mode=cli", "--param", "extra=1", "--feature", "f1"], null, Full());
        Assert.Equal(("/other", "http://x:1", "http://localhost:5000", "f1"), (o.Repo, o.BaseUrl, o.ApiBaseUrl, o.Feature));
        Assert.Equal(["only"], o.Starts);
        var forwarded = FeaturesCommand.ForwardedParams(o).ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal("cli", forwarded["mode"]);
        Assert.Equal("7", forwarded["id"]);
        Assert.Equal("1", forwarded["extra"]);
        Assert.Equal("/a.json", forwarded["auth"]);
        Assert.Equal("scope", forwarded["apiScope"]);
        Assert.Equal("http://localhost:5000", forwarded["apiBaseUrl"]);
    }

    [Fact]
    public void A_param_on_the_command_line_beats_the_profiles_auth_and_scope()
    {
        var o = FeaturesCommand.Parse(["--param", "auth=/b.json"], null, Full());
        var forwarded = FeaturesCommand.ForwardedParams(o).ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal("/b.json", forwarded["auth"]);
        Assert.Single(FeaturesCommand.ForwardedParams(o), p => p.Name == "auth");
    }

    [Fact]
    public void A_missing_profile_names_the_command_that_makes_it_and_a_profile_without_auth_makes_no_token()
    {
        File.WriteAllText(Path.Combine(Root, "x"), "");
        Assert.Contains("factory-s2 setup profile nope", Assert.Throws<ArgumentException>(() => FeaturesProfile.Load(Config, "nope")).Message);
        var f = new FactoryConfigFile();
        f.Profiles["p"] = JsonNode.Parse("""{"registry":"/r","repo":"/p","designc":"/d","start":["s"],"baseUrl":"http://localhost:1"}""");
        f.Save(Config);
        var o = FeaturesCommand.Parse([], null, FeaturesProfile.Load(Config, "p"));
        Assert.False(o.TokenFromAuth);
        Assert.Empty(FeaturesCommand.ForwardedParams(o));
    }
}

public class FeaturesTokenTests : SetupTestBase
{
    private string Designc => Path.Combine(Root, "designc");
    private string Calls => Path.Combine(Root, "calls.txt");

    /// A stand-in for `node`: records its arguments, prints what the test says on stdout and stderr, exits as told.
    private string FakeNode(string stdout, string stderr, int exit)
    {
        var path = Path.Combine(Root, "fake-node");
        File.WriteAllText(path, $"#!/bin/sh\nfor a in \"$@\"; do echo \"$a\" >> '{Calls}'; done\necho '{stdout}'\necho '{stderr}' >&2\nexit {exit}\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private FeaturesOptions Opts(bool fromAuth = true) =>
        FeaturesCommand.Parse(["--registry", Path.Combine(Root, "reg"), "--repo", Path.Combine(Root, "repo"), "--designc", Designc, "--start", "s", "--base-url", "http://localhost:5174",
            .. fromAuth ? new[] { "--param", "auth=/a.json", "--param", "apiScope=api://x/.default" } : []], null) with { TokenFromAuth = fromAuth };

    [Fact]
    public async Task The_token_comes_from_auth_save_with_the_right_arguments_and_only_in_memory()
    {
        var (token, reason) = await FeaturesCommand.ResolveTokenAsync(Opts(), envToken: null, FakeNode("tok-123", "", 0), CancellationToken.None);
        Assert.Equal("tok-123", token);
        Assert.Null(reason);
        Assert.Equal([Path.Combine(Path.GetFullPath(Designc), "scripts", "auth-save.js"), "token", "--base-url", "http://localhost:5174",
            "--file", "/a.json", "--api-scope", "api://x/.default"], File.ReadAllLines(Calls));
    }

    [Fact]
    public async Task An_exported_token_or_a_profile_without_auth_never_runs_auth_save()
    {
        var node = FakeNode("tok-123", "", 0);
        Assert.Equal(("from-env", null), await FeaturesCommand.ResolveTokenAsync(Opts(), "from-env", node, CancellationToken.None));
        Assert.Equal((null, null), await FeaturesCommand.ResolveTokenAsync(Opts(fromAuth: false), null, node, CancellationToken.None));
        Assert.False(File.Exists(Calls));
    }

    [Fact]
    public async Task A_failing_auth_save_is_could_not_run_with_its_reason_and_the_token_never_appears()
    {
        Directory.CreateDirectory(Path.Combine(Designc, "scripts"));
        File.WriteAllText(Path.Combine(Designc, "scripts", "feature-run.js"), "");
        Directory.CreateDirectory(Path.Combine(Root, "reg"));
        Directory.CreateDirectory(Path.Combine(Root, "repo"));
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = await FeaturesCommand.RunAsync(Opts(), o, e, CancellationToken.None, FakeNode("LEAKED-TOKEN", "the saved sign-in expired: run auth-save.js login", 1));
        Assert.Equal(3, exit);
        Assert.Contains("the saved sign-in expired", e.ToString());
        Assert.Contains("could not get a token", e.ToString());
        Assert.DoesNotContain("LEAKED-TOKEN", o.ToString() + e.ToString());
    }
}
