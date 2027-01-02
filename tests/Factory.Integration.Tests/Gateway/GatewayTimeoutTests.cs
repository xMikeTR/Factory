using System.Net;
using System.Net.Sockets;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Cli;
using Factory.S2.Setup;
using Microsoft.Extensions.AI;
using Xunit;

namespace Factory.Integration.Tests.Gateway;

/// FACTORY_GATEWAY_TIMEOUT_SEC: how long one call on the OpenAI-compatible wire may take. Unset keeps the SDK's 100 s;
/// a slow local model (Ollama on CPU) needs more for a large prompt.
public class GatewayTimeoutTests : SetupTestBase
{
    private static new Dictionary<string, string> Env(params (string, string)[] more)
    {
        var env = new Dictionary<string, string> { ["FACTORY_PROVIDER"] = "openai", ["FACTORY_GATEWAY_KEY"] = "k" };
        foreach (var (k, v) in more) env[k] = v;
        return env;
    }

    [Fact]
    public void Unset_keeps_the_client_default_and_a_value_is_whole_seconds()
    {
        Assert.Null(GatewayOptions.FromEnvironment(Env()).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(900), GatewayOptions.FromEnvironment(Env(("FACTORY_GATEWAY_TIMEOUT_SEC", "900"))).Timeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("ten")]
    public void Start_up_refuses_a_value_that_is_not_a_positive_whole_number(string value) =>
        Assert.Throws<FactoryRejectedException>(() => GatewayOptions.FromEnvironment(Env(("FACTORY_GATEWAY_TIMEOUT_SEC", value))));

    [Fact]
    public void A_configured_reviewer_inherits_the_timeout_unless_it_sets_its_own()
    {
        (string, string)[] both = [("FACTORY_GATEWAY_TIMEOUT_SEC", "900"), ("FACTORY_REVIEWER_GATEWAY_KEY", "k2"),
            ("FACTORY_MODEL_FAMILY", "qwen"), ("FACTORY_REVIEWER_MODEL_FAMILY", "mistral")];
        Assert.Equal(TimeSpan.FromSeconds(900), ModelGateways.FromEnvironment(Env(both), mergesAreDryRun: false).Reviewer.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(60), ModelGateways.FromEnvironment(
            Env([.. both, ("FACTORY_REVIEWER_GATEWAY_TIMEOUT_SEC", "60")]), mergesAreDryRun: false).Reviewer.Timeout);
    }

    /// A gateway that accepts the connection and never answers: the call gives up after the configured timeout
    /// (and the SDK's retries), not after 100 s each.
    [Fact]
    public async Task The_timeout_reaches_the_wire()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var held = new List<TcpClient>();
        _ = Task.Run(async () => { while (true) held.Add(await silent.AcceptTcpClientAsync()); });
        var url = new Uri($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/v1");
        var gateway = new GatewayOptions(ModelProvider.OpenAICompatible, url, "k", "f", "s", "m", Timeout: TimeSpan.FromSeconds(1));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<Exception>(() => gateway.ChatClientFor(ModelTier.Standard).GetResponseAsync("hi"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}");
        foreach (var c in held) c.Dispose();
    }

    [Fact]
    public void Config_set_takes_whole_seconds_only()
    {
        Assert.Null(SettingsCatalog.Refusal("FACTORY_GATEWAY_TIMEOUT_SEC", "900"));
        Assert.Null(SettingsCatalog.Refusal("FACTORY_REVIEWER_GATEWAY_TIMEOUT_SEC", "60"));
        Assert.NotNull(SettingsCatalog.Refusal("FACTORY_GATEWAY_TIMEOUT_SEC", "0"));
        Assert.NotNull(SettingsCatalog.Refusal("FACTORY_GATEWAY_TIMEOUT_SEC", "slow"));
    }

    [Fact]
    public async Task The_wizard_asks_on_the_gateway_path_and_stores_only_a_raised_value()
    {
        var (exit, o, e) = await Run("setup", "", "--section", "models", "--provider", "openai", "--gateway-url", "http://localhost:11434/v1",
            "--gateway-timeout", "900", "--reviewer-same-family", "--yes");
        Assert.True(exit == 0, o + e);
        Assert.Equal("900", Saved().Env["FACTORY_GATEWAY_TIMEOUT_SEC"]);

        await Run("setup", "", "--section", "models", "--provider", "openai", "--gateway-url", "http://localhost:11434/v1",
            "--gateway-timeout", "100", "--reviewer-same-family", "--yes");
        Assert.DoesNotContain("FACTORY_GATEWAY_TIMEOUT_SEC", Saved().Env.Keys);

        var (bad, _, _) = await Run("setup", "", "--section", "models", "--provider", "openai", "--gateway-url", "http://localhost:11434/v1",
            "--gateway-timeout", "0", "--reviewer-same-family", "--yes");
        Assert.NotEqual(0, bad);
    }
}
