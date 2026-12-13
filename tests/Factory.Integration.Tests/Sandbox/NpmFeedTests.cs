#pragma warning disable CA1416
using Factory.Harness;
using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// The private npm feed (FACTORY_NPMRC): what is refused before any container starts, where the login may go, and what is scrubbed.
/// Tokens are made up; nothing reads a real npmrc.
public class NpmFeedTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("s2-feed-").FullName;
    private const string Token = "tok-9f8e7d6c5b4a-invented";
    private string Repo => Path.Combine(_root, "repo");
    private string Registry => Path.Combine(_root, "registry");
    private string Own => Path.Combine(_root, "own");

    public NpmFeedTests() { foreach (var d in new[] { Repo, Registry, Own }) Directory.CreateDirectory(d); }
    public void Dispose() => Directory.Delete(_root, true);

    private string NpmrcAt(string dir, string text, string name = ".npmrc") { var p = Path.Combine(dir, name); File.WriteAllText(p, text); return p; }
    private const string Good = "@acme-test:registry=https://pkgs.example.test/npm/\n//pkgs.example.test/npm/:_authToken=" + Token + "\n";
    private (string, string?)[] Keep => [("the repo", Repo), ("the registry", Registry)];

    [Fact]
    public void Unset_or_blank_is_no_feed_so_behaviour_is_as_today()
    {
        Assert.Null(NpmFeed.FromSetting(null, Keep));
        Assert.Null(NpmFeed.FromSetting("", Keep));
        Assert.Null(NpmFeed.FromSetting("  ", Keep));
    }

    [Fact]
    public void A_good_file_outside_everything_is_accepted()
    {
        var f = NpmFeed.FromSetting(NpmrcAt(Own, Good), Keep);
        Assert.NotNull(f);
        Assert.Empty(f!.Problems(("the worktree", Path.Combine(_root, "wt"))));
    }

    [Fact]
    public void A_missing_file_is_refused_in_plain_words()
    {
        var e = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(Path.Combine(Own, "nope"), Keep));
        Assert.Contains("does not exist", e.Message);
        Assert.Contains("FACTORY_NPMRC", e.Message);
    }

    [Fact]
    public void A_file_inside_the_repo_the_registry_or_the_worktree_is_refused()
    {
        foreach (var (dir, label) in new[] { (Repo, "the repo"), (Registry, "the registry") })
        {
            var e = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(NpmrcAt(dir, Good), Keep));
            Assert.Contains("is inside " + label, e.Message);
        }
        var sub = Directory.CreateDirectory(Path.Combine(Repo, "deep", "er")).FullName;
        Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(NpmrcAt(sub, Good), Keep));
        var wt = Directory.CreateDirectory(Path.Combine(_root, "wt")).FullName;
        var inWt = new NpmFeed(NpmrcAt(wt, Good), []);
        Assert.Contains(inWt.Problems(("the worktree", wt)), p => p.Contains("is inside the worktree"));
    }

    [Fact]
    public void A_symlink_cannot_hide_the_file_in_either_direction()
    {
        var real = NpmrcAt(Repo, Good);
        var link = Path.Combine(Own, "link-npmrc");
        File.CreateSymbolicLink(link, real);
        var e = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(link, Keep));
        Assert.Contains("resolves to", e.Message);

        var dirLink = Path.Combine(Own, "dirlink");
        Directory.CreateSymbolicLink(dirLink, Repo);
        Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(Path.Combine(dirLink, ".npmrc"), Keep));

        // the repo itself reached through a link: the keep-out is resolved too
        var repoLink = Path.Combine(_root, "repo-link");
        Directory.CreateSymbolicLink(repoLink, Repo);
        Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(real, [("the repo", repoLink)]));
    }

    [Fact]
    public void An_environment_reference_is_refused_and_names_the_variable()
    {
        var p = NpmrcAt(Own, "//pkgs.example.test/npm/:_authToken=${ACME_FEED_TOKEN}\n");
        var e = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(p, Keep));
        Assert.Contains("${ACME_FEED_TOKEN}", e.Message);
    }

    [Fact]
    public void A_registry_that_is_not_https_is_refused_scoped_or_not_and_the_message_carries_no_secret()
    {
        var a = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(NpmrcAt(Own, "registry=http://pkgs.example.test/npm/\n//pkgs.example.test/npm/:_authToken=" + Token + "\n"), Keep));
        Assert.Contains("not https", a.Message);
        var b = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(NpmrcAt(Own, "@acme-test:registry=http://u:" + Token + "@pkgs.example.test/npm/\n", "b"), Keep));
        Assert.Contains("not https", b.Message);
        Assert.DoesNotContain(Token, a.Message + b.Message);
    }

    [Fact]
    public void A_path_with_a_colon_is_refused_because_the_mount_cannot_carry_it()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Own, "a:b")).FullName;
        var e = Assert.Throws<ArgumentException>(() => NpmFeed.FromSetting(NpmrcAt(dir, Good), Keep));
        Assert.Contains("':'", e.Message);
    }

    [Fact]
    public void Redact_removes_every_form_of_the_login()
    {
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("pw-invented-123"));
        var text = "_authToken=" + Token + "\n_password=" + b64 + "\nusername=ann\n_auth=" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("ann:pw-invented-123")) + "\n";
        var secrets = NpmFeed.Secrets(text);
        var output = $"401 using {Token}; again {Uri.EscapeDataString(Token)}; b64 {b64}; plain pw-invented-123; auth {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("ann:pw-invented-123"))}";
        var clean = NpmFeed.Redact(output, secrets);
        foreach (var s in new[] { Token, b64, "pw-invented-123", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("ann:pw-invented-123")) })
            Assert.DoesNotContain(s, clean);
        Assert.Contains("***", clean);
    }

    [Fact]
    public void The_login_hint_is_one_line_for_a_scoped_package_with_401_403_or_404_and_names_the_setting()
    {
        foreach (var code in new[] { "E401", "E403", "E404" })
        {
            var hint = NpmFeed.LoginHint($"npm error code {code}\nnpm error 404 Not Found - GET https://x/@acme-test%2fwidgets", false);
            Assert.NotNull(hint);
            Assert.DoesNotContain('\n', hint);
            Assert.Contains("FACTORY_NPMRC", hint);
        }
        Assert.Null(NpmFeed.LoginHint("npm error code E404\nnpm error 404 Not Found - GET https://registry.npmjs.org/left-pad", false));
        Assert.Null(NpmFeed.LoginHint("npm error code ENOTFOUND for @acme-test/widgets", false));
    }

    [Fact]
    public void The_login_is_only_ever_in_the_npm_restore_containers_mount_never_in_arguments_or_environment()
    {
        var path = NpmrcAt(Own, Good);
        var o = new DockerSandboxOptions(NpmFeed: new NpmFeed(path, []));
        var wt = Path.Combine(_root, "wt");
        var team = DockerSandbox.TeamArgs("t", "1000:1000", wt, o);
        var dotnet = DockerSandbox.RestoreWindowArgs("t-restore", wt, "1000:1000", o, "dotnet restore", withLogin: false);
        var npm = DockerSandbox.RestoreWindowArgs("t-restore-npm", wt, "1000:1000", o, "npm i", withLogin: true);

        Assert.DoesNotContain(team, a => a.Contains(path) || a.Contains(NpmFeed.MountPath));
        Assert.DoesNotContain(dotnet, a => a.Contains(path) || a.Contains(NpmFeed.MountPath));
        Assert.Contains($"{path}:{NpmFeed.MountPath}:ro", npm);
        Assert.DoesNotContain(npm, a => a.Contains(Token));
        Assert.DoesNotContain(npm.Where((_, i) => i > 0 && npm[i - 1] == "-e"), a => a.Contains(Token) || a.Contains("npmrc", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(npm, a => a.StartsWith("/nuget") || a.EndsWith(":/nuget"));
        Assert.Equal("--network none", string.Join(' ', team.SkipWhile(a => a != "--network").Take(2)));
    }

    [Fact]
    public void Start_refuses_a_login_inside_the_worktree_before_any_container_exists()
    {
        var wt = Directory.CreateDirectory(Path.Combine(_root, "wt")).FullName;
        var inside = NpmrcAt(wt, Good);
        var e = Assert.Throws<ArgumentException>(() => DockerSandbox.StartAsync("t", wt, new DockerSandboxOptions(NpmFeed: new NpmFeed(inside, [])), default).GetAwaiter().GetResult());
        Assert.Contains("is inside the worktree", e.Message);
    }

    [Fact]
    public void StripLogin_drops_every_auth_line_keyed_or_not_and_keeps_the_rest()
    {
        var text = "registry=https://pkgs.example.test/npm/\n@acme-test:registry=https://pkgs.example.test/npm/\n"
            + "//pkgs.example.test/npm/:_authToken=${NPM_TOKEN}\n//pkgs.example.test:8443/npm/:_auth=abc\n//h/:_password=abc\n//h/:username=ann\n//h/:email=a@b.test\n"
            + "//h/:always-auth=true\n//h/:certfile=/x\n//h/:keyfile=/y\npassword=pw\n_authToken=raw\nusername=ann\n; comment\nstrict-ssl=true\n";
        var clean = NpmFeed.StripLogin(text);
        foreach (var gone in new[] { "_authToken", "_auth", "_password", "username", "email", "always-auth", "certfile", "keyfile", "password=pw" })
            Assert.DoesNotContain(gone, clean);
        Assert.Contains("registry=https://pkgs.example.test/npm/", clean);
        Assert.Contains("@acme-test:registry=https://pkgs.example.test/npm/", clean);
        Assert.Contains("strict-ssl=true", clean);
        Assert.Contains("; comment", clean);
    }

    [Fact]
    public void A_registry_line_with_a_variable_or_without_https_in_a_repo_npmrc_is_named_with_the_file()
    {
        var withVar = NpmFeed.RegistryProblems("web/.npmrc", "@acme-test:registry=https://${FEED_HOST}/npm/\n");
        Assert.Contains(withVar, p => p.StartsWith("web/.npmrc:") && p.Contains("${FEED_HOST}"));
        Assert.Contains(NpmFeed.RegistryProblems("web/.npmrc", "registry=http://pkgs.example.test/\n"), p => p.StartsWith("web/.npmrc:") && p.Contains("not https"));
        Assert.Empty(NpmFeed.RegistryProblems("web/.npmrc", "registry=https://pkgs.example.test/\n//pkgs.example.test/:_authToken=${NPM_TOKEN}\n"));
    }

    [Fact]
    public void The_repos_npmrc_goes_over_with_a_login_free_copy_only_in_the_npm_container()
    {
        var path = NpmrcAt(Own, Good);
        var o = new DockerSandboxOptions(NpmFeed: new NpmFeed(path, []));
        var wt = Path.Combine(_root, "wt");
        var overlay = new[] { (Path.Combine(_root, "tmp", "0.npmrc"), Path.Combine(wt, "web", ".npmrc")) };
        var npm = DockerSandbox.RestoreWindowArgs("t-restore-npm", wt, "1000:1000", o, "npm i", withLogin: true, overlay);
        Assert.Contains($"{overlay[0].Item1}:{overlay[0].Item2}:ro", npm);
        var dotnet = DockerSandbox.RestoreWindowArgs("t-restore", wt, "1000:1000", o, "dotnet restore", withLogin: false, overlay);
        Assert.DoesNotContain(dotnet, a => a.Contains(".npmrc"));
    }

    [Fact]
    public void A_literal_login_in_a_repo_npmrc_is_a_secret_to_redact_but_a_variable_reference_is_not()
    {
        var text = "//h.example.test/:_authToken=tok-literal-in-repo\n//g.example.test/:_authToken=${NPM_TOKEN}\n";
        Assert.Equal(["tok-literal-in-repo"], NpmFeed.LiteralSecrets(text));
    }
}
