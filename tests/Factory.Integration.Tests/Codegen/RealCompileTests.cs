using Factory.Core;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Xunit;
using static Factory.Integration.Tests.Support.RealToolchain;

namespace Factory.Integration.Tests.Generation;

/// Proof that generated code builds and runs in a real project, not just as text (slices 4a and 4b). Each test is skipped, with the reason shown,
/// when `dotnet` (and its offline test packages) or the pinned NSwag is not available: a skipped test is "could not run", never a pass.
public sealed class RealCompileTests
{
    private const string Element = "Fares Platform/Bookings DB";
    private const string Path1 = "contracts/openapi/fares.yaml";

    private const string Openapi = """
        openapi: 3.0.0
        info: { title: Fares, version: "1" }
        paths:
          /fares/{id}:
            get:
              operationId: getFare
              parameters: [{ name: id, in: path, required: true, schema: { type: string } }]
              responses:
                "200": { description: ok, content: { application/json: { schema: { $ref: "#/components/schemas/Fare" } } } }
          /fares:
            get:
              operationId: listFares
              parameters: [{ name: limit, in: query, required: false, schema: { type: integer } }]
              responses:
                "200": { description: ok, content: { application/json: { schema: { type: array, items: { $ref: "#/components/schemas/Fare" } } } } }
        components:
          schemas:
            Fare: { type: object, properties: { amount: { type: number }, rate_on_line: { type: number } } }
        """;

    private const string Events = """
        [{ "pack": "orders", "name": "OrderPlaced", "version": "v1", "publishers": ["Fares Platform/Bookings DB"], "consumers": ["Fares Platform/Bookings DB"],
           "fields": [ { "name": "orderId", "type": "id" }, { "name": "total", "object": "Money" }, { "name": "status", "oneOf": ["new", "paid"] } ],
           "definitions": [ { "name": "Money", "fields": [ { "name": "amount", "type": "decimal" }, { "name": "rate_on_line", "type": "percent" } ] } ] }]
        """;

    private static string Temp(string kind) => Directory.CreateTempSubdirectory($"real-{kind}-").FullName;

    private static void CopyTree(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*.cs", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest);
        }
    }

    /// Offline: the packages come from the machine's package folder only.
    private static string Restore() => $"<RestoreSources>{PackagesFolder}</RestoreSources><RestorePackagesPath>{PackagesFolder}</RestorePackagesPath>";

    private static async Task<(int Code, string Output)> RunEventTestsAsync(Func<string, Task> mutate)
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), codegen: new FakeCodeGenerator(),
            shapeHandover: b => b.WithEvents(Events));
        Assert.Null(await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default));
        var work = Path.Combine(CodegenPhase.WorkDir(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId)), "out", ".", "generated", "contracts");
        var dir = Temp("events");
        try
        {
            CopyTree(Path.Combine(work, "events", "csharp"), Path.Combine(dir, "events"));
            CopyTree(Path.Combine(work, "event-tests"), Path.Combine(dir, "event-tests"));
            var refs = string.Concat(TestPackages.Select(p => $"<PackageReference Include=\"{p.Id}\" Version=\"{p.Version}\" />"));
            await File.WriteAllTextAsync(Path.Combine(dir, "Events.Tests.csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>disable</ImplicitUsings><IsPackable>false</IsPackable><TreatWarningsAsErrors>true</TreatWarningsAsErrors>{Restore()}</PropertyGroup><ItemGroup>{refs}</ItemGroup></Project>");
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(dir, "event-tests"), "*.RoundTrip.g.cs", SearchOption.AllDirectories));
            await mutate(dir);
            return Run("dotnet", ["test", dir, "-nologo", "-v", "q"], dir, TimeSpan.FromMinutes(5));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [DotnetFact]
    public async Task The_generated_event_records_and_their_round_trip_tests_build_and_pass_in_a_real_project()
    {
        var (code, output) = await RunEventTestsAsync(_ => Task.CompletedTask);
        Assert.True(code == 0, output);
        Assert.Matches(@"Passed!.*Passed:\s+[1-9]", output);
    }

    [DotnetFact]
    public async Task The_round_trip_test_fails_when_a_field_loses_its_json_name()
    {
        var (code, output) = await RunEventTestsAsync(async dir =>
        {
            var record = Directory.GetFiles(Path.Combine(dir, "events"), "OrderPlaced.g.cs", SearchOption.AllDirectories).Single();
            var text = await File.ReadAllTextAsync(record);
            Assert.Contains("[property: JsonPropertyName(\"orderId\")]", text);
            await File.WriteAllTextAsync(record, text.Replace("[property: JsonPropertyName(\"orderId\")]", ""));
        });
        Assert.NotEqual(0, code);
        Assert.Matches(@"Failed!.*Failed:\s+[1-9]", output);
    }

    /// Real NSwag, the Factory's own command lines: DTOs + partial controller + `IFaresController`, then the run-level seeds (contracts, gap file).
    private static async Task<(TeamHarness H, string Integration)> SeededWithRealNswagAsync()
    {
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), codegen: new RealNswagGenerator(),
            shapeHandover: b => b.WithContract(b.Elements.Head.Id.Value, Path1, Openapi),
            shapeSettings: s => s with { Codegen = s.Codegen with { CodegenSkeletons = true } });
        Assert.Null(await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default));
        await CodegenPhase.SeedAsync(h.Services, TeamHarness.RunId, default);
        await SkeletonSeed.SeedAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        return (h, h.Services.Git.IntegrationPath(TeamHarness.RunId));
    }

    /// A console project over the integration tree: the generated contracts and handler, plus a Main that calls the real generated controller.
    private static async Task<string> ProjectAsync(string integration, SkeletonRow row, string main)
    {
        var dir = Temp("skeleton");
        CopyTree(Path.Combine(integration, "generated"), Path.Combine(dir, "generated"));
        var gap = Path.Combine(dir, Path.GetFileName(row.path));
        File.Copy(Path.Combine(integration, row.path), gap);
        await File.WriteAllTextAsync(Path.Combine(dir, "Main.cs"), main);
        await File.WriteAllTextAsync(Path.Combine(dir, "App.csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>disable</ImplicitUsings>{Restore()}</PropertyGroup><ItemGroup><FrameworkReference Include=\"Microsoft.AspNetCore.App\" /></ItemGroup></Project>");
        return dir;
    }

    private static string Namespace(string integration, SkeletonRow row) =>
        System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(integration, row.path)), @"namespace\s+([\w.]+)\s*;").Groups[1].Value;

    private const string Main = """
        public static class Program
        {
            public static async System.Threading.Tasks.Task<int> Main()
            {
                var controller = new Contracts.Fares.FaresController(new __NS__.FaresHandler());
                try { await controller.GetFare("1"); System.Console.WriteLine("NO-GAP"); return 1; }
                catch (System.NotImplementedException e) { System.Console.WriteLine("THREW:" + e.Message); }
                try { await controller.ListFares(null); System.Console.WriteLine("NO-GAP"); return 1; }
                catch (System.NotImplementedException e) { System.Console.WriteLine("THREW:" + e.Message); }
                return 0;
            }
        }
        """;

    [NswagFact]
    public async Task The_gap_file_compiles_against_the_real_nswag_controller_and_an_unfilled_method_fails_with_its_GAP_message()
    {
        var (h, integration) = await SeededWithRealNswagAsync();
        using var _ = h;
        var generated = await File.ReadAllTextAsync(Path.Combine(integration, "generated/contracts/csharp/Fares/Fares.Server.g.cs"));
        Assert.Contains("Generated using the NSwag toolchain v" + Codegen.nswagVersion, generated); // not a stand-in
        Assert.Contains("public interface IFaresController", generated);
        Assert.Contains("partial class FaresController", generated);
        var row = Assert.Single(SkeletonSeed.Load(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId))!.rows);
        Assert.Equal(["getFare", "listFares"], row.gaps.Select(g => g.id).Order().ToArray());
        var dir = await ProjectAsync(integration, row, Main.Replace("__NS__", Namespace(integration, row)));
        try
        {
            var (code, output) = Run("dotnet", ["run", "--project", dir, "-nologo", "-v", "q"], dir, TimeSpan.FromMinutes(5));
            Assert.True(code == 0, output);
            Assert.Contains("THREW:GAP getFare", output);
            Assert.Contains("THREW:GAP listFares", output);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [NswagFact]
    public async Task A_gap_file_filled_in_no_longer_throws_its_marker_and_the_gate_lets_it_through()
    {
        var (h, integration) = await SeededWithRealNswagAsync();
        using var _ = h;
        var file = SkeletonSeed.Load(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId))!;
        var row = Assert.Single(file.rows);
        var path = Path.Combine(integration, row.path);
        var text = await File.ReadAllTextAsync(path);
        var plan = new[] { PlanTask("T-1", row.element, Path.GetDirectoryName(row.path)!.Replace('\\', '/') + "/**") };
        Assert.Contains("GAP getFare", SkeletonGate.Failure(file, plan, "T-1", row.repo, p => File.ReadAllText(Path.Combine(integration, p))));
        var filled = System.Text.RegularExpressions.Regex.Replace(text, @"throw new NotImplementedException\(""GAP (\w+)""\)", "throw new System.InvalidOperationException(\"done $1\")");
        Assert.NotEqual(text, filled);
        await File.WriteAllTextAsync(path, filled);
        Assert.Null(SkeletonGate.Failure(file, plan, "T-1", row.repo, p => File.ReadAllText(Path.Combine(integration, p))));
    }

    private static PlannedTask PlanTask(string id, string element, string write) =>
        new(TaskId.NewTaskId(id), "t", "i", ListModule.OfSeq([ElementId.NewElementId(element)]), ListModule.OfSeq([Plans.Pattern(write)]),
            FSharpList<PathPattern>.Empty, FSharpList<TaskId>.Empty, FSharpList<DecisionId>.Empty, FSharpList<VerifyEntry>.Empty, FSharpOption<string>.None);
}
