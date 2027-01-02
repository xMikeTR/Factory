using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Microsoft.FSharp.Core;
using Xunit;
using FsCore = global::Factory.Core.Core;

namespace Factory.Integration.Tests.Generation;

/// Slice 3a for real: the generated UpstreamTests.cs run under `dotnet test` against a small sample service that calls an upstream with a policy.
/// A correct policy (2 retries, 300 ms timeout) passes; no policy fails (one attempt, and never gives up); a policy with one retry too many fails
/// naming the arrow, the declared value and the observed one; an adapter without IUpstreamAdapter is a could_not_run. Needs the xunit packages in
/// the local NuGet cache (or the network), so it returns when `dotnet` cannot restore.
public sealed class UpstreamProofsRunTests
{
    private const string Element = "Fares Platform/Bookings DB";
    private const string Target = "Fares Platform/Escalation Worker";

    private const string Csproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net9.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><IsPackable>false</IsPackable></PropertyGroup>
          <ItemGroup>
            <FrameworkReference Include="Microsoft.AspNetCore.App" />
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.12.0" />
            <PackageReference Include="xunit" Version="2.9.2" />
            <PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />
          </ItemGroup>
        </Project>
        """;

    // The agent's part: a service whose `POST /bookings/confirm` asks an upstream for a rate, under the policy named by POLICY.
    private const string Adapter = """
        using System.Text.Json.Nodes;
        using Contracts.ApiScenarios;
        using Contracts.Properties;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Hosting;
        using Microsoft.AspNetCore.Http;

        public sealed class BookingsAdapter : IScenarioAdapter, IUpstreamAdapter
        {
            private WebApplication? _app;
            public Task<HttpClient> StartAsync() => StartAsync(new Dictionary<string, Uri>());
            public async Task<HttpClient> StartAsync(IReadOnlyDictionary<string, Uri> upstreams)
            {
                var policy = Environment.GetEnvironmentVariable("POLICY") ?? "good";
                var (retries, timeoutMs) = policy switch { "good" => (2, 300), "extra" => (3, 300), _ => (0, 60000) };
                var upstream = upstreams.TryGetValue("Fares Platform/Escalation Worker", out var u) ? u : new Uri("http://127.0.0.1:1/");
                var b = WebApplication.CreateBuilder();
                b.WebHost.UseUrls("http://127.0.0.1:0");
                _app = b.Build();
                _app.MapPost("/bookings/confirm", async (HttpRequest request) =>
                {
                    using var reader = new StreamReader(request.Body);
                    var body = await reader.ReadToEndAsync();
                    using var http = new HttpClient { BaseAddress = upstream, Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
                    for (var attempt = 0; attempt <= retries; attempt++)
                    {
                        try
                        {
                            var r = await http.PostAsync("rates", new StringContent(body));
                            if (r.IsSuccessStatusCode) return Results.Text(body, "application/json");
                        }
                        catch (Exception) { }
                    }
                    return Results.StatusCode(502);
                });
                await _app.StartAsync();
                return new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
            }
            public Task SeedAsync(string entity, IReadOnlyList<JsonObject> rows) => Task.CompletedTask;
            public Task<IReadOnlyList<JsonObject>> QueryAsync(string entity) => Task.FromResult<IReadOnlyList<JsonObject>>(new List<JsonObject>());
            public async ValueTask DisposeAsync() { if (_app is not null) await _app.DisposeAsync(); }
        }
        """;

    private const string PlainAdapter = """
        using System.Text.Json.Nodes;
        using Contracts.ApiScenarios;

        public sealed class BookingsAdapter : IScenarioAdapter
        {
            public Task<HttpClient> StartAsync() => Task.FromResult(new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/") });
            public Task SeedAsync(string entity, IReadOnlyList<JsonObject> rows) => Task.CompletedTask;
            public Task<IReadOnlyList<JsonObject>> QueryAsync(string entity) => Task.FromResult<IReadOnlyList<JsonObject>>(new List<JsonObject>());
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
        """;

    private static ApiScenario Scenario()
    {
        var none = FsCore.ToList(Array.Empty<Tuple<string, string>>());
        var request = new ApiRequest(FSharpOption<string>.Some("{\"booking\":1}"), none, none);
        var noRows = FsCore.ToList(Array.Empty<Tuple<string, Microsoft.FSharp.Collections.FSharpList<string>>>());
        return new("BKG-3-ts-01", "test-scenarios/BKG-3-ts-01.yaml", "0801fb767b1f662d9a80e2b2ab9e77cb1fe37333f1abcc1b360ea0f3a92e2f29", "confirmBooking", "POST", "/bookings/confirm",
            FsCore.ToList([new ApiExample(1, "confirm one", noRows, noRows, FSharpOption<ApiRequest>.Some(request))]));
    }

    private static PropertyTest Retry(int n) =>
        new(Element, "retry", "confirmBooking", FSharpOption<string>.None, FSharpOption<Tuple<string, string>>.Some(Tuple.Create(Element, Target)), FSharpOption<int>.Some(n), FSharpOption<int>.None);

    private static PropertyTest Timeout(int ms) =>
        new(Element, "timeout", "confirmBooking", FSharpOption<string>.None, FSharpOption<Tuple<string, string>>.Some(Tuple.Create(Element, Target)), FSharpOption<int>.None, FSharpOption<int>.Some(ms));

    private static async Task<string> ProjectAsync(string adapter)
    {
        var project = Directory.CreateTempSubdirectory("upstream-proofs-proj-").FullName;
        var handover = (await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config([]), default))
            .WithPropertyTests(Element, "contracts/openapi/contract-openapi.yaml", Scenario(), Retry(2), Timeout(300));
        var files = UpstreamProofs.files(handover).Select(f => (f.Item2, f.Item3)).ToList();
        Assert.Equal(3, files.Count); // the two runtimes and the element's tests
        foreach (var (path, text) in files) Write(Path.Combine(project, path), text);
        Write(Path.Combine(project, ApiScenarios.folder, "ScenarioRuntime.g.cs"), ApiScenarios.runtimeText);
        Write(Path.Combine(project, "Adapter.cs"), adapter);
        Write(Path.Combine(project, "Properties.Tests.csproj"), Csproj);
        return project;
    }

    private static bool Offline(ProcessResult r) => r.Output.Contains("NU1101") || r.Output.Contains("NU1301");

    [Fact]
    public async Task A_correct_policy_passes_and_a_removed_or_excessive_policy_fails_naming_the_arrow()
    {
        var project = await ProjectAsync(Adapter);
        try
        {
            var good = await TestAsync(project, "good");
            if (Offline(good)) return;
            Assert.True(good.Succeeded, good.Tail(4000));
            Assert.Contains("Passed!", good.Output);

            var none = await TestAsync(project, "none");
            Assert.False(none.Succeeded, none.Tail(4000));
            Assert.Contains("retry: confirmBooking of Fares Platform/Bookings DB -> Fares Platform/Escalation Worker: declared 2 retries after the first attempt, so 3 request(s) of each; observed 1 of POST /rates", none.Output);
            Assert.Contains("timeout: confirmBooking of Fares Platform/Bookings DB -> Fares Platform/Escalation Worker: declared timeout 300 ms; observed the caller still waiting", none.Output);

            var extra = await TestAsync(project, "extra");
            Assert.False(extra.Succeeded, extra.Tail(4000));
            Assert.Contains("declared 2 retries after the first attempt, so 3 request(s) of each; observed 4 of POST /rates", extra.Output);
            Assert.DoesNotContain("timeout: confirmBooking of Fares Platform/Bookings DB -> Fares Platform/Escalation Worker: declared timeout", extra.Output);
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    public async Task An_adapter_without_IUpstreamAdapter_could_not_run_and_names_the_interface()
    {
        var project = await ProjectAsync(PlainAdapter);
        try
        {
            var run = await TestAsync(project, "good");
            if (Offline(run)) return;
            Assert.False(run.Succeeded, run.Tail(4000));
            Assert.Contains("could_not_run: ", run.Output);
            Assert.Contains("Contracts.Properties.IUpstreamAdapter", run.Output);
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    private static Task<ProcessResult> TestAsync(string project, string policy) =>
        ProcessRunner.ShellAsync($"dotnet test \"Properties.Tests.csproj\" --filter \"{PropertyTests.filter}\" --nologo", project, TimeSpan.FromMinutes(10),
            new Dictionary<string, string> { ["POLICY"] = policy });

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
