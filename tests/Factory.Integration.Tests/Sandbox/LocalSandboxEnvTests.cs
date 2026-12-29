using Factory.Harness;
using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// What the local sandbox lets a command see of the host environment: the toolchain, the proxy and CA variables, never a secret.
public class LocalSandboxEnvTests
{
    private static readonly Dictionary<string, string> Host = new(StringComparer.Ordinal)
    {
        ["PATH"] = "/bin", ["HOME"] = "/home/x",
        ["SystemRoot"] = @"C:\Windows", ["USERPROFILE"] = @"C:\Users\x", ["APPDATA"] = "a", ["LOCALAPPDATA"] = "l", ["TEMP"] = "t", ["TMP"] = "t",
        ["ProgramFiles"] = "p", ["ProgramFiles(x86)"] = "p86", ["ProgramData"] = "pd", ["ComSpec"] = "cmd.exe", ["PATHEXT"] = ".EXE", ["windir"] = @"C:\Windows",
        ["HTTP_PROXY"] = "http://u:pw@proxy:8080", ["https_proxy"] = "http://proxy:8080", ["NO_PROXY"] = "localhost",
        ["NODE_EXTRA_CA_CERTS"] = "/ca.pem", ["SSL_CERT_FILE"] = "/ca.pem", ["REQUESTS_CA_BUNDLE"] = "/ca.pem", ["PIP_CERT"] = "/ca.pem",
        ["FACTORY_SANDBOX"] = "local", ["ANTHROPIC_API_KEY"] = "sk-secret", ["GITHUB_TOKEN"] = "ghp_secret", ["UNRELATED"] = "x",
    };

    private static Dictionary<string, string> Scrub(bool windows) =>
        LocalSandbox.ScrubbedEnv(new Dictionary<string, string>(), n => Host.GetValueOrDefault(n), windows);

    [Fact]
    public void The_proxy_and_CA_variables_reach_the_command_on_every_OS()
    {
        foreach (var windows in new[] { false, true })
        {
            var env = Scrub(windows);
            foreach (var n in new[] { "HTTP_PROXY", "https_proxy", "NO_PROXY", "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "PIP_CERT" })
                Assert.True(env.ContainsKey(n), $"{n} (windows={windows})");
        }
        Assert.Equal("http://u:pw@proxy:8080", Scrub(false)["HTTP_PROXY"]);
    }

    [Fact]
    public void The_Windows_system_variables_are_passed_on_Windows_only()
    {
        var win = Scrub(true);
        foreach (var n in LocalSandbox.WindowsPassThrough) Assert.True(win.ContainsKey(n), n);
        var unix = Scrub(false);
        foreach (var n in new[] { "SystemRoot", "USERPROFILE", "ProgramFiles(x86)", "ComSpec", "PATHEXT" }) Assert.False(unix.ContainsKey(n), n);
    }

    [Fact]
    public void Secrets_and_unlisted_variables_are_dropped_everywhere()
    {
        foreach (var windows in new[] { false, true })
        {
            var env = Scrub(windows);
            Assert.DoesNotContain(env.Keys, k => k.StartsWith("FACTORY_", StringComparison.OrdinalIgnoreCase) || k.EndsWith("_KEY", StringComparison.Ordinal) || k.EndsWith("_TOKEN", StringComparison.Ordinal));
            Assert.False(env.ContainsKey("UNRELATED"));
        }
    }

    [Fact]
    public void No_listed_name_is_itself_a_secret_name()
    {
        foreach (var n in LocalSandbox.PassThrough.Concat(LocalSandbox.WindowsPassThrough))
            Assert.False(n.StartsWith("FACTORY_", StringComparison.OrdinalIgnoreCase) || n.EndsWith("_KEY", StringComparison.Ordinal) || n.EndsWith("_TOKEN", StringComparison.Ordinal), n);
    }

    [Fact]
    public void The_callers_own_env_is_added_on_top()
    {
        var env = LocalSandbox.ScrubbedEnv(new Dictionary<string, string> { ["FACTORY_X"] = "1" }, n => Host.GetValueOrDefault(n), false);
        Assert.Equal("1", env["FACTORY_X"]);
    }

    [Fact]
    public void A_missing_shell_message_names_Git_Bash_and_FACTORY_SHELL()
    {
        var m = ProcessRunner.ShellMissingMessage("bash");
        Assert.Contains("Git for Windows", m);
        Assert.Contains("FACTORY_SHELL", m);
    }

    [Fact]
    public async Task On_Windows_a_command_runs_with_the_system_variables_it_needs()
    {
        if (!OperatingSystem.IsWindows()) return;
        var r = await new LocalSandbox().RunAsync("echo $SYSTEMROOT", Path.GetTempPath(), TimeSpan.FromSeconds(30), new Dictionary<string, string>(), default);
        Assert.True(r.Succeeded, r.Output);
        Assert.False(string.IsNullOrWhiteSpace(r.Output));
    }
}
