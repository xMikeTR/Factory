using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// The sandbox has its own path for the worktree: identity on Linux, /work on Windows. `C:\` paths are plain strings here, so this runs anywhere.
public class PathMapTests
{
    private const string Win = @"C:\Users\someone\AppData\Local\Temp\wt1";
    private static readonly PathMap OnWindows = new("/work", WindowsHost: true);

    [Fact]
    public void Identity_changes_nothing_either_way()
    {
        Assert.Equal("/home/a/wt/src/x.ts", PathMap.Identity.ToSandbox("/home/a/wt", "/home/a/wt/src/x.ts"));
        Assert.Equal("/home/a/wt/src/x.ts", PathMap.Identity.ToHost("/home/a/wt", "/home/a/wt/src/x.ts"));
        Assert.True(PathMap.Identity.IsIdentity);
    }

    [Fact]
    public void The_default_is_identity_off_Windows_and_work_on_it_and_a_forced_root_wins()
    {
        Assert.True(PathMap.ForHost(false, null).IsIdentity);
        Assert.Equal(new PathMap("/work", true), PathMap.ForHost(true, null));
        Assert.Equal(new PathMap("/work", false), PathMap.ForHost(false, "/work"));
        Assert.True(PathMap.ForHost(false, "").IsIdentity);
    }

    [Fact]
    public void A_Windows_worktree_and_what_is_under_it_become_work_paths()
    {
        Assert.Equal("/work", OnWindows.ToSandbox(Win, Win));
        Assert.Equal("/work/ui-contract/previews/a.png", OnWindows.ToSandbox(Win, Win + @"\ui-contract\previews\a.png"));
        Assert.Equal("/work/ui-contract/previews/a.png", OnWindows.ToSandbox(Win, Win + "/ui-contract/previews/a.png"));
    }

    [Fact]
    public void Windows_paths_compare_without_case_but_a_sibling_with_the_same_start_is_not_inside()
    {
        Assert.Equal("/work/a", OnWindows.ToSandbox(Win, Win.ToUpperInvariant() + @"\a"));
        Assert.Equal(Win + "2" + @"\a", OnWindows.ToSandbox(Win, Win + "2" + @"\a"));
        Assert.Equal(@"D:\other", OnWindows.ToSandbox(Win, @"D:\other"));
    }

    [Fact]
    public void A_path_a_tool_printed_comes_back_as_a_Windows_path()
    {
        Assert.Equal(Win, OnWindows.ToHost(Win, "/work"));
        Assert.Equal(Win + @"\.vitest\json\output.json", OnWindows.ToHost(Win, "/work/.vitest/json/output.json"));
        Assert.Equal("/tmp/x", OnWindows.ToHost(Win, "/tmp/x"));
        Assert.Equal("/workshop/x", OnWindows.ToHost(Win, "/workshop/x"));
        Assert.Equal("/work/../etc/passwd", OnWindows.ToHost(Win, "/work/../etc/passwd"));
    }

    [Fact]
    public void A_forced_root_on_Linux_maps_with_slashes_and_case_kept()
    {
        var m = new PathMap("/work");
        Assert.Equal("/work/a/b", m.ToSandbox("/tmp/Wt", "/tmp/Wt/a/b"));
        Assert.Equal("/tmp/wt/a/b", m.ToSandbox("/tmp/Wt", "/tmp/wt/a/b"));
        Assert.Equal("/tmp/Wt/a/b", m.ToHost("/tmp/Wt", "/work/a/b"));
    }
}

public class ContainerUserTests
{
    private static Task<string> Id(string flag) => Task.FromResult(flag == "-u" ? "1001" : "1002");

    [Fact]
    public async Task Linux_uses_the_host_ids_and_Windows_root()
    {
        Assert.Equal("1001:1002", await ContainerUsers.ResolveAsync(null, false, Id));
        Assert.Equal("0:0", await ContainerUsers.ResolveAsync(null, true, _ => throw new InvalidOperationException("id does not exist on Windows")));
    }

    [Fact]
    public async Task A_configured_value_wins_on_both()
    {
        Assert.Equal("1000:1000", await ContainerUsers.ResolveAsync("1000:1000", true, Id));
        Assert.Equal("keep-id", await ContainerUsers.ResolveAsync("keep-id", false, Id));
    }

    [Theory]
    [InlineData("root")]
    [InlineData("0:0; rm -rf /")]
    [InlineData("1000")]
    public async Task Anything_else_is_refused_with_the_accepted_forms(string bad)
    {
        var e = await Assert.ThrowsAsync<ArgumentException>(() => ContainerUsers.ResolveAsync(bad, false, Id));
        Assert.Contains("uid:gid", e.Message);
    }

    [Fact]
    public void Keep_id_is_a_userns_flag_and_a_user_is_a_user_flag()
    {
        Assert.Equal(["--userns", "keep-id"], ContainerUsers.Args("keep-id"));
        Assert.Equal(["--user", "0:0"], ContainerUsers.Args("0:0"));
    }
}

/// The docker run arguments for a Windows host: C:\ paths in the mounts, /work in -w, no secrets.
public class DockerArgsOnWindowsTests
{
    private const string Wt = @"C:\Users\someone\AppData\Local\Temp\wt1";
    private static readonly DockerSandboxOptions Win = new(Paths: new PathMap("/work", true), NuGetCache: @"C:\Users\someone\.cache\factory-s2\nuget");

    [Fact]
    public void The_team_container_mounts_the_Windows_folder_at_work_with_no_network()
    {
        var a = DockerSandbox.TeamArgs("t", "0:0", Wt, Win);
        Assert.Contains($@"{Wt}:/work", a);
        Assert.Equal("/work", a[a.ToList().IndexOf("-w") + 1]);
        Assert.Equal("--network none", string.Join(' ', a.SkipWhile(x => x != "--network").Take(2)));
        Assert.Equal("--cap-drop ALL", string.Join(' ', a.SkipWhile(x => x != "--cap-drop").Take(2)));
        Assert.Equal("--user 0:0", string.Join(' ', a.SkipWhile(x => x != "--user").Take(2)));
        Assert.Contains(@"C:\Users\someone\.cache\factory-s2\nuget:/nuget:ro", a);
        Assert.DoesNotContain(a, x => x.Contains(Wt + ":" + Wt));
    }

    [Fact]
    public void The_team_container_gets_the_NuGet_cache_read_only_and_the_restore_window_read_write()
    {
        var o = new DockerSandboxOptions(NuGetCache: "/cache/nuget", Paths: PathMap.Identity);
        var team = DockerSandbox.TeamArgs("t", "1000:1000", "/tmp/wt", o);
        var restore = DockerSandbox.RestoreWindowArgs("t-restore", "/tmp/wt", "1000:1000", o, "dotnet restore", withLogin: false);
        Assert.Contains("/cache/nuget:/nuget:ro", team);
        Assert.DoesNotContain("/cache/nuget:/nuget", team);
        Assert.Contains("/cache/nuget:/nuget", restore);
    }

    [Fact]
    public void Keep_id_replaces_the_user_flag()
    {
        var a = DockerSandbox.TeamArgs("t", "keep-id", Wt, Win);
        Assert.DoesNotContain("--user", a);
        Assert.Equal("--userns keep-id", string.Join(' ', a.SkipWhile(x => x != "--userns").Take(2)));
    }

    [Fact]
    public void The_npm_restore_container_gets_the_login_and_the_overlays_at_work_paths_and_only_there()
    {
        var login = "/home/someone/.npmrc"; // GetFullPath of a C:\ path is Windows-only; a Windows login path is mounted as given
        var o = Win with { NpmFeed = new NpmFeed(login, []) };
        var overlay = new[] { (@"C:\Users\someone\AppData\Local\Temp\factory-npmrc-x\0.npmrc", "/work/web/.npmrc") };
        var npm = DockerSandbox.RestoreWindowArgs("t-restore-npm", Wt, "0:0", o, "npm i", withLogin: true, overlay);
        var dotnet = DockerSandbox.RestoreWindowArgs("t-restore", Wt, "0:0", o, "dotnet restore", withLogin: false);

        Assert.Contains($"{login}:{NpmFeed.MountPath}:ro", npm);
        Assert.Contains(@"C:\Users\someone\AppData\Local\Temp\factory-npmrc-x\0.npmrc:/work/web/.npmrc:ro", npm);
        Assert.Contains($@"{Wt}:/work", npm);
        Assert.DoesNotContain(dotnet, a => a.Contains(".npmrc"));
        Assert.Equal("--network bridge", string.Join(' ', npm.SkipWhile(x => x != "--network").Take(2)));
    }

    [Fact]
    public void The_engine_gets_the_Windows_variables_it_needs_and_no_secret()
    {
        var host = new Dictionary<string, string>
        {
            ["PATH"] = @"C:\Windows", ["USERPROFILE"] = @"C:\Users\someone", ["APPDATA"] = @"C:\Users\someone\AppData\Roaming",
            ["LOCALAPPDATA"] = @"C:\Users\someone\AppData\Local", ["SystemRoot"] = @"C:\Windows",
            ["FACTORY_GATEWAY_KEY"] = "canary-key", ["ANTHROPIC_API_KEY"] = "canary-key2", ["GH_TOKEN"] = "canary-gh", ["FACTORY_NPMRC"] = @"C:\x\.npmrc",
        };
        var env = DockerSandbox.DockerCliEnv(n => host.GetValueOrDefault(n));
        foreach (var n in new[] { "PATH", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "SystemRoot" }) Assert.True(env.ContainsKey(n), n);
        Assert.DoesNotContain(env.Values, v => v.StartsWith("canary") || v.Contains(".npmrc"));
    }

    [Fact]
    public void On_Linux_by_default_nothing_changes_the_worktree_is_mounted_at_its_own_path()
    {
        var a = DockerSandbox.TeamArgs("t", "1000:1000", "/tmp/wt", new DockerSandboxOptions(Paths: PathMap.Identity));
        Assert.Contains("/tmp/wt:/tmp/wt", a);
        Assert.Equal("/tmp/wt", a[a.ToList().IndexOf("-w") + 1]);
        Assert.Equal("--user 1000:1000", string.Join(' ', a.SkipWhile(x => x != "--user").Take(2)));
    }
}
