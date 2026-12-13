#pragma warning disable CA1416
using Factory.Harness;
using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// With a private npm feed the restore plan accepts a .npmrc only as HEAD has it, and a lockfile entry only from npmjs.org or a registry HEAD's
/// .npmrc or the person's npmrc names. Hosts and tokens are invented.
public class RestoreGateFeedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("s2-feedgate-").FullName;
    private readonly string _own = Directory.CreateTempSubdirectory("s2-feedown-").FullName;
    private const string Token = "tok-invented-0123456789";
    private const string FeedUrl = "https://pkgs.example.test/npm/";
    private const string Pkg = """{ "name": "web", "dependencies": { "@acme-test/widgets": "^1.0.0" } }""";

    private static string Lock(string resolved, string name = "@acme-test/widgets") =>
        "{ \"lockfileVersion\": 3, \"packages\": { \"\": { \"name\": \"web\" }, \"node_modules/" + name + "\": { \"version\": \"1.0.0\", \"resolved\": \"" + resolved + "\" } } }";

    private NpmFeed Feed(string text = "@acme-test:registry=" + FeedUrl + "\n//pkgs.example.test/npm/:_authToken=" + Token + "\n")
    {
        var p = Path.Combine(_own, "npmrc");
        File.WriteAllText(p, text);
        return new NpmFeed(p, []);
    }

    public RestoreGateFeedTests()
    {
        Write("web/package.json", Pkg);
        Write("web/package-lock.json", Lock("https://registry.npmjs.org/@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Git("init", "-q");
        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
    }

    public void Dispose() { Directory.Delete(_dir, true); Directory.Delete(_own, true); }

    private void Write(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private void Commit(string msg = "c") { Git("add", "-A"); Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", msg); }

    private void Git(params string[] args)
    {
        if (ProcessRunner.RunAsync("git", args, _dir, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult().ExitCode != 0) throw new InvalidOperationException("git " + string.Join(' ', args));
    }

    [Fact]
    public async Task No_feed_still_refuses_any_npmrc_even_unchanged()
    {
        Write("web/.npmrc", "registry=https://registry.npmjs.org/\n");
        Commit();
        var plan = await RestoreGate.PlanAsync(_dir, default);
        Assert.Contains(plan.Refusals, r => r.StartsWith("web/.npmrc:"));
    }

    [Theory]
    [InlineData("web/.npmrc")]
    [InlineData(".npmrc")]
    [InlineData("web/sub/.npmrc")]
    public async Task A_task_that_adds_an_npmrc_at_any_level_is_refused_with_a_feed(string where)
    {
        Write(where, "@acme-test:registry=https://evil.example.test/\n");
        var plan = await RestoreGate.PlanAsync(_dir, default, Feed());
        Assert.Contains(plan.Refusals, r => r.StartsWith(where + ":"));
    }

    [Fact]
    public async Task A_task_that_edits_deletes_or_symlinks_headss_npmrc_is_refused_and_unchanged_is_accepted()
    {
        Write("web/.npmrc", "@acme-test:registry=" + FeedUrl + "\n");
        Commit();
        Assert.Empty((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals);

        Write("web/.npmrc", "@acme-test:registry=https://evil.example.test/\n");
        Assert.Contains((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals, r => r.StartsWith("web/.npmrc:"));

        File.Delete(Path.Combine(_dir, "web/.npmrc"));
        Assert.Contains((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals, r => r.StartsWith("web/.npmrc:") && r.Contains("deleted"));

        File.CreateSymbolicLink(Path.Combine(_dir, "web/.npmrc"), Path.Combine(_own, "npmrc"));
        Assert.Contains((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals, r => r.StartsWith("web/.npmrc:"));
    }

    [Fact]
    public async Task A_new_lockfile_entry_may_resolve_from_the_named_feed_but_not_from_another_host()
    {
        Write("web/package-lock.json", Lock(FeedUrl + "@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Assert.Empty((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals);

        Write("web/package-lock.json", Lock("https://evil.example.test/npm/@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Assert.NotEmpty((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals);

        Write("web/package-lock.json", Lock("https://pkgs.example.test/npm-evil/@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Assert.NotEmpty((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals);
    }

    [Fact]
    public async Task Without_a_feed_the_named_registry_is_not_trusted()
    {
        Write("web/package-lock.json", Lock(FeedUrl + "@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Assert.NotEmpty((await RestoreGate.PlanAsync(_dir, default)).Refusals);
    }

    [Fact]
    public async Task A_scoped_package_whose_scope_has_a_registry_may_not_resolve_from_npmjs()
    {
        Write("web/package-lock.json", Lock("https://registry.npmjs.org/@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Assert.Empty((await RestoreGate.PlanAsync(_dir, default)).Refusals); // today: allowed, and unchanged here
        Write("web/package.json", Pkg.Replace("^1.0.0", "^1.0.1"));
        Write("web/package-lock.json", Lock("https://registry.npmjs.org/@acme-test/widgets/-/widgets-1.0.1.tgz").Replace("\"1.0.0\"", "\"1.0.1\""));
        var plan = await RestoreGate.PlanAsync(_dir, default, Feed());
        Assert.NotEmpty(plan.Refusals);
    }

    [Fact]
    public async Task HEADs_npmrc_registry_counts_even_when_the_person_names_none()
    {
        Write("web/.npmrc", "@acme-test:registry=https://pkgs.other.example.test/npm/\n");
        Commit();
        Write("web/package-lock.json", Lock("https://pkgs.other.example.test/npm/@acme-test/widgets/-/widgets-1.0.0.tgz"));
        Assert.Empty((await RestoreGate.PlanAsync(_dir, default, Feed("//pkgs.example.test/npm/:_authToken=" + Token + "\n"))).Refusals);
    }

    [Fact]
    public void The_login_command_reads_the_login_as_the_user_config_over_the_images_global_one()
    {
        var plain = RestoreGate.NpmCommand(["web"]);
        var login = RestoreGate.NpmCommand(["web"], login: true);
        Assert.Contains("--userconfig /etc/factory/npmrc", plain);
        Assert.DoesNotContain("/run/factory/npmrc", plain);
        Assert.Contains("--globalconfig /etc/factory/npmrc --userconfig /run/factory/npmrc", login);
        Assert.Contains("--ignore-scripts", login);
    }

    [Fact]
    public async Task HEADs_npmrc_with_a_variable_in_a_login_line_is_fine_but_in_a_registry_line_or_with_http_it_is_refused_naming_it()
    {
        Write("web/.npmrc", "@acme-test:registry=" + FeedUrl + "\n//pkgs.example.test/npm/:_authToken=${NPM_TOKEN}\n");
        Commit();
        Assert.Empty((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals);

        Write("web/.npmrc", "@acme-test:registry=https://${FEED_HOST}/npm/\n");
        Commit();
        Assert.Contains((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals, r => r.StartsWith("web/.npmrc:") && r.Contains("${FEED_HOST}"));

        Write("web/.npmrc", "registry=http://pkgs.example.test/npm/\n");
        Commit();
        Assert.Contains((await RestoreGate.PlanAsync(_dir, default, Feed())).Refusals, r => r.StartsWith("web/.npmrc:") && r.Contains("not https"));
    }

    [Fact]
    public async Task The_head_npmrcs_the_restore_would_read_are_found_in_the_dir_and_its_parents_from_HEAD()
    {
        Write(".npmrc", "registry=https://pkgs.example.test/\n");
        Write("web/.npmrc", "@acme-test:registry=" + FeedUrl + "\n");
        Commit();
        File.WriteAllText(Path.Combine(_dir, "web/.npmrc"), "tampered");
        var found = await RestoreGate.HeadNpmrcsAsync(_dir, ["web"], default);
        Assert.Equal([".npmrc", "web/.npmrc"], found.Select(f => f.Path).Order().ToArray());
        Assert.DoesNotContain(found, f => f.Text.Contains("tampered"));
    }

    // Symlinked restore inputs: the plan reads files host-side, so a link out of the worktree must be refused before any read.
    private string Outside(string text)
    {
        var f = Path.Combine(_own, "secret.txt");
        File.WriteAllText(f, text);
        return f;
    }

    [Fact]
    public async Task A_symlinked_package_json_pointing_outside_is_refused_without_reading_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Outside("TOP-SECRET-CONTENT");
        File.Delete(Path.Combine(_dir, "web/package.json"));
        File.CreateSymbolicLink(Path.Combine(_dir, "web/package.json"), target);
        foreach (var feed in new NpmFeed?[] { null, Feed() })
        {
            var plan = await RestoreGate.PlanAsync(_dir, default, feed);
            Assert.Contains(plan.Refusals, r => r.StartsWith("web/package.json:") && r.Contains("link"));
            Assert.DoesNotContain(plan.Refusals, r => r.Contains("TOP-SECRET") || r.Contains("invalid"));
            Assert.DoesNotContain("web", plan.NpmDirs);
        }
    }

    [Fact]
    public async Task A_symlinked_lockfile_pointing_outside_is_refused()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Outside("TOP-SECRET-CONTENT");
        File.Delete(Path.Combine(_dir, "web/package-lock.json"));
        File.CreateSymbolicLink(Path.Combine(_dir, "web/package-lock.json"), target);
        var plan = await RestoreGate.PlanAsync(_dir, default);
        Assert.Contains(plan.Refusals, r => r.StartsWith("web/package-lock.json:"));
        Assert.Empty(plan.NpmDirs);
        Assert.Empty(await RestoreGate.SkippedInstallScriptsAsync(_dir, ["web"], [], default));
    }

    [Fact]
    public async Task A_symlinked_directory_pointing_outside_is_not_walked()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(Path.Combine(_own, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(outside, "package.json"), "TOP-SECRET-CONTENT");
        File.WriteAllText(Path.Combine(outside, "x.csproj"), "TOP-SECRET-CONTENT");
        File.CreateSymbolicLink(Path.Combine(_dir, "linked"), outside);
        var plan = await RestoreGate.PlanAsync(_dir, default);
        Assert.Contains(plan.Refusals, r => r.StartsWith("linked:") && r.Contains("outside"));
        Assert.DoesNotContain(plan.Refusals, r => r.Contains("TOP-SECRET"));
        Assert.Empty(plan.Projects);
        Assert.DoesNotContain("linked", plan.NpmDirs);
    }

    [Fact]
    public async Task A_symlink_HEAD_tracks_unchanged_and_inside_the_worktree_is_kept()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("web/real.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.CreateSymbolicLink(Path.Combine(_dir, "web/alias.csproj"), "real.csproj");
        Commit();
        var plan = await RestoreGate.PlanAsync(_dir, default);
        Assert.DoesNotContain(plan.Refusals, r => r.StartsWith("web/alias.csproj:"));
        Assert.Contains("web/alias.csproj", plan.Projects);
    }

    [Fact]
    public async Task A_new_symlink_inside_the_worktree_is_still_refused()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("web/real.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Commit();
        File.CreateSymbolicLink(Path.Combine(_dir, "web/alias.csproj"), "real.csproj");
        var plan = await RestoreGate.PlanAsync(_dir, default);
        Assert.Contains(plan.Refusals, r => r.StartsWith("web/alias.csproj:") && r.Contains("link"));
    }
}
