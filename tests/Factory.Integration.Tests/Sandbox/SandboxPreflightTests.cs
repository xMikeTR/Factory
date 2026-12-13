using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// The docker sandbox's preconditions, with the OS and the PATH injected: a plain line and the fix before anything starts.
public class SandboxPreflightTests
{
    private static readonly string[] Docker = ["docker"];
    private static readonly string[] Local = ["local"];
    private static readonly string[] Both = ["docker", "local"];

    [Fact]
    public void A_missing_podman_names_the_two_fixes_in_one_line_each()
    {
        var p = SandboxPreflight.Problem(Docker, false, false, _ => false, "podman");
        Assert.NotNull(p);
        Assert.Contains("podman is not on the PATH", p!.What);
        Assert.DoesNotContain('\n', p.What);
        Assert.Contains("factory-s2 config set FACTORY_CONTAINER_ENGINE docker", p.ToString());
        Assert.Contains("install podman", p.ToString());
    }

    [Fact]
    public void A_missing_docker_says_install_it()
    {
        var p = SandboxPreflight.Problem(Docker, false, false, _ => false, "docker");
        Assert.Contains("install docker", p!.ToString());
    }

    [Fact]
    public void An_engine_on_the_PATH_on_Linux_is_fine_which_is_the_default_unchanged()
    {
        Assert.Null(SandboxPreflight.Problem(Docker, false, false, n => n == "podman", "podman"));
        Assert.Null(SandboxPreflight.Problem(Docker, false, false, n => n == "docker", "docker"));
    }

    [Fact]
    public void Native_Windows_with_docker_needs_WSL_even_when_the_engine_exists()
    {
        var p = SandboxPreflight.Problem(Docker, false, true, _ => true, "docker");
        Assert.Contains("needs WSL", p!.What);
    }

    [Fact]
    public void The_local_sandbox_has_no_preconditions_on_any_OS()
    {
        Assert.Null(SandboxPreflight.Problem(Local, false, true, _ => false, "podman"));
        Assert.Null(SandboxPreflight.Problem(Local, false, false, _ => false, "podman"));
    }

    [Fact]
    public void A_local_fallback_after_docker_is_left_to_the_fallback()
    {
        Assert.Null(SandboxPreflight.Problem(Both, true, true, _ => false, "podman"));
        Assert.NotNull(SandboxPreflight.Problem(Both, false, true, _ => false, "podman"));
    }
}
