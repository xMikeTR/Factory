using System.Diagnostics;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Microsoft.FSharp.Collections;
using Xunit;
using static Factory.Integration.Tests.Support.ScriptedChatClient;

namespace Factory.Integration.Tests.Generation;

/// Skeletons with marked gaps: the gap file is made once, before any model call, compiles against the generated interface, is left alone
/// when an implementation exists, and a task that leaves a gap throwing fails by name. The generator here writes NSwag's interface shape
/// (always runs); RealCompileTests runs the real pinned NSwag when it can be found.
public sealed class SkeletonSeedTests
{
    private const string Path1 = "contracts/openapi/fare-quotes.yaml";
    private const string Server = "generated/contracts/csharp/FareQuotes/FareQuotes.Server.g.cs";
    private const string Gap = "src/Fares.Portal/FareQuotesHandler.cs";
    private const string Marker = "src/Fares.Portal/Marker.txt";

    private const string Interface = """
        namespace Contracts.FareQuotes
        {
            public class Quote { public string Id { get; set; } = ""; }
            public interface IFareQuotesController
            {
                /// <summary>One quote.</summary>
                System.Threading.Tasks.Task<Quote> OpAsync(string id);

                System.Threading.Tasks.Task<System.Collections.Generic.ICollection<Quote>> ListThingsAsync(int? limit, System.Threading.CancellationToken cancellationToken);
            }
        }
        """;

    private sealed class NswagShape : Factory.S2.ICodeGenerator
    {
        public async Task<CodegenRun> GenerateAsync(IReadOnlyList<Codegen.Target> targets, string workDir, CancellationToken ct)
        {
            foreach (var t in targets)
                foreach (var f in Codegen.toolFiles(t))
                {
                    var path = Path.Combine(workDir, Codegen.outPath(t.Repo, f));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(path, f.EndsWith(".Server.g.cs", StringComparison.Ordinal) ? Interface : $"// {f}\n", ct);
                }
            return new CodegenRun("generated", "", targets.SelectMany(t => Codegen.commands(t)).ToList());
        }
    }

    private static Task<TeamHarness> HarnessAsync(bool skeletons, Action<string>? seed = null) =>
        TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), codegen: new NswagShape(), seedRepo: seed,
            shapeHandover: b => b.WithContract(b.Elements.Head.Id.Value, Path1, "openapi: 3.0.0\n"),
            shapeSettings: s => s with { Codegen = s.Codegen with { CodegenSkeletons = skeletons } });

    private static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }

    private static async Task<string> SeededAsync(TeamHarness h)
    {
        await CodegenPhase.GenerateAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        await CodegenPhase.SeedAsync(h.Services, TeamHarness.RunId, default);
        await SkeletonSeed.SeedAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        return h.Services.Git.IntegrationPath(TeamHarness.RunId);
    }

    [Fact]
    public async Task With_skeletons_on_the_gap_file_and_registration_are_committed_and_are_not_drift()
    {
        using var h = await HarnessAsync(true);
        var integration = await SeededAsync(h);
        var text = await File.ReadAllTextAsync(Path.Combine(integration, Gap));
        Assert.Contains("public sealed class FareQuotesHandler : IFareQuotesController", text);
        Assert.Contains("throw new NotImplementedException(\"GAP op\")", text);
        Assert.Contains("throw new NotImplementedException(\"GAP listThings\")", text);
        Assert.Contains("AddScoped<global::Contracts.FareQuotes.IFareQuotesController, global::Handlers.", await File.ReadAllTextAsync(Path.Combine(integration, "generated/contracts/handlers/GeneratedHandlers.g.cs")));
        Assert.Contains("factory: skeleton handlers", (await h.GitIn(integration, "log", "--format=%s")).Output);
        Assert.Empty(CodegenPhase.Drift(h.Services, TeamHarness.RunId));
        var file = SkeletonSeed.Load(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId))!;
        Assert.Equal(Gap, Assert.Single(file.rows).path);
        Assert.NotNull(Assert.Single(file.rows).note); // the element has no project yet: the first task creates one, and the brief says so
    }

    [Fact]
    public async Task With_the_policy_off_nothing_is_written()
    {
        using var h = await HarnessAsync(false);
        var integration = await SeededAsync(h);
        Assert.False(File.Exists(Path.Combine(integration, Gap)));
        Assert.False(File.Exists(SkeletonSeed.PathOf(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId))));
    }

    [Fact]
    public async Task A_resume_and_an_existing_file_are_left_alone()
    {
        using var h = await HarnessAsync(true);
        var integration = await SeededAsync(h);
        var path = Path.Combine(integration, Gap);
        await File.WriteAllTextAsync(path, "// the agent's work\n");
        await SkeletonSeed.SeedAsync(h.Services, TeamHarness.RunId, h.Handover, default);
        Assert.Equal("// the agent's work\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task An_existing_implementation_gets_no_gap_file()
    {
        using var h = await HarnessAsync(true, repo =>
            Write(Path.Combine(repo, "src", "Fares.Portal", "Real.cs"), "public class Real : Contracts.FareQuotes.IFareQuotesController { }\n"));
        var integration = await SeededAsync(h);
        Assert.False(File.Exists(Path.Combine(integration, Gap)));
        var file = SkeletonSeed.Load(h.Services.Settings.Workspace.RunDir(TeamHarness.RunId))!;
        Assert.Empty(file.rows);
        Assert.Contains("already implements", Assert.Single(file.reported).reason);
    }

    [Fact]
    public async Task A_project_that_does_not_compile_generated_stops_the_run_with_the_line_to_add()
    {
        using var h = await HarnessAsync(true, repo =>
            Write(Path.Combine(repo, "src", "Fares.Portal", "Fares.Portal.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />\n"));
        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => SeededAsync(h));
        Assert.Contains("<Compile Include=\"../../generated/contracts/csharp/FareQuotes/**/*.cs\" />", string.Join("\n", e.Errors));
    }

    [Fact]
    public async Task The_gap_file_compiles_with_the_generated_interface_before_any_model_call()
    {
        using var h = await HarnessAsync(true);
        var integration = await SeededAsync(h);
        var dir = Path.Combine(Path.GetTempPath(), "skeleton-compile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.Copy(Path.Combine(integration, Server), Path.Combine(dir, "Server.g.cs"));
            File.Copy(Path.Combine(integration, Gap), Path.Combine(dir, "Gap.cs"));
            await File.WriteAllTextAsync(Path.Combine(dir, "t.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>disable</ImplicitUsings><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>");
            var p = Process.Start(new ProcessStartInfo("dotnet", $"build \"{dir}\" -nologo -v q") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = await p.StandardOutput.ReadToEndAsync() + await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            Assert.True(p.ExitCode == 0, output);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static PlannedTask Task(string id, string element, string write, params VerifyEntry[] verify) =>
        new(TaskId.NewTaskId(id), "t", "i", ListModule.OfSeq([ElementId.NewElementId(element)]), ListModule.OfSeq([Plans.Pattern(write)]),
            FSharpList<PathPattern>.Empty, FSharpList<TaskId>.Empty, FSharpList<DecisionId>.Empty, ListModule.OfSeq(verify), Microsoft.FSharp.Core.FSharpOption<string>.None);

    private static SkeletonsFile Rows() => new([new SkeletonRow(".", Gap, "E1", "IFareQuotesController", [new SkeletonGap("op", "REQ-1"), new SkeletonGap("listThings", "")], null)], []);

    [Fact]
    public void An_unfilled_gap_fails_the_task_that_owns_the_file_and_names_the_gap()
    {
        var plan = new[] { Task("T-1", "E1", "src/Fares.Portal/**"), Task("T-2", "E1", "src/Fares.Portal/**") };
        Assert.Equal("T-2", SkeletonGate.Owner(Rows().rows[0], plan)); // the last writer answers for the file
        var text = "a => throw new NotImplementedException(\"GAP op\");\nb => 1;";
        var fail = SkeletonGate.Failure(Rows(), plan, "T-2", ".", _ => text);
        Assert.Contains("GAP op", fail);
        Assert.DoesNotContain("GAP listThings", fail);
        Assert.Null(SkeletonGate.Failure(Rows(), plan, "T-1", ".", _ => text)); // not the owner: not judged
        Assert.Null(SkeletonGate.Failure(Rows(), plan, "T-2", ".", _ => "a => 1;")); // filled
        Assert.Null(SkeletonGate.Failure(Rows(), plan, "T-2", "Other", _ => text)); // another repo
        Assert.Contains("is missing", SkeletonGate.Failure(Rows(), plan, "T-2", ".", _ => null)); // moved or deleted: not a way out
    }

    private static readonly IReadOnlyDictionary<string, DecisionAnswer> NoAnswers = new Dictionary<string, DecisionAnswer>();

    [Fact]
    public async Task A_task_that_leaves_the_gap_throwing_fails_verify_as_skeleton_gaps_and_passes_once_it_fills_it_in()
    {
        var filled = "namespace Handlers.FareQuotes;\npublic sealed class FareQuotesHandler { }\n";
        var model = new ScriptedChatClient(
            Say("Approach: fill the gap"),
            Call("write_file", new { path = Marker, content = "x\n" }), Call("declare_done", new { summary = "left the gap open" }), Say("done"),
            Call("write_file", new { path = Gap, content = filled }), Call("declare_done", new { summary = "filled" }), Say("done"));
        using var run = await TeamHarness.CreateAsync(model, new Limits(8, 3), codegen: new NswagShape(), shapeHandover: b => b.WithContract(b.Elements.Head.Id.Value, Path1, "openapi: 3.0.0\n"),
            shapeSettings: s => s with { Codegen = s.Codegen with { CodegenSkeletons = true } });
        await SeededAsync(run);
        var task = Task("T-001", run.Handover.Elements.Head.Id.Value, "src/Fares.Portal/**", Plans.Auto("marker exists", $"test -f {Marker}"));

        var result = await new TeamRunner(run.Services, run.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), NoAnswers, default);

        Assert.True(result.Status == TeamStatus.Passed, string.Join("\n", run.Rows(LedgerKinds.Verify).Select(r => $"{r.Stage} {r.Outcome} {r.Payload}")));
        Assert.Equal(0, model.Remaining);
        Assert.Single(run.Rows(LedgerKinds.Verify), e => e.Stage == "skeleton_gaps" && e.Outcome == "blocked");
        Assert.Contains("GAP op", string.Join("\n", model.Requests.SelectMany(r => r).Select(m => m.Text))); // the agent is told which gap is open
        Assert.Contains(run.Rows(LedgerKinds.Verify), e => e.Stage == "skeleton_gaps" && e.Outcome == "clean");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("off", false)]
    [InlineData("on", true)]
    public void The_policy_key_is_off_by_default_and_reads_off_or_on(string? word, bool expected)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, ".factory"));
            if (word is not null) File.WriteAllText(Path.Combine(dir, MergePolicyFile.RelativePath), $"codegen:\n  skeletons: {word}\n");
            Assert.Equal(expected, CodegenPolicyFile.Load(dir).Skeletons);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Any_other_word_is_refused()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, ".factory"));
            File.WriteAllText(Path.Combine(dir, MergePolicyFile.RelativePath), "codegen:\n  skeletons: maybe\n");
            Assert.Contains("codegen.skeletons: 'maybe' is not off|on", Assert.Throws<FactoryRejectedException>(() => CodegenPolicyFile.Load(dir)).Errors);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
