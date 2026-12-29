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
            foreach (var n in new[] { "https_proxy", "NO_PROXY", "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "PIP_CERT" })
                Assert.True(env.ContainsKey(n), $"{n} (windows={windows})");
        }
        Assert.Equal("http://proxy:8080", Scrub(false)["https_proxy"]);
    }

    [Fact]
    public void A_proxy_with_credentials_is_dropped_and_the_warning_never_holds_the_value()
    {
        var warnings = new List<string>();
        var env = LocalSandbox.ScrubbedEnv(new Dictionary<string, string>(), n => Host.GetValueOrDefault(n), false, n => warnings.Add(LocalSandbox.CredentialProxyWarning(n)));
        Assert.False(env.ContainsKey("HTTP_PROXY"));
        Assert.True(env.ContainsKey("https_proxy"));
        var w = Assert.Single(warnings);
        Assert.Contains("HTTP_PROXY", w);
        Assert.DoesNotContain("pw", w);
        Assert.DoesNotContain("u:pw@proxy", w);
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
    public void Only_a_missing_shell_gets_the_Git_Bash_hint()
    {
        Assert.True(ProcessRunner.IsShellNotFound(new System.ComponentModel.Win32Exception(2), "bash"));
        Assert.True(ProcessRunner.IsShellNotFound(new System.ComponentModel.Win32Exception(2), "/no/such/dir/bash"));
        Assert.False(ProcessRunner.IsShellNotFound(new System.ComponentModel.Win32Exception(5), "bash"));
        Assert.False(ProcessRunner.IsShellNotFound(new System.ComponentModel.Win32Exception(267), "bash"));
        Assert.False(ProcessRunner.IsShellNotFound(new System.ComponentModel.Win32Exception(2), "bash", "/no/such/workdir"));
        Assert.True(ProcessRunner.IsShellNotFound(new System.ComponentModel.Win32Exception(2), "bash", ""));
    }

    [Fact]
    public async Task A_missing_working_directory_keeps_its_own_error_not_the_Git_Bash_hint()
    {
        var missing = Path.Combine(Path.GetTempPath(), "factory-no-such-dir-" + Guid.NewGuid().ToString("N"));
        var e = await Record.ExceptionAsync(() => ProcessRunner.ShellAsync("true", missing, TimeSpan.FromSeconds(10)));
        Assert.NotNull(e);
        Assert.DoesNotContain("Git for Windows", e!.Message);
    }

    [Theory]
    [InlineData("//u:pw@proxy:8080")]
    [InlineData("u:pw@proxy:8080")]
    [InlineData("http://u:pw@proxy:8080")]
    public void Every_form_of_a_proxy_with_credentials_is_dropped(string value)
    {
        var env = LocalSandbox.ScrubbedEnv(new Dictionary<string, string>(), n => n == "HTTPS_PROXY" ? value : null, false);
        Assert.False(env.ContainsKey("HTTPS_PROXY"));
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
