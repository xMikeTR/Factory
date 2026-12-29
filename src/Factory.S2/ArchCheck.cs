using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Sandbox;
using Factory.S2.Git;
using Factory.S2.Quality;
using Microsoft.FSharp.Collections;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// `factory-s2 arch check [--handover <dir>] [--repo <alias>=<path>] [--baseline <file>] [--json]`: the run's allow-list judge and ratchet
/// (`AllowedEdges`) over the current working tree, against the last frozen handover. No run, no model, no container.
/// Judged: project references (always) and TS/JS imports (when `depcruise` is on the PATH). Type use across assemblies needs a build,
/// so only a run judges it. `--since <ref>` (IC7) also fails on debt in a file changed in the working tree since that ref: touched files leave clean. Exit 0 clean or debt only, 1 a new violation, 2 usage error or no handover.
public static class ArchCheck
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private const string Snapshot = "arch-check";
    private static readonly string[] TsExtensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"];

    public static async Task<int> RunAsync(string[] args, IReadOnlyDictionary<string, string> opts, RepoMap repos, TextWriter output, TextWriter error, CancellationToken ct, string? scratchRoot = null)
    {
        const string Usage = "usage: factory-s2 arch check [--handover <dir>] [--repo [<alias>=]<path>] [--baseline <file>] [--base <branch>] [--since <ref>] [--json]";
        if (args.FirstOrDefault() != "check") { await error.WriteLineAsync(Usage); return 2; }
        // A value flag given without its value is a usage error, never a silent default.
        foreach (var flag in new[] { "handover", "baseline", "base", "registry", "since" })
            if (opts.TryGetValue(flag, out var v) && (v is "true" or ""))
            { await error.WriteLineAsync($"--{flag} needs a value\n{Usage}"); return 2; }
        try { return await CheckAsync(opts, repos, output, error, scratchRoot, ct); }
        catch (OperationCanceledException) { throw; }
        // Anything unexpected (git failed, a file vanished) is not "a new violation": exit 2, so a CI gate cannot mistake it for exit 1.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or FactoryRejectedException or System.ComponentModel.Win32Exception or System.Xml.XmlException)
        { await error.WriteLineAsync($"arch check failed: {e.Message}"); return 2; }
    }

    private static async Task<int> CheckAsync(IReadOnlyDictionary<string, string> opts, RepoMap repos, TextWriter output, TextWriter error, string? scratchRoot, CancellationToken ct)
    {
        var json = opts.ContainsKey("json");
        // `--repo Api=.. --repo Ui=..`: every named repo is judged with its own elements; one plain path (or none) judges all elements.
        var targets = repos.Named.Count > 0
            ? repos.Named.Select(r => ((string?)r.Key, Path.GetFullPath(r.Value))).ToList()
            : [((string?)null, Path.GetFullPath(repos.Primary ?? "."))];
        var repoPath = targets[0].Item2;
        var settings = FactorySettings.FromEnvironment(repoPath, opts.GetValueOrDefault("registry"), opts.GetValueOrDefault("base"));

        var source = opts.GetValueOrDefault("handover") ?? LastFrozen(settings);
        if (source is null || !(Directory.Exists(source) || File.Exists(source)))
        {
            await error.WriteLineAsync(source is null
                ? "no frozen handover found: pass --handover <dir> (or --registry <dir> with a handovers/ folder)"
                : $"handover not found: {source}");
            return 2;
        }

        // Read-only: a handover directory is read in memory, not frozen into <repo>/.factory/handovers/ as `run` does.
        Handover handover;
        try
        {
            handover = Directory.Exists(source)
                ? await new DesigncHandoverReader().LoadAsync(source, S2Config.Default, ct)
                : Core.ParseHandover(await File.ReadAllTextAsync(source, ct));
        }
        catch (FactoryRejectedException e) { await error.WriteLineAsync($"handover {source} is not usable: {e.Message}"); return 2; }
        var hash = HashOf(source);

        IReadOnlyList<(string From, string To)>? baselinePairs = null;
        if (opts.GetValueOrDefault("baseline") is { } baselineFile)
        {
            if (!File.Exists(baselineFile)) { await error.WriteLineAsync($"baseline file not found: {baselineFile}"); return 2; }
            try { baselinePairs = ReadBaseline(await File.ReadAllTextAsync(baselineFile, ct)); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { await error.WriteLineAsync($"baseline file {baselineFile} is not readable: {e.Message}"); return 2; }
        }

        // A repo alias that names no element would judge nothing and pass: stop, and say what the handover knows.
        var known = handover.Elements.Select(e => e.Repo?.Value).Where(r => r is not null).Distinct().OrderBy(r => r, StringComparer.Ordinal).ToList();
        foreach (var (alias, _) in targets)
            if (alias is not null && !known.Contains(alias))
            {
                await error.WriteLineAsync($"repo alias '{alias}' matches no element of the handover; known aliases: {(known.Count == 0 ? "(none: the handover's elements name no repo)" : string.Join(", ", known))}");
                return 2;
            }
        var explicitBase = opts.ContainsKey("base");

        var notes = new List<string>();
        var before = new List<AllowViolation>();
        var now = new List<AllowViolation>();
        var legacy = new List<AllowViolation>(); // IC7: debt in a file changed since --since, no longer excused
        // The baseline checkout lives in a scratch folder, so the check leaves nothing under <repo>/.factory.
        var scratch = (scratchRoot is null ? Directory.CreateTempSubdirectory("arch-check-") : Directory.CreateDirectory(Path.Combine(scratchRoot, "arch-check-" + Guid.NewGuid().ToString("N")))).FullName;
        try
        {
            foreach (var (alias, path) in targets)
            {
                var (b, n) = await JudgeAsync(handover, alias, path, new GitWorkspace(path, scratch, alias), settings.BaseBranch, explicitBase, baselinePairs, notes, ct);
                before.AddRange(b);
                now.AddRange(n);
                if (opts.GetValueOrDefault("since") is { } since)
                {
                    var touched = await new GitWorkspace(path, scratch, alias).PathsSinceAsync(since, ct);
                    legacy.AddRange(TouchedClean.blockingEdges(SetModule.OfSeq(touched), AllowedEdges.debtViolations(Core.ToList(b), Core.ToList(n))));
                }
            }
        }
        finally { try { Directory.Delete(scratch, true); } catch (IOException) { } }
        var (bl, cl) = (Core.ToList(before), Core.ToList(now));
        var fresh = AllowedEdges.newSince(bl, cl).ToList();
        var debt = AllowedEdges.debt(bl, cl).Select(p => (p.Item1, p.Item2)).ToList();

        await output.WriteAsync(json ? ToJson(handover, fresh, debt, source, hash, notes, legacy) + "\n" : ToText(handover, fresh, debt, notes, legacy));
        return fresh.Count == 0 && legacy.Count == 0 ? 0 : 1;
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

    private static string HashOf(string source) =>
        DesigncHandoverReader.Hash16(File.ReadAllText(Directory.Exists(source) ? Path.Combine(source, "handover.yaml") : source));

    /// A baseline file lists the element pairs to treat as debt: `{"debt":[{"from","to"}]}` (a saved `--json` output) or a bare array of the same.
    public static IReadOnlyList<(string From, string To)> ReadBaseline(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("debt");
        string Id(JsonElement p, string name) =>
            p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } id
                ? id : throw new FormatException($"every entry needs a non-empty string \"{name}\"");
        return list.EnumerateArray().Select(p => (Id(p, "from"), Id(p, "to"))).ToList();
    }

    private static async Task<(IReadOnlyList<AllowViolation> Before, IReadOnlyList<AllowViolation> Now)> JudgeAsync(
        Handover handover, string? alias, string repoPath, GitWorkspace git, string baseBranch, bool explicitBase, IReadOnlyList<(string From, string To)>? pairs, List<string> notes, CancellationToken ct)
    {
        BaselineCheckout? checkout = null;
        try
        {
            if (pairs is null)
            {
                // CI clones often have only origin/<base>, no local branch.
                var rev = await git.BaseHasRefAsync(baseBranch, ct) ? baseBranch : await git.BaseHasRefAsync($"origin/{baseBranch}", ct) ? $"origin/{baseBranch}" : null;
                if (rev is not null) checkout = await git.BaselineCheckoutAsync(Snapshot, ct, rev);
                else if (explicitBase) throw new InvalidOperationException($"--base '{baseBranch}' does not resolve to a commit in {repoPath} (tried '{baseBranch}' and 'origin/{baseBranch}')");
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
                    now.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.Import, Core.ToList(await TsImportEdges.ReadStrictAsync(sandbox, repoPath, ct))));
                    // A baseline with no TS/JS files has no import debt: skip its scan rather than let the strict read fail on an empty tree.
                    if (checkout is not null && HasTsFiles(checkout.Path))
                        before.AddRange(AllowedEdges.violations(handover, kindOf, EdgeKind.Import, Core.ToList(await TsImportEdges.ReadStrictAsync(sandbox, checkout.Path, ct))));
                }
            }
            if (pairs is not null)
                before.AddRange(pairs.Select(p => new AllowViolation(EdgeKind.ProjectReference, new CodeEdge("", ""), ElementId.NewElementId(p.From), ElementId.NewElementId(p.To), kindOf)));
            return (before, now);
        }
        finally { if (checkout is not null) await checkout.DisposeAsync(); }
    }

    /// Every file under root, never entering the given folders (so an unreadable folder inside them is never touched).
    private static IEnumerable<string> Files(string root, IReadOnlyList<string> skipped)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if (!skipped.Contains(Path.GetFileName(sub))) pending.Push(sub);
            foreach (var file in Directory.EnumerateFiles(dir)) yield return file;
        }
    }

    private static bool HasTsFiles(string root) =>
        Files(root, TsImportEdges.ExcludedDirs).Any(f => TsExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));

    private static List<CodeEdge> ProjectEdges(string root) =>
        Files(root, TsImportEdges.SkippedDirs)
            .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .SelectMany(rel =>
            {
                try { return CsprojEdges.Read(rel, File.ReadAllText(Path.Combine(root, rel))); }
                catch (System.Xml.XmlException e) { throw new InvalidOperationException($"cannot read project {Path.Combine(root, rel)}: {e.Message}"); }
            })
            .ToList();

    private static string KindName(EdgeKind k) => k.IsProjectReference ? "project" : k.IsAssemblyUse ? "assembly" : "import";

    private static string ToText(Handover h, List<AllowViolation> fresh, List<(ElementId, ElementId)> debt, List<string> notes, List<AllowViolation> legacy)
    {
        var sb = new StringBuilder();
        foreach (var v in fresh) sb.Append(AllowedEdges.explain(h, v)).Append("\n\n");
        foreach (var v in legacy) sb.Append(TouchedClean.explain(v.Edge.Source, AllowedEdges.explain(h, v))).Append("\n\n");
        foreach (var (from, to) in debt) sb.Append(CultureInfo.InvariantCulture, $"debt: {from.Value} -> {to.Value} (already crossed on the baseline)\n");
        foreach (var n in notes) sb.Append(CultureInfo.InvariantCulture, $"note: {n}\n");
        var legacyNote = legacy.Count == 0 ? "" : $", {legacy.Count} existing in touched files";
        sb.Append(fresh.Count == 0 && legacy.Count == 0 ? $"arch check: ok ({debt.Count} debt)\n" : $"arch check: {fresh.Count} new violation{(fresh.Count == 1 ? "" : "s")}{legacyNote}, {debt.Count} debt\n");
        return sb.ToString();
    }

    private static string ToJson(Handover h, List<AllowViolation> fresh, List<(ElementId, ElementId)> debt, string source, string hash, List<string> notes, List<AllowViolation> legacy) =>
        JsonSerializer.Serialize(new
        {
            ok = fresh.Count == 0 && legacy.Count == 0,
            touchedDebt = legacy.Select(v => new
            {
                from = v.FromElement.Value, to = v.ToElement.Value, kind = KindName(v.Kind), source = v.Edge.Source, target = v.Edge.Target,
                text = TouchedClean.explain(v.Edge.Source, AllowedEdges.explain(h, v)),
            }),
            @new = fresh.Select(v => new
            {
                from = v.FromElement.Value, to = v.ToElement.Value, kind = KindName(v.Kind), source = v.Edge.Source, target = v.Edge.Target,
                text = AllowedEdges.explain(h, v),
            }),
            debt = debt.Select(p => new { from = p.Item1.Value, to = p.Item2.Value }),
            handover = new { path = Path.GetFullPath(source), hash },
            notes,
        }, JsonOptions);
}
