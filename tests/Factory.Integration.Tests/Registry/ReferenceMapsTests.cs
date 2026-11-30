using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2.Teams;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Registry;

using FactoryCore = Factory.Core.Core;

/// Reference code maps (designc >= 1cb376c): the reader, the brief section and the get_reference_map tool.
/// The fixture Fixtures/handover-refmap is real designc output (see FIXTURE.txt there).
public class ReferenceMapsTests : IDisposable
{
    private static readonly S2Config Config = new(["registry/**"]);
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover-refmap");
    private readonly List<string> _temps = [];

    private string Copy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-refmap-" + Guid.NewGuid().ToString("N"));
        CopyDir(Fixture, dir);
        _temps.Add(dir);
        return dir;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private static Task<Handover> Load(string dir) => new DesigncHandoverReader().LoadAsync(dir, Config, CancellationToken.None);

    private static Reference Ref(string key, string? map) => new(key, "legacy", map is null ? FSharpOption<string>.None : FSharpOption<string>.Some(map));

    public void Dispose() { foreach (var d in _temps) if (Directory.Exists(d)) Directory.Delete(d, recursive: true); }

    // ---- reader ----

    [Fact]
    public async Task A_map_that_is_a_listed_frozen_file_is_read_and_an_older_reference_without_one_still_parses()
    {
        var h = await Load(Fixture);

        Assert.Equal("references/legacy.map.json", Assert.Single(h.References).Map.Value);

        var yaml = Path.Combine(Copy(), "handover.yaml");
        var dir = Path.GetDirectoryName(yaml)!;
        File.WriteAllText(yaml, File.ReadAllText(yaml).Replace(",\"map\":\"references/legacy.map.json\"", ""));
        Assert.Null(Assert.Single((await Load(dir)).References).Map);
    }

    [Fact]
    public async Task A_map_that_is_not_among_the_frozen_files_is_rejected()
    {
        var dir = Copy();
        var yaml = Path.Combine(dir, "handover.yaml");
        File.WriteAllText(yaml, string.Join("\n", File.ReadAllLines(yaml).Where(l => !l.Contains("references/legacy.map.json\", hash"))) + "\n");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));

        Assert.Contains(e.Errors, x => x.Contains("map 'references/legacy.map.json' is not among the frozen files"));
    }

    [Theory]
    [InlineData("../elsewhere.json")]
    [InlineData("references/../references/legacy.map.json")]
    [InlineData("/etc/passwd")]
    public async Task A_map_with_dotdot_or_an_absolute_path_is_rejected(string map)
    {
        var dir = Copy();
        var yaml = Path.Combine(dir, "handover.yaml");
        File.WriteAllText(yaml, File.ReadAllText(yaml).Replace("\"map\":\"references/legacy.map.json\"", $"\"map\":\"{map}\""));

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));

        Assert.Contains(e.Errors, x => x.Contains("must be a relative path without '..'"));
    }

    [Fact]
    public async Task A_changed_map_fails_its_frozen_hash()
    {
        var dir = Copy();
        File.AppendAllText(Path.Combine(dir, "references", "legacy.map.json"), " ");

        var e = await Assert.ThrowsAsync<FactoryRejectedException>(() => Load(dir));

        Assert.Contains(e.Errors, x => x.Contains("references/legacy.map.json does not match its frozen hash"));
    }

    // ---- brief ----

    private static Handover WithReferences(Handover h, params (string Key, string? Map)[] refs)
    {
        var node = JsonNode.Parse(FactoryCore.HandoverJson(h))!.AsObject();
        node["references"] = new JsonArray(refs.Select(r =>
        {
            var o = new JsonObject { ["key"] = r.Key, ["kind"] = "legacy" };
            if (r.Map is not null) o["map"] = r.Map;
            return (JsonNode)o;
        }).ToArray());
        return FactoryCore.ParseHandover(node.ToJsonString());
    }

    private static async Task<Handover> BaseHandover() =>
        await new DesigncHandoverReader().LoadAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config([]), CancellationToken.None);

    [Fact]
    public async Task The_brief_has_a_Reference_maps_section_with_counts_only_when_a_reference_has_a_map()
    {
        var withMap = WithReferences(await BaseHandover(), ("legacy", "references/legacy.map.json"));

        var brief = Briefs.Task(withMap, Plans.Task("T-004"), [], null, null, null, referenceMapsFolder: Fixture).Text;

        Assert.Contains("## Reference maps", brief);
        Assert.Contains("- `legacy` (legacy): 2 elements, 1 endpoints", brief);
        Assert.Contains("`get_reference_map`", brief);
        Assert.Contains("not the design", brief);
        Assert.Contains("`read_reference`", brief);
        Assert.Contains("`--reference key=path`", brief);
    }

    [Fact]
    public async Task Without_a_map_the_brief_is_byte_identical_whether_or_not_a_maps_folder_is_given()
    {
        var plain = WithReferences(await BaseHandover(), ("wpf", null));
        var baseline = Briefs.Task(plain, Plans.Task("T-004"), [], "n", "f", "d").Text;

        Assert.Equal(baseline, Briefs.Task(plain, Plans.Task("T-004"), [], "n", "f", "d", referenceMapsFolder: Fixture).Text);
        Assert.DoesNotContain("## Reference maps", baseline);
        Assert.DoesNotContain("## Reference maps", Briefs.Task(await BaseHandover(), Plans.Task("T-004"), [], null, null, null, referenceMapsFolder: Fixture).Text);
    }

    [Fact]
    public async Task An_unparseable_or_missing_map_is_shown_as_unreadable_without_counts()
    {
        var folder = Copy();
        File.WriteAllText(Path.Combine(folder, "references", "legacy.map.json"), "{ not json");
        var h = WithReferences(await BaseHandover(), ("legacy", "references/legacy.map.json"), ("gone", "references/gone.map.json"));

        var brief = Briefs.Task(h, Plans.Task("T-004"), [], null, null, null, referenceMapsFolder: folder).Text;

        Assert.Contains("- `legacy` (legacy): map unreadable", brief);
        Assert.Contains("- `gone` (legacy): map unreadable", brief);
        Assert.DoesNotMatch(@"\d+ elements", brief);
    }

    [Fact]
    public async Task Freezing_a_handover_directory_keeps_the_map_beside_the_json_and_the_run_gets_a_copy_the_tool_reads()
    {
        var state = Directory.CreateTempSubdirectory("state-").FullName;
        _temps.Add(state);
        var json = await Factory.S2.HandoverInput.ResolveAsync(Fixture, state, default);
        var handover = FactoryCore.ParseHandover(await File.ReadAllTextAsync(json));

        var run = Path.Combine(state, "runs", "r1");
        Factory.S2.HandoverInput.CopyReferenceMapsToRun(handover, json, run);

        var ws = Workspace(Factory.S2.HandoverInput.RunMapsFolder(run), [.. handover.References]);
        Assert.Equal(File.ReadAllText(Path.Combine(Fixture, "references", "legacy.map.json")), ws.GetReferenceMap("legacy"));
    }

    // ---- tool ----

    private ScopedWorkspace Workspace(string folder, params Reference[] refs) =>
        new(Path.GetTempPath(), [], [], [], new TurnSignals(), referenceMaps: new ReferenceMapSource(folder, refs));

    [Fact]
    public void The_tool_returns_the_frozen_map_text_for_a_mapped_key()
    {
        var ws = Workspace(Fixture, Ref("legacy", "references/legacy.map.json"));

        Assert.Equal(File.ReadAllText(Path.Combine(Fixture, "references", "legacy.map.json")), ws.GetReferenceMap("legacy"));
    }

    [Fact]
    public void The_tool_refuses_an_unknown_key_and_a_key_without_a_map()
    {
        var ws = Workspace(Fixture, Ref("legacy", "references/legacy.map.json"), Ref("bare", null));

        var unknown = ws.GetReferenceMap("web");
        var bare = ws.GetReferenceMap("bare");

        Assert.StartsWith("ERROR: no reference 'web'", unknown);
        Assert.StartsWith("ERROR: reference 'bare' has no map", bare);
        Assert.DoesNotContain("elements", unknown + bare);
    }

    [Fact]
    public void The_tool_never_leaves_the_handover_folder()
    {
        var folder = Copy();
        var secret = Path.Combine(Path.GetDirectoryName(folder)!, Path.GetFileName(folder) + "-secret.json");
        File.WriteAllText(secret, "{\"secret\":1}");
        _temps.Add(secret);
        File.CreateSymbolicLink(Path.Combine(folder, "references", "link.map.json"), secret);

        foreach (var map in new[] { "../" + Path.GetFileName(secret), secret, "references/link.map.json", "references/../../" + Path.GetFileName(secret) })
        {
            var text = Workspace(folder, Ref("legacy", map)).GetReferenceMap("legacy");
            Assert.StartsWith("DENIED", text);
            Assert.DoesNotContain("secret", text);
        }
    }

    [Fact]
    public void The_tool_is_capped_like_other_tool_output()
    {
        var folder = Copy();
        File.WriteAllText(Path.Combine(folder, "references", "legacy.map.json"), new string('x', 250_000));

        var text = Workspace(folder, Ref("legacy", "references/legacy.map.json")).GetReferenceMap("legacy");

        Assert.EndsWith("…(truncated)", text);
        Assert.True(text.Length < 201_000);
    }

    [Fact]
    public void The_tool_goes_to_the_planner_and_the_builders_and_only_when_a_reference_has_a_map()
    {
        string[] names(IEnumerable<Microsoft.Extensions.AI.AITool> t) => t.Select(x => x.Name).ToArray();
        using var schema = JsonDocument.Parse("{\"type\":\"object\"}");
        var mapped = Workspace(Fixture, Ref("legacy", "references/legacy.map.json"));
        var bare = Workspace(Fixture, Ref("legacy", null));

        Assert.Contains("get_reference_map", names(mapped.PlannerTools(schema.RootElement, _ => [])));
        Assert.Contains("get_reference_map", names(mapped.ImplementerTools()));
        Assert.Contains("get_reference_map", names(mapped.TestAuthorTools()));
        Assert.DoesNotContain("get_reference_map", names(mapped.ReviewerTools()));
        Assert.DoesNotContain("get_reference_map", names(mapped.ReadOnlyTools()));
        Assert.DoesNotContain("get_reference_map", names(mapped.QaAuthorTools()));
        Assert.DoesNotContain("get_reference_map", names(bare.ImplementerTools()));
        Assert.DoesNotContain("get_reference_map", names(bare.PlannerTools(schema.RootElement, _ => [])));
    }
}
