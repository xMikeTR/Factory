using System.Text.Json.Nodes;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// The shipped preview kit (kit/), its manifest, the fixture's copy of it, and `factory-s2 kit add|status`.
public class KitCommandTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("kit-test-").FullName;
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } GC.SuppressFinalize(this); }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Factory.S2", "Program.cs"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found above the test output");
    }

    private static string Kit => Path.Combine(RepoRoot(), "kit");

    // A small made-up kit, so the command is tested without the real files.
    private string FakeKit(int version = 2)
    {
        var kit = Path.Combine(_tmp, "kit");
        Directory.CreateDirectory(Path.Combine(kit, "ui-contract", "preview", "sub"));
        File.WriteAllText(Path.Combine(kit, "VERSION"), version + "\n");
        File.WriteAllText(Path.Combine(kit, "ui-contract", "preview", "a.ts"), "export const a = 1;\n");
        File.WriteAllText(Path.Combine(kit, "ui-contract", "preview", "sub", "b.ts"), "export const b = 2;\n");
        WriteManifest(kit);
        return kit;
    }

    private static void WriteManifest(string kit)
    {
        var dir = Path.Combine(kit, "ui-contract", "preview");
        File.WriteAllLines(Path.Combine(kit, "MANIFEST.sha256"), Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order()
            .Select(f => KitCommand.Sha256(f) + "  ui-contract/preview/" + Path.GetRelativePath(dir, f).Replace('\\', '/')));
    }

    private string App()
    {
        var app = Path.Combine(_tmp, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "keep.txt"), "mine");
        return app;
    }

    private static (int Exit, string Out, string Err) Run(string kit, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = KitCommand.Run(args, kit, o, e);
        return (code, o.ToString().Trim(), e.ToString().Trim());
    }

    private static JsonNode Json(string s) => JsonNode.Parse(s)!;
    private static string PreviewFile(string app, string rel) => Path.Combine(app, "ui-contract", "preview", rel);

    [Fact]
    public void Shipped_manifest_matches_the_files_and_version_is_an_integer()
    {
        Assert.True(int.TryParse(File.ReadAllText(Path.Combine(Kit, "VERSION")).Trim(), out var v) && v >= 1);
        var listed = File.ReadAllLines(Path.Combine(Kit, "MANIFEST.sha256")).Where(l => l.Length > 0)
            .Select(l => l.Split("  ", 2)).ToDictionary(p => p[1], p => p[0]);
        var previewDir = Path.Combine(Kit, "ui-contract", "preview");
        var actual = Directory.EnumerateFiles(previewDir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => "ui-contract/preview/" + Path.GetRelativePath(previewDir, f).Replace('\\', '/'), KitCommand.Sha256);
        Assert.Equal(actual.OrderBy(x => x.Key), listed.OrderBy(x => x.Key));
        Assert.DoesNotContain(listed.Keys, k => k.EndsWith("registry.ts", StringComparison.Ordinal));
    }

    [Fact]
    public void Fixture_copy_of_the_kit_is_byte_equal_to_kit()
    {
        var fixture = Path.Combine(RepoRoot(), "tests", "Factory.Integration.Tests", "Fixtures", "ui-preview-app", "app", "ui-contract", "preview");
        foreach (var (rel, path) in KitCommand.Shipped(Kit))
            Assert.True(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Path.Combine(fixture, rel))), $"{rel} differs from kit/");
        Assert.Equal(KitCommand.Shipped(Kit).Count, Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public void The_kit_is_copied_next_to_the_host()
    {
        Assert.True(File.Exists(Path.Combine(KitCommand.ShippedRoot, "VERSION")));
        Assert.True(File.Exists(Path.Combine(KitCommand.ShippedRoot, "ui-contract", "preview", "vitest-ui.tsx")));
    }

    [Fact]
    public void Status_is_missing_for_an_app_without_the_kit()
    {
        var r = Run(FakeKit(), "status", "--app", App(), "--json");
        Assert.Equal(0, r.Exit);
        var j = Json(r.Out);
        Assert.Equal("missing", (string?)j["state"]);
        Assert.Equal(2, (int?)j["factory_version"]);
        Assert.Null(j["app_version"]);
        Assert.Empty(j["edited"]!.AsArray());
    }

    [Fact]
    public void Add_writes_only_the_preview_folder_and_status_is_then_current()
    {
        var kit = FakeKit(); var app = App();
        var r = Run(kit, "add", "--app", app, "--json");
        Assert.True(r.Exit == 0, r.Err);
        Assert.Equal("""{"ok":true,"state":"current","factory_version":2,"app_version":2,"edited":[]}""", r.Out);
        Assert.Equal("export const b = 2;\n", File.ReadAllText(PreviewFile(app, "sub/b.ts")));
        Assert.Equal("2", File.ReadAllText(PreviewFile(app, "KIT_VERSION")).Trim());
        Assert.Equal((string?[])["keep.txt", "ui-contract"], Directory.GetFileSystemEntries(app).Select(Path.GetFileName).Order());
        Assert.Equal((string?[])["preview"], Directory.GetFileSystemEntries(Path.Combine(app, "ui-contract")).Select(Path.GetFileName));
        var s = Json(Run(kit, "status", "--app", app, "--json").Out);
        Assert.Equal("current", (string?)s["state"]);
        Assert.Equal(2, (int?)s["app_version"]);
    }

    [Fact]
    public void Add_refuses_a_differing_file_without_update_and_changes_nothing()
    {
        var kit = FakeKit(); var app = App();
        Run(kit, "add", "--app", app);
        File.WriteAllText(PreviewFile(app, "a.ts"), "// local edit\n");
        File.Delete(PreviewFile(app, "sub/b.ts"));
        var r = Run(kit, "add", "--app", app, "--json");
        Assert.Equal(1, r.Exit);
        var j = Json(r.Out);
        Assert.False((bool?)j["ok"]);
        Assert.Equal("edited", (string?)j["state"]);
        Assert.Equal(2, (int?)j["app_version"]);
        Assert.Equal((string?[])["a.ts"], j["edited"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("// local edit\n", File.ReadAllText(PreviewFile(app, "a.ts")));
        Assert.False(File.Exists(PreviewFile(app, "sub/b.ts")));
    }

    [Fact]
    public void A_link_under_the_preview_folder_is_refused_and_nothing_is_written_through_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var kit = FakeKit(); var app = App();
        var outside = Directory.CreateDirectory(Path.Combine(_tmp, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "keep");
        // a linked folder in the path
        Directory.CreateDirectory(Path.Combine(app, "ui-contract"));
        Directory.CreateSymbolicLink(PreviewDir(app), outside);
        var folder = Run(kit, "add", "--app", app);
        Assert.Equal(1, folder.Exit);
        Assert.Contains("symbolic link", folder.Err);
        Assert.Equal((string?[])["victim.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
        Assert.Equal(2, Run(kit, "status", "--app", app, "--json").Exit);
        Directory.Delete(PreviewDir(app));
        // a linked file, and a dangling one
        Directory.CreateDirectory(PreviewDir(app));
        File.CreateSymbolicLink(PreviewFile(app, "a.ts"), Path.Combine(outside, "victim.txt"));
        File.CreateSymbolicLink(PreviewFile(app, "KIT_VERSION"), Path.Combine(outside, "not-yet.txt"));
        Assert.Equal(1, Run(kit, "add", "--app", app, "--update").Exit);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "victim.txt")));
        Assert.False(File.Exists(Path.Combine(outside, "not-yet.txt")));
    }

    // A soft hyphen is ignorable to a culture-sensitive StartsWith (ICU), so "\u00AD--json" would read as "--json" there; ordinal does not.
    [Fact]
    public void ParseOptions_does_not_take_a_token_with_a_leading_soft_hyphen_as_a_flag()
    {
        var o = Factory.S2.CliOptions.ParseOptions(["\u00AD--json", "--app", "x"]);
        Assert.Equal(["app"], o.Keys);
        Assert.Equal("x", o["app"]);
    }

    [Fact]
    public void ParseOptions_takes_a_token_with_a_leading_soft_hyphen_as_a_value()
    {
        var o = Factory.S2.CliOptions.ParseOptions(["--update", "\u00AD--json"]);
        Assert.Equal("\u00AD--json", o["update"]);
        Assert.False(o.ContainsKey("json"));
    }

    private static string PreviewDir(string app) => Path.Combine(app, "ui-contract", "preview");

    [Fact]
    public void Status_edited_when_same_version_and_a_file_differs()
    {
        var kit = FakeKit(); var app = App();
        Run(kit, "add", "--app", app);
        File.WriteAllText(PreviewFile(app, "sub/b.ts"), "// mine\n");
        var j = Json(Run(kit, "status", "--app", app, "--json").Out);
        Assert.Equal("edited", (string?)j["state"]);
        Assert.Equal((string?[])["sub/b.ts"], j["edited"]!.AsArray().Select(x => (string?)x));
    }

    [Fact]
    public void Status_behind_when_the_app_version_is_older_and_update_brings_it_current()
    {
        var kit = FakeKit(version: 1); var app = App();
        Run(kit, "add", "--app", app);
        File.WriteAllText(Path.Combine(kit, "ui-contract", "preview", "a.ts"), "export const a = 99;\n");
        File.WriteAllText(Path.Combine(kit, "VERSION"), "2\n");
        WriteManifest(kit);
        var j = Json(Run(kit, "status", "--app", app, "--json").Out);
        Assert.Equal("behind", (string?)j["state"]);
        Assert.Equal(1, (int?)j["app_version"]);
        Assert.Equal((string?[])["a.ts"], j["edited"]!.AsArray().Select(x => (string?)x));
        Assert.Equal(1, Run(kit, "add", "--app", app).Exit);
        Assert.Equal(0, Run(kit, "add", "--app", app, "--update").Exit);
        Assert.Equal("current", (string?)Json(Run(kit, "status", "--app", app, "--json").Out)["state"]);
    }

    [Fact]
    public void Update_with_a_value_is_not_consent_to_overwrite()
    {
        var kit = FakeKit(); var app = App();
        Run(kit, "add", "--app", app);
        File.WriteAllText(PreviewFile(app, "a.ts"), "// mine\n");
        Assert.Equal(2, Run(kit, "add", "--app", app, "--update", "false").Exit);
        Assert.Equal("// mine\n", File.ReadAllText(PreviewFile(app, "a.ts")));
        Assert.Equal(2, Run(kit, "add", "--app", app, "--update", "true").Exit);
        Assert.Equal(2, Run(kit, "add", "--app", app, "--update", "x").Exit);
        Assert.Equal(2, Run(kit, "add", "--app", app, "--update=x").Exit);
        Assert.Equal(2, Run(kit, "add", "--app", app, "--update", "false", "--update").Exit);
        Assert.Equal("// mine\n", File.ReadAllText(PreviewFile(app, "a.ts")));
        Assert.Equal(0, Run(kit, "add", "--app", app, "--update").Exit);
    }

    [Fact]
    public void A_hard_linked_file_outside_the_folder_is_not_truncated()
    {
        if (OperatingSystem.IsWindows()) return;
        var kit = FakeKit(); var app = App();
        Run(kit, "add", "--app", app);
        var outside = Path.Combine(_tmp, "shared-version.txt");
        File.Delete(PreviewFile(app, "KIT_VERSION"));
        File.WriteAllText(outside, "someone else's file\n");
        Assert.Equal(0, link(Utf8Z(outside), Utf8Z(PreviewFile(app, "KIT_VERSION"))));
        Assert.Equal(0, Run(kit, "add", "--app", app).Exit);
        Assert.Equal("someone else's file\n", File.ReadAllText(outside));
        Assert.Equal("2", File.ReadAllText(PreviewFile(app, "KIT_VERSION")).Trim());
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int link(byte[] oldpath, byte[] newpath);

    private static byte[] Utf8Z(string s) => System.Text.Encoding.UTF8.GetBytes(s + "\0");

    [Fact]
    public void A_folder_where_a_kit_file_goes_is_refused_before_anything_is_written()
    {
        var kit = FakeKit(); var app = App();
        Directory.CreateDirectory(PreviewFile(app, "sub/b.ts"));
        var r = Run(kit, "add", "--app", app, "--json");
        Assert.Equal(1, r.Exit);
        Assert.Contains("ui-contract/preview/sub/b.ts", r.Out);
        Assert.False(File.Exists(PreviewFile(app, "a.ts")));
        Assert.False(File.Exists(PreviewFile(app, "KIT_VERSION")));
        // and a folder in the place of KIT_VERSION, and a file where a folder goes
        Directory.Delete(PreviewFile(app, "sub/b.ts"));
        Directory.Delete(PreviewFile(app, "sub"));
        File.WriteAllText(PreviewFile(app, "sub"), "x");
        Assert.Equal(1, Run(kit, "add", "--app", app).Exit);
        Assert.False(File.Exists(PreviewFile(app, "a.ts")));
        File.Delete(PreviewFile(app, "sub"));
        Directory.CreateDirectory(PreviewFile(app, "KIT_VERSION"));
        Assert.Equal(1, Run(kit, "add", "--app", app).Exit);
        Assert.False(File.Exists(PreviewFile(app, "a.ts")));
    }

    [Fact]
    public void The_manifest_is_the_file_list_and_a_mismatch_makes_the_kit_unusable()
    {
        var kit = FakeKit(); var app = App();
        File.WriteAllText(Path.Combine(kit, "ui-contract", "preview", "a.ts~"), "backup\n"); // not in the manifest
        Assert.Equal(0, Run(kit, "add", "--app", app).Exit);
        Assert.False(File.Exists(PreviewFile(app, "a.ts~")));
        Assert.Equal("current", (string?)Json(Run(kit, "status", "--app", app, "--json").Out)["state"]);
        File.WriteAllText(Path.Combine(kit, "ui-contract", "preview", "a.ts"), "export const a = 5;\n"); // no longer matches
        var r = Run(kit, "status", "--app", app);
        Assert.Equal(2, r.Exit);
        Assert.Contains("MANIFEST.sha256", r.Err);
        File.Delete(Path.Combine(kit, "ui-contract", "preview", "a.ts")); // listed but missing
        Assert.Equal(2, Run(kit, "add", "--app", app).Exit);
    }

    [Fact]
    public void Line_endings_alone_do_not_make_an_installed_kit_edited()
    {
        var kit = FakeKit(); var app = App();
        Run(kit, "add", "--app", app);
        foreach (var f in new[] { "a.ts", "sub/b.ts" })
            File.WriteAllText(PreviewFile(app, f), File.ReadAllText(PreviewFile(app, f)).Replace("\n", "\r\n"));
        Assert.Equal("current", (string?)Json(Run(kit, "status", "--app", app, "--json").Out)["state"]);
        Assert.Equal(0, Run(kit, "add", "--app", app).Exit);
        File.WriteAllText(PreviewFile(app, "a.ts"), "export const a = 7;\r\n");
        Assert.Equal("edited", (string?)Json(Run(kit, "status", "--app", app, "--json").Out)["state"]);
    }

    [Theory]
    [InlineData("ui-contract")]
    [InlineData("ui-contract/preview")]
    public void A_file_where_the_preview_folder_or_its_parent_goes_is_refused_with_exit_1_and_named(string blocker)
    {
        var kit = FakeKit(); var app = App();
        var path = Path.Combine(app, blocker);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a folder");
        var r = Run(kit, "add", "--app", app);
        Assert.Equal(1, r.Exit);
        Assert.Contains(blocker, r.Out);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Usage_errors_exit_2()
    {
        var kit = FakeKit();
        Assert.Equal(2, Run(kit).Exit);
        Assert.Equal(2, Run(kit, "frobnicate", "--app", App()).Exit);
        Assert.Equal(2, Run(kit, "status", "--json").Exit);
        Assert.Equal(2, Run(kit, "add", "--app", Path.Combine(_tmp, "nope")).Exit);
        Assert.Equal(2, Run(Path.Combine(_tmp, "nokit"), "add", "--app", App()).Exit);
    }

    [Fact]
    public void The_real_kit_adds_and_reports_current()
    {
        var app = App();
        Assert.Equal(0, Run(Kit, "add", "--app", app).Exit);
        var j = Json(Run(Kit, "status", "--app", app, "--json").Out);
        Assert.Equal("current", (string?)j["state"]);
        Assert.Equal(KitCommand.Shipped(Kit).Count + 1, Directory.EnumerateFiles(PreviewFile(app, ""), "*", SearchOption.AllDirectories).Count());
    }
}
