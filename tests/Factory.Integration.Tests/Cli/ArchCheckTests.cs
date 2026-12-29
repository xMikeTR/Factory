using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Xunit;
using FsCore = Factory.Core.Core;

namespace Factory.Integration.Tests.Cli;

/// `factory-s2 arch check`: the run's allow-list judge and ratchet on the working tree, against a frozen handover, with no run and no container.
public class ArchCheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("arch-check").FullName;
    private string Repo => Path.Combine(_root, "repo");

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static ElementSpec El(string id, string area) =>
        new(ElementId.NewElementId(id), id, FsCore.ToList([PathPatternModule.createOrFail(area)]), RiskLevel.Low, true,
            Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<string>.Some("Thin: the api owns the data"),
            Microsoft.FSharp.Collections.FSharpList<ElementGap>.Empty, Microsoft.FSharp.Core.FSharpOption<string>.None);

    private async Task<string> WriteHandoverAsync()
    {
        var b = await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), S2Config.Default, CancellationToken.None);
        var h = b.WithElements(El("a", "src/A/**"), El("b", "src/B/**")).WithDependencies(("a", []), ("b", []));
        var path = Path.Combine(_root, "handover.json");
        await File.WriteAllTextAsync(path, FsCore.HandoverJson(h));
        return path;
    }

    private static string Proj(params string[] refs) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" + string.Concat(refs.Select(r => $"<ProjectReference Include=\"{r}\" />")) + "</ItemGroup></Project>";

    private async Task SeedAsync(string aProject)
    {
        Directory.CreateDirectory(Path.Combine(Repo, "src", "A"));
        Directory.CreateDirectory(Path.Combine(Repo, "src", "B"));
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), aProject);
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "B", "B.csproj"), Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, ".gitignore"), ".factory/\n");
        foreach (var args in new[] { new[] { "init", "-q", "-b", "main" }, ["config", "user.name", "t"], ["config", "user.email", "t@localhost"], ["add", "-A"], ["commit", "-q", "-m", "base"] })
        {
            var r = await ProcessRunner.RunAsync("git", args, Repo, TimeSpan.FromSeconds(30));
            Assert.Equal(0, r.ExitCode);
        }
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string repo, params string[] flags)
    {
        var opts = new Dictionary<string, string>();
        for (var i = 0; i < flags.Length; i++)
            if (flags[i].StartsWith("--")) opts[flags[i][2..]] = i + 1 < flags.Length && !flags[i + 1].StartsWith("--") ? flags[++i] : "true";
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = await ArchCheck.RunAsync(["check"], opts, RepoMap.Parse([repo]), o, e, default);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task A_clean_tree_exits_0()
    {
        await SeedAsync(Proj());
        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync());
        Assert.Equal(0, code);
        Assert.Contains("arch check: ok (0 debt)", output);
    }

    [Fact]
    public async Task A_pair_the_base_branch_already_crossed_is_debt_and_exits_0()
    {
        await SeedAsync(Proj("../B/B.csproj"));
        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--json");
        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(output);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("new").EnumerateArray());
        Assert.Equal("a", doc.RootElement.GetProperty("debt")[0].GetProperty("from").GetString());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("handover").GetProperty("hash").GetString()));
    }

    [Fact]
    public async Task A_new_violation_exits_1_and_prints_the_edge_template()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));
        var handover = await WriteHandoverAsync();

        var (code, output, _) = await RunAsync(Repo, "--handover", handover);

        Assert.Equal(1, code);
        Assert.Contains("[EDGE a->b] src/A/A.csproj project reference to src/B/B.csproj", output);
        Assert.Contains("Why: a: Thin: the api owns the data. The design has no relationship a → b.", output);
        Assert.Contains("Fix: add the relationship in designc if it is intended (a new handover), or move the code.", output);
        Assert.Contains("Model: element a, element b; relationship a → b absent", output);

        var (_, json, _) = await RunAsync(Repo, "--handover", handover, "--json");
        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("b", doc.RootElement.GetProperty("new")[0].GetProperty("to").GetString());
    }

    [Fact]
    public async Task A_baseline_file_turns_a_new_pair_into_debt()
    {
        await SeedAsync(Proj());
        await File.WriteAllTextAsync(Path.Combine(Repo, "src", "A", "A.csproj"), Proj("../B/B.csproj"));
        var baseline = Path.Combine(_root, "baseline.json");
        await File.WriteAllTextAsync(baseline, """{"debt":[{"from":"a","to":"b"}]}""");

        var (code, output, _) = await RunAsync(Repo, "--handover", await WriteHandoverAsync(), "--baseline", baseline);

        Assert.Equal(0, code);
        Assert.Contains("debt: a -> b", output);
    }

    [Fact]
    public async Task A_missing_handover_exits_2()
    {
        await SeedAsync(Proj());
        var (code, _, err) = await RunAsync(Repo, "--handover", Path.Combine(_root, "nope"));
        Assert.Equal(2, code);
        Assert.Contains("handover not found", err);

        var (none, _, hint) = await RunAsync(Repo, "--registry", Path.Combine(_root, "no-registry"));
        Assert.Equal(2, none);
        Assert.Contains("no frozen handover found", hint);
    }
}
