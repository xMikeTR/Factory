using Factory.Harness;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// `factory-s2 check --repo` warns before a run when the repo has its own .npmrc and the docker sandbox would refuse it.
public class RepoNpmrcCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("s2-npmrccheck-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private async Task Git(params string[] a) => Assert.Equal(0, (await ProcessRunner.RunAsync("git", a, _dir, TimeSpan.FromSeconds(30))).ExitCode);

    private async Task Repo(bool withNpmrc)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "web"));
        File.WriteAllText(Path.Combine(_dir, "web", "package.json"), "{}");
        if (withNpmrc) File.WriteAllText(Path.Combine(_dir, "web", ".npmrc"), "registry=https://pkgs.example.test/\n");
        await Git("init", "-q");
        await Git("add", "-A");
        await Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "i");
    }

    [Fact]
    public async Task A_repo_npmrc_without_the_setting_is_a_warning_that_names_the_setting()
    {
        await Repo(true);
        var w = await HandoverChecks.RepoNpmrcAsync(_dir, new Dictionary<string, string>(), default);
        Assert.NotNull(w);
        Assert.Contains("web/.npmrc", w!.Message);
        Assert.Contains("FACTORY_NPMRC", w.Fix);
    }

    [Fact]
    public async Task No_warning_with_the_setting_without_an_npmrc_or_with_the_local_sandbox()
    {
        await Repo(true);
        Assert.Null(await HandoverChecks.RepoNpmrcAsync(_dir, new Dictionary<string, string> { ["FACTORY_NPMRC"] = "/x" }, default));
        Assert.Null(await HandoverChecks.RepoNpmrcAsync(_dir, new Dictionary<string, string> { ["FACTORY_SANDBOX"] = "local" }, default));
        File.Delete(Path.Combine(_dir, "web", ".npmrc"));
        await Git("add", "-A");
        await Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "d");
        Assert.Null(await HandoverChecks.RepoNpmrcAsync(_dir, new Dictionary<string, string>(), default));
    }
}
