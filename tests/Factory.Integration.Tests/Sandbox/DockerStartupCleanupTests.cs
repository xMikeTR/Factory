using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// A start that fails before the container exists must report its own error, not a cleanup failure for a container that was never made.
[Collection(Support.ProcessEnvCollection.Name)]
public class DockerStartupCleanupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("docker-cleanup-").FullName;
    private readonly string? _oldEngine = Environment.GetEnvironmentVariable("FACTORY_CONTAINER_ENGINE");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", _oldEngine);
        Directory.Delete(_dir, true);
        GC.SuppressFinalize(this);
    }

    private string FakeEngine(string removeOutput, int removeExit)
    {
        var path = Path.Combine(_dir, "engine.sh");
        File.WriteAllText(path, $"#!/bin/bash\ncase \"$1\" in\n  run) echo 'run exploded' >&2; exit 1;;\n  rm) echo '{removeOutput}' >&2; exit {removeExit};;\nesac\nexit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", path);
        return path;
    }

    private Task<DockerSandbox> StartAsync() => DockerSandbox.StartAsync("t", _dir,
        new DockerSandboxOptions(NuGetCache: Path.Combine(_dir, "nuget"), RestoreOnStart: false, ContainerUser: "1000:1000"), default, requireCleanup: true);

    [Fact]
    public async Task A_missing_container_does_not_replace_the_start_error()
    {
        if (!OperatingSystem.IsLinux()) return;
        FakeEngine("Error: No such container: x", 1);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(StartAsync);

        Assert.Contains("run exploded", e.Message);
        Assert.DoesNotContain("Could not confirm cleanup", e.Message);
    }

    [Fact]
    public async Task A_real_removal_failure_is_still_reported()
    {
        if (!OperatingSystem.IsLinux()) return;
        FakeEngine("Cannot connect to the daemon", 1);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(StartAsync);

        Assert.Contains("Could not confirm cleanup", e.Message);
    }

    [Fact]
    public async Task An_unconfirmed_restore_container_removal_fails_a_cleanup_required_start()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Path.Combine(_dir, "app.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        var path = Path.Combine(_dir, "engine.sh");
        // The team container and the restore run succeed; removing the restore container does not.
        File.WriteAllText(path, "#!/bin/bash\ncase \"$1\" in\n  rm) case \"$*\" in *-restore*) echo 'Cannot connect to the daemon' >&2; exit 1;; esac;;\nesac\nexit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", path);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DockerSandbox.StartAsync("t", _dir,
            new DockerSandboxOptions(NuGetCache: Path.Combine(_dir, "nuget"), RestoreOnStart: true, ContainerUser: "1000:1000"), default, requireCleanup: true));

        Assert.Contains("restore container", e.InnerException?.Message);
    }

    [Fact]
    public async Task An_unconfirmed_dotnet_restore_removal_stops_before_the_npm_login_container()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Path.Combine(_dir, "app.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Directory.CreateDirectory(Path.Combine(_dir, "web"));
        File.WriteAllText(Path.Combine(_dir, "web", "package.json"), "{\"name\":\"web\",\"version\":\"1.0.0\"}");
        File.WriteAllText(Path.Combine(_dir, "web", "package-lock.json"), "{\"name\":\"web\",\"lockfileVersion\":3,\"packages\":{}}");
        foreach (var args in new[] { new[] { "init", "-q" }, new[] { "add", "-A" }, new[] { "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "x" } })
            await Factory.Harness.ProcessRunner.RunAsync("git", args, _dir, TimeSpan.FromSeconds(30));
        var npmrc = Path.Combine(_dir, "..", Path.GetFileName(_dir) + "-npmrc");
        File.WriteAllText(npmrc, "registry=https://registry.example.test/\n");
        File.SetUnixFileMode(npmrc, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var log = Path.Combine(_dir, "..", Path.GetFileName(_dir) + "-engine.log");
        var path = Path.Combine(_dir, "engine.sh");
        File.WriteAllText(path, $"#!/bin/bash\necho \"$*\" >> '{log}'\ncase \"$1\" in\n  rm) case \"$*\" in *-restore*) echo 'Cannot connect to the daemon' >&2; exit 1;; esac;;\nesac\nexit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("FACTORY_CONTAINER_ENGINE", path);
        try
        {
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DockerSandbox.StartAsync("t", _dir,
                new DockerSandboxOptions(NpmFeed: new NpmFeed(npmrc, []), NuGetCache: Path.Combine(_dir, "nuget"), RestoreOnStart: true, ContainerUser: "1000:1000"), default, requireCleanup: true));

            Assert.Contains("restore container", e.InnerException?.Message);
            var runs = File.ReadAllLines(log).Where(l => l.StartsWith("run ", StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain(runs, l => l.Contains("-restore-npm"));
        }
        finally { File.Delete(npmrc); File.Delete(log); }
    }
}
