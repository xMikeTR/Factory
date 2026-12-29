using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Sandbox;
using Factory.S2.Git;
using Factory.S2.Quality;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// `factory-s2 arch check [--handover <dir>] [--repo <alias>=<path>] [--baseline <file>] [--json]`: the run's allow-list judge and ratchet
/// (`AllowedEdges`) over the current working tree, against the last frozen handover. No run, no model, no container.
/// Judged: project references (always) and TS/JS imports (when `depcruise` is on the PATH). Type use across assemblies needs a build,
/// so only a run judges it. Exit 0 clean or debt only, 1 a new violation, 2 usage error or no handover.
public static class ArchCheck
{
    private const string Snapshot = "arch-check";
    private static readonly string[] TsExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"];

    public static async Task<int> RunAsync(string[] args, IReadOnlyDictionary<string, string> opts, RepoMap repos, TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (args.FirstOrDefault() != "check") { error.WriteLine("usage: factory-s2 arch check [--handover <dir>] [--repo <alias>=<path>] [--baseline <file>] [--json]"); return 2; }
        var json = opts.ContainsKey("json");
        var repoPath = Path.GetFullPath(repos.Primary ?? ".");
        var alias = repos.Named.Count > 0 ? repos.Named.Keys.First() : null;
        var settings = FactorySettings.FromEnvironment(repoPath, opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));

        var source = opts.GetValueOrDefault("handover") is { Length: > 0 } given && given != "true" ? given : LastFrozen(settings);
        if (source is null || !(Directory.Exists(source) || File.Exists(source)))
        {
            error.WriteLine(source is null
                ? "no frozen handover found: pass --handover <dir> (or --registry <dir> with a handovers/ folder)"
                : $"handover not found: {source}");
            return 2;
        }

        Handover handover;
        string handoverJson;
        try
        {
            handoverJson = Path.GetFullPath(await HandoverInput.ResolveAsync(source, settings.StateDir, ct));
            handover = Core.ParseHandover(await File.ReadAllTextAsync(handoverJson, ct));
        }
        catch (FactoryRejectedException e) { error.WriteLine($"handover {source} is not usable: {e.Message}"); return 2; }
        var hash = HashOf(source, handoverJson);

        IReadOnlyList<(string From, string To)>? baselinePairs = null;
        if (opts.GetValueOrDefault("baseline") is { Length: > 0 } baselineFile && baselineFile != "true")
        {
            if (!File.Exists(baselineFile)) { error.WriteLine($"baseline file not found: {baselineFile}"); return 2; }
            try { baselinePairs = ReadBaseline(await File.ReadAllTextAsync(baselineFile, ct)); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { error.WriteLine($"baseline file {baselineFile} is not readable: {e.Message}"); return 2; }
        }

        var notes = new List<string>();
        var git = new GitWorkspace(repoPath, settings.StateDir);
        var (before, now) = await JudgeAsync(handover, alias, repoPath, git, settings.BaseBranch, baselinePairs, notes, ct);
        var (b, c) = (Core.ToList(before), Core.ToList(now));
        var fresh = AllowedEdges.newSince(b, c).ToList();
        var debt = AllowedEdges.debt(b, c).Select(p => (p.Item1, p.Item2)).ToList();

        output.Write(json ? ToJson(handover, fresh, debt, source, hash, notes) + "\n" : ToText(handover, fresh, debt, notes));
        return fresh.Count == 0 ? 0 : 1;
    }

    /// The same handover the run would start from: the newest frozen one in the registry, else the newest already frozen into the state folder.
    private static string? LastFrozen(FactorySettings settings)
    {
        if (StaleHandover.Newest(settings.RegistryPath) is { } dir) return dir;
        var frozen = Path.Combine(settings.StateDir, "handovers");
        return Directory.Exists(frozen)
            ? Directory.EnumerateFiles(frozen, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    private static string HashOf(string source, string handoverJson) =>
        DesigncHandoverReader.Hash16(File.ReadAllText(Directory.Exists(source) && File.Exists(Path.Combine(source, "handover.yaml")) ? Path.Combine(source, "handover.yaml") : handoverJson));

    /// A baseline file lists the element pairs to treat as debt: `{"debt":[{"from","to"}]}` (a saved `--json` output) or a bare array of the same.
    public static IReadOnlyList<(string From, string To)> ReadBaseline(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("debt");
        return list.EnumerateArray().Select(p => (p.GetProperty("from").GetString()!, p.GetProperty("to").GetString()!)).ToList();
    }

    private static async Task<(IReadOnlyList<AllowViolation> Before, IReadOnlyList<AllowViolation> Now)> JudgeAsync(
        Handover handover, string? alias, string repoPath, GitWorkspace git, string baseBranch, IReadOnlyList<(string From, string To)>? pairs, List<string> notes, CancellationToken ct)
    {
        BaselineCheckout? checkout = null;
        try
        {
            if (pairs is null)
            {
                if (await git.BaseHasRefAsync(baseBranch, ct)) checkout = await git.BaselineCheckoutAsync(Snapshot, ct, baseBranch);
                else notes.Add($"base branch '{baseBranch}' not found: nothing is treated as debt");
            }
            var before = new List<AllowViolation>();
            var now = new List<AllowViolation>();
            var kindOf = QualityGate.FsOption(alias);

            var current = ProjectEdges(repoPath);
            now.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.ProjectReference, Core.ToList(current)));
            if (checkout is not null) before.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.ProjectReference, Core.ToList(ProjectEdges(checkout.Path))));

            if (handover.Elements.Count(e => alias is null || e.Repo?.Value == alias) >= 2 && HasTsFiles(repoPath))
            {
                if (ExecutableLookup.FindOnProcessPath("depcruise") is null) notes.Add("TS/JS imports not judged: depcruise is not on the PATH");
                else
                {
                    await using var sandbox = new LocalSandbox();
                    now.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.Import, Core.ToList(await TsImportEdges.ReadAsync(sandbox, repoPath, ct))));
                    if (checkout is not null)
                        before.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.Import, Core.ToList(await TsImportEdges.ReadAsync(sandbox, checkout.Path, ct))));
                }
            }
            if (pairs is not null)
                before.AddRange(pairs.Select(p => new AllowViolation(EdgeKind.ProjectReference, new CodeEdge("", ""), ElementId.NewElementId(p.From), ElementId.NewElementId(p.To))));
            return (before, now);
        }
        finally { if (checkout is not null) await checkout.DisposeAsync(); }
    }

    private static bool Skipped(string rel) => rel.Split('/', '\\').Any(s => s is "bin" or "obj" or "node_modules" or ".git" or ".factory");

    private static bool HasTsFiles(string root) =>
        Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Any(f => TsExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !Skipped(Path.GetRelativePath(root, f)));

    private static List<CodeEdge> ProjectEdges(string root) =>
        Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(rel => (rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)) && !Skipped(rel))
            .SelectMany(rel => CsprojEdges.Read(rel, File.ReadAllText(Path.Combine(root, rel))))
            .ToList();

    private static string KindName(EdgeKind k) => k.IsProjectReference ? "project" : k.IsAssemblyUse ? "assembly" : "import";

    private static string ToText(Handover h, List<AllowViolation> fresh, List<(ElementId, ElementId)> debt, List<string> notes)
    {
        var sb = new StringBuilder();
        foreach (var v in fresh) sb.Append(AllowedEdges.explain(h, v)).Append("\n\n");
        foreach (var (from, to) in debt) sb.Append($"debt: {from.Value} -> {to.Value} (already crossed on the baseline)\n");
        foreach (var n in notes) sb.Append($"note: {n}\n");
        sb.Append(fresh.Count == 0 ? $"arch check: ok ({debt.Count} debt)\n" : $"arch check: {fresh.Count} new violation{(fresh.Count == 1 ? "" : "s")}, {debt.Count} debt\n");
        return sb.ToString();
    }

    private static string ToJson(Handover h, List<AllowViolation> fresh, List<(ElementId, ElementId)> debt, string source, string hash, List<string> notes) =>
        JsonSerializer.Serialize(new
        {
            ok = fresh.Count == 0,
            @new = fresh.Select(v => new
            {
                from = v.FromElement.Value, to = v.ToElement.Value, kind = KindName(v.Kind), source = v.Edge.Source, target = v.Edge.Target,
                text = AllowedEdges.explain(h, v),
            }),
            debt = debt.Select(p => new { from = p.Item1.Value, to = p.Item2.Value }),
            handover = new { path = Path.GetFullPath(source), hash },
            notes,
        }, new JsonSerializerOptions { WriteIndented = false });
}
