using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Microsoft.FSharp.Core;
using Xunit;
using FsCore = global::Factory.Core.Core;

namespace Factory.Integration.Tests.Generation;

/// E2 for real: the generated IdempotentTests.cs for the Fares.Api fixture's `POST /bookings/confirm` run under `dotnet test` against the
/// fixture's own `Confirmations.cs`. The idempotent build passes; the same code without the key dedupe (the deliberately non-idempotent variant)
/// fails naming the two answers. Needs the xunit packages in the local NuGet cache (or the network), so it is skipped when `dotnet` cannot restore.
public sealed class PropertyTestsRunTests
{
    private const string Element = "Fares Platform/Bookings DB";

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

    // The agent's part: the fixture's Confirmations behind a minimal API, as IScenarioAdapter (bookings are the one entity).
    private const string Adapter = """
        using System.Text.Json.Nodes;
        using Contracts.ApiScenarios;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Hosting;
        using Microsoft.AspNetCore.Http;

        public sealed class BookingsAdapter : IScenarioAdapter
        {
            private readonly Confirmations _confirmations = new(Environment.GetEnvironmentVariable("CONFIRMATIONS") != "no-dedupe");
            private WebApplication? _app;
            public async Task<HttpClient> StartAsync()
            {
                var b = WebApplication.CreateBuilder();
                b.WebHost.UseUrls("http://127.0.0.1:0");
                _app = b.Build();
                _app.MapPost("/bookings/confirm", async (HttpRequest request) =>
                {
                    using var reader = new StreamReader(request.Body);
                    var (status, body) = _confirmations.Handle(request.Headers["Idempotency-Key"].FirstOrDefault(), await reader.ReadToEndAsync());
                    return Results.Text(body, "application/json", statusCode: status);
                });
                await _app.StartAsync();
                return new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
            }
            public Task SeedAsync(string entity, IReadOnlyList<JsonObject> rows) { foreach (var r in rows) _confirmations.Seed(r["id"]!.GetValue<int>(), r["status"]!.GetValue<string>()); return Task.CompletedTask; }
            public Task<IReadOnlyList<JsonObject>> QueryAsync(string entity) =>
                Task.FromResult<IReadOnlyList<JsonObject>>(_confirmations.Rows().Select(r => new JsonObject { ["id"] = r.Id, ["status"] = r.Status, ["confirmations"] = r.Confirmations }).ToList());
            public async ValueTask DisposeAsync() { if (_app is not null) await _app.DisposeAsync(); }
        }
        """;

    private static ApiScenario Scenario()
    {
        var none = FsCore.ToList(Array.Empty<Tuple<string, string>>());
        var rows = FsCore.ToList([Tuple.Create("bookings/Booking", FsCore.ToList(["{\"id\":1,\"status\":\"Draft\",\"confirmations\":0}"]))]);
        var request = new ApiRequest(FSharpOption<string>.Some("{\"booking\":1}"), none, none);
        return new("BKG-2-ts-01", "test-scenarios/BKG-2-ts-01.yaml", "0801fb767b1f662d9a80e2b2ab9e77cb1fe37333f1abcc1b360ea0f3a92e2f29", "confirmBooking", "POST", "/bookings/confirm",
            FsCore.ToList([new ApiExample(1, "confirm one", rows, rows, FSharpOption<ApiRequest>.Some(request))]));
    }

    private static string FixtureFile(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "split", "Fares.Api", "src", "Fares.Api", name);

    [Fact]
    public async Task The_generated_idempotent_test_passes_the_fixture_and_fails_the_variant_without_dedupe()
    {
        var project = Directory.CreateTempSubdirectory("property-tests-proj-").FullName;
        try
        {
            var handover = (await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config([]), default))
                .WithPropertyTests(Element, "contracts/openapi/contract-openapi.yaml", Scenario(),
                    new PropertyTest(Element, "idempotent", "confirmBooking", FSharpOption<string>.Some("Idempotency-Key"), FSharpOption<Tuple<string, string>>.None, FSharpOption<int>.None, FSharpOption<int>.None));
            var files = PropertyTests.files(handover).Select(f => (f.Item2, f.Item3)).ToList();
            Assert.Equal(2, files.Count);
            foreach (var (path, text) in files) Write(Path.Combine(project, path), text);
            Write(Path.Combine(project, ApiScenarios.folder, "ScenarioRuntime.g.cs"), ApiScenarios.runtimeText);
            Write(Path.Combine(project, "Confirmations.cs"), File.ReadAllText(FixtureFile("Confirmations.cs")));
            Write(Path.Combine(project, "Adapter.cs"), Adapter);
            Write(Path.Combine(project, "Properties.Tests.csproj"), Csproj);

            var restore = await Test(project, "dedupe");
            if (restore.Output.Contains("NU1101") || restore.Output.Contains("NU1301")) return; // no packages offline: nothing to prove here
            Assert.True(restore.Succeeded, restore.Tail(4000));
            Assert.Contains("Passed!", restore.Output);

            var broken = await Test(project, "no-dedupe");
            Assert.False(broken.Succeeded, broken.Tail(4000));
            Assert.Contains("idempotent: confirmBooking of Fares Platform/Bookings DB: the same request answered body {\"booking\":1,\"receipt\":1}, then {\"booking\":1,\"receipt\":2}", broken.Output);
            Assert.Contains("bookings/Booking rows changed on the second call", broken.Output);
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    private static Task<ProcessResult> Test(string project, string mode) =>
        ProcessRunner.ShellAsync($"dotnet test \"Properties.Tests.csproj\" --filter \"{PropertyTests.filter}\" --nologo", project, TimeSpan.FromMinutes(10),
            new Dictionary<string, string> { ["CONFIRMATIONS"] = mode == "dedupe" ? "dedupe" : "no-dedupe" });

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
