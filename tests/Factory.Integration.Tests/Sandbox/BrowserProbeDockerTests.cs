using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// The browser probe in a real image. Opt-in: FACTORY_TEST_DOCKER=1, FACTORY_CONTAINER_ENGINE=docker and FACTORY_TEST_RUNNER_IMAGE naming an image
/// built from this checkout's docker/runner (a current image passes; an image from before CHROME_PATH was set is the problem the probe exists to find).
[Trait("needs", "docker")]
public sealed class BrowserProbeDockerTests
{
    private static readonly string? Image = Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") == "1" ? Environment.GetEnvironmentVariable("FACTORY_TEST_RUNNER_IMAGE") : null;

    [Fact]
    public async Task The_browser_starts_in_an_image_built_from_this_checkout()
    {
        if (Image is null) return;

        var problem = await SandboxProbe.BrowserProblemAsync("docker", Image, null, CancellationToken.None);

        Assert.True(problem is null, problem?.ToString());
    }
}
