#pragma warning disable CA1416 // file modes: these tests run on Linux/macOS
using System.Diagnostics;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// Runs scripts/install.sh for real into a temp bin dir.
public class InstallScriptTests : IDisposable
{
    private readonly string _bin = Directory.CreateTempSubdirectory("install-bin").FullName;
    public void Dispose() => Directory.Delete(_bin, true);

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "scripts", "install.sh"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("scripts/install.sh not found above the test output");
    }

    private (int Code, string Out) Run(params string[] extra)
    {
        var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(Path.Combine(RepoRoot(), "scripts", "install.sh"));
        psi.ArgumentList.Add("--bin-dir");
        psi.ArgumentList.Add(_bin);
        foreach (var e in extra) psi.ArgumentList.Add(e);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, o);
    }

    [Fact]
    public void It_writes_an_executable_wrapper_that_runs_this_clone_and_is_idempotent()
    {
        var first = Run();
        Assert.Equal(0, first.Code);
        var wrapper = Path.Combine(_bin, "factory-s2");
        Assert.Contains($"exec dotnet run --project {Path.Combine(RepoRoot(), "src", "Factory.S2")} -- \"$@\"", File.ReadAllText(wrapper));
        Assert.True(File.GetUnixFileMode(wrapper).HasFlag(UnixFileMode.UserExecute));
        Assert.Contains("export PATH=", first.Out);
        Assert.Contains("factory setup", first.Out);
        var shortName = Path.Combine(_bin, "factory");
        Assert.Equal(File.ReadAllText(wrapper), File.ReadAllText(shortName));
        Assert.True(File.GetUnixFileMode(shortName).HasFlag(UnixFileMode.UserExecute));

        var second = Run();
        Assert.Equal(0, second.Code);
        Assert.Contains("replacing existing", second.Out);
    }
}
