using Xunit;
using Factory.Core;
using Factory.Harness.Registry;

namespace Factory.Integration.Tests.Registry;

public sealed class ReferenceBindingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "s2-rb-" + Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_root, "target");
    private string Legacy => Path.Combine(_root, "legacy");

    public ReferenceBindingsTests()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Legacy);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Reference Wpf => new("wpf", "legacy", Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public void Flags_are_key_equals_path_and_a_malformed_one_is_refused()
    {
        var ok = ReferenceBindings.Parse(["wpf=/a/b", "other=c:/x=y"]);
        Assert.Equal(["/a/b", "c:/x=y"], [ok.Bindings["wpf"], ok.Bindings["other"]]);
        Assert.Empty(ok.Errors);

        Assert.NotEmpty(ReferenceBindings.Parse(["nokey"]).Errors);
        Assert.NotEmpty(ReferenceBindings.Parse(["=/a"]).Errors);
        Assert.NotEmpty(ReferenceBindings.Parse(["wpf="]).Errors);
        Assert.NotEmpty(ReferenceBindings.Parse(["wpf=/a", "wpf=/b"]).Errors);
    }

    [Fact]
    public void A_matching_existing_directory_outside_the_repo_is_resolved_to_its_full_path()
    {
        var r = ReferenceBindings.Check([Wpf], new Dictionary<string, string> { ["wpf"] = Legacy }, Repo);

        Assert.Empty(r.Errors);
        Assert.Equal(Path.GetFullPath(Legacy), r.Paths["wpf"]);
    }

    [Fact]
    public void A_handover_key_with_no_path_fails()
    {
        var r = ReferenceBindings.Check([Wpf], new Dictionary<string, string>(), Repo);

        Assert.Contains(r.Errors, e => e.Contains("wpf") && e.Contains("--reference"));
    }

    [Fact]
    public void A_path_for_an_unknown_key_fails()
    {
        var r = ReferenceBindings.Check([], new Dictionary<string, string> { ["wpf"] = Legacy }, Repo);

        Assert.Contains(r.Errors, e => e.Contains("wpf") && e.Contains("not in the handover"));
    }

    [Fact]
    public void A_path_reached_through_a_symlinked_folder_into_the_repo_is_still_inside_it()
    {
        Directory.CreateDirectory(Path.Combine(Repo, "refs"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), Repo);

        var r = ReferenceBindings.Check([Wpf], new Dictionary<string, string> { ["wpf"] = Path.Combine(_root, "alias", "refs") }, Repo);

        Assert.Contains(r.Errors, e => e.Contains("inside the repo"));
    }

    [Fact]
    public void A_missing_path_a_file_and_a_path_inside_the_repo_fail()
    {
        var file = Path.Combine(_root, "f.txt");
        File.WriteAllText(file, "x");
        var inside = Path.Combine(Repo, "legacy-copy");
        Directory.CreateDirectory(inside);

        Assert.NotEmpty(ReferenceBindings.Check([Wpf], new Dictionary<string, string> { ["wpf"] = Path.Combine(_root, "nope") }, Repo).Errors);
        Assert.NotEmpty(ReferenceBindings.Check([Wpf], new Dictionary<string, string> { ["wpf"] = file }, Repo).Errors);
        Assert.Contains(ReferenceBindings.Check([Wpf], new Dictionary<string, string> { ["wpf"] = inside }, Repo).Errors, e => e.Contains("inside the repo"));
        Assert.Contains(ReferenceBindings.Check([Wpf], new Dictionary<string, string> { ["wpf"] = Repo }, Repo).Errors, e => e.Contains("inside the repo"));
    }

    private string Registry => Path.Combine(_root, "registry");

    private void WriteDesigncJson(string json)
    {
        Directory.CreateDirectory(Registry);
        File.WriteAllText(Path.Combine(Registry, "designc.json"), json);
    }

    private static readonly IReadOnlyDictionary<string, string> NoFlags = new Dictionary<string, string>();

    [Fact]
    public void A_key_with_no_flag_falls_back_to_designc_json_and_passes_the_same_checks()
    {
        WriteDesigncJson($$"""{ "references": { "wpf": { "kind": "legacy", "path": {{System.Text.Json.JsonSerializer.Serialize(Legacy)}} } } }""");

        var merged = ReferenceBindings.Merge([Wpf], NoFlags, Registry);
        var r = ReferenceBindings.Check([Wpf], merged.Bindings, Repo);

        Assert.Empty(r.Errors);
        Assert.Equal(Path.GetFullPath(Legacy), r.Paths["wpf"]);
        Assert.Equal(ReferenceBindings.RegistrySource, merged.Sources["wpf"]);
    }

    [Fact]
    public void A_relative_path_in_designc_json_is_resolved_against_the_registry()
    {
        WriteDesigncJson("""{ "references": { "wpf": { "kind": "legacy", "path": "../legacy" } } }""");

        var merged = ReferenceBindings.Merge([Wpf], NoFlags, Registry);
        var r = ReferenceBindings.Check([Wpf], merged.Bindings, Repo);

        Assert.Empty(r.Errors);
        Assert.Equal(Path.GetFullPath(Legacy), r.Paths["wpf"]);
    }

    [Fact]
    public void A_flag_wins_over_designc_json()
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        WriteDesigncJson("""{ "references": { "wpf": { "kind": "legacy", "path": "../legacy" } } }""");

        var merged = ReferenceBindings.Merge([Wpf], new Dictionary<string, string> { ["wpf"] = other }, Registry);

        Assert.Equal(other, merged.Bindings["wpf"]);
        Assert.Equal(ReferenceBindings.FlagSource, merged.Sources["wpf"]);
    }

    [Fact]
    public void A_designc_json_path_inside_the_repo_is_refused()
    {
        WriteDesigncJson($$"""{ "references": { "wpf": { "kind": "legacy", "path": {{System.Text.Json.JsonSerializer.Serialize(Repo)}} } } }""");

        var r = ReferenceBindings.Check([Wpf], ReferenceBindings.Merge([Wpf], NoFlags, Registry).Bindings, Repo);

        Assert.Contains(r.Errors, e => e.Contains("inside the repo"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json {")]
    [InlineData("""{ "references": { "other": { "kind": "legacy", "path": "../legacy" } } }""")]
    [InlineData("""{ "references": [] }""")]
    public void A_missing_unreadable_or_keyless_designc_json_keeps_the_error_and_points_at_the_setting(string? json)
    {
        if (json is not null) WriteDesigncJson(json);

        var r = ReferenceBindings.Check([Wpf], ReferenceBindings.Merge([Wpf], NoFlags, Registry).Bindings, Repo);

        var error = Assert.Single(r.Errors);
        Assert.Contains("pass --reference wpf=<folder>", error);
        Assert.Contains("set references.wpf.path in designc.json (designc: Settings", error);
    }

    private static Reference Amun => new("AmunRA", "legacy", Microsoft.FSharp.Core.FSharpOption<string>.None);

    [Fact]
    public void The_exact_shape_designc_writes_binds_a_key_of_another_case_and_a_second_key()
    {
        // designc Settings writes references as a map of {kind, path, label}; the handover key may differ in case from the config key.
        WriteDesigncJson("""
            {
              "model": "model/workspace.dsl",
              "references": {
                "AmunRa": { "kind": "legacy", "path": "../legacy", "label": "Amun RA UI" },
                "PricingSharp": { "kind": "legacy", "path": "../legacy" }
              }
            }
            """);
        var pricing = new Reference("PricingSharp", "legacy", Microsoft.FSharp.Core.FSharpOption<string>.None);

        var merged = ReferenceBindings.Merge([Amun, pricing], NoFlags, Registry);
        var r = ReferenceBindings.Check([Amun, pricing], merged.Bindings, Repo);

        Assert.Empty(r.Errors);
        Assert.Equal(Path.GetFullPath(Legacy), r.Paths["AmunRA"]);
        Assert.Equal(Path.GetFullPath(Legacy), r.Paths["PricingSharp"]);
    }

    [Theory]
    [InlineData("""{ "references": { "wpf": "../legacy" } }""")]
    [InlineData("""{ "references": { "wpf": { "folder": "../legacy" } } }""")]
    [InlineData("""{ "references": [ { "key": "wpf", "path": "../legacy" } ] }""")]
    [InlineData("""{ "references": [ { "name": "WPF", "folder": "../legacy" } ] }""")]
    public void Hand_edited_shapes_also_bind(string json)
    {
        WriteDesigncJson(json);

        var r = ReferenceBindings.Check([Wpf], ReferenceBindings.Merge([Wpf], NoFlags, Registry).Bindings, Repo);

        Assert.Empty(r.Errors);
        Assert.Equal(Path.GetFullPath(Legacy), r.Paths["wpf"]);
    }
}
