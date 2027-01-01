using System.Text.Json;
using System.Xml.Linq;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Quality.FSharp;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Quality;

/// `factory-s2 self-ratchet`: Factory's own size and CRAP ratchet on its own src/. The judges are the ones a run uses
/// (`FileSize`, `Quality.crap`, the C# and F# metrics, `Cobertura`); this only measures the tree, reads the committed
/// baseline and prints what grew. Growth only: old debt is frozen, never demanded. Calls no model.
public static class SelfRatchetCommand
{
    public const string DefaultBaseline = "quality/self-ratchet-baseline.json";

    public static int Run(IReadOnlyDictionary<string, string> opts, TextWriter output, TextWriter error)
    {
        var repo = Path.GetFullPath(opts.GetValueOrDefault("repo") ?? ".");
        var baselinePath = Path.Combine(repo, opts.GetValueOrDefault("baseline") ?? DefaultBaseline);
        var update = opts.ContainsKey("update");
        var allowRaise = opts.ContainsKey("allow-raise");
        if (!Directory.Exists(Path.Combine(repo, "src"))) { error.WriteLine($"self-ratchet: no src/ folder in {repo}"); return 2; }

        if (!File.Exists(baselinePath) && !allowRaise) { error.WriteLine($"self-ratchet: no baseline at {baselinePath}; create it with --update --allow-raise"); return 2; }
        List<string> reports;
        (List<SelfSize> sizes, List<SelfFn> functions) measured;
        SelfBaseline baseline;
        try
        {
            var coverageDir = opts.GetValueOrDefault("coverage");
            reports = ReadReports(coverageDir);
            // Asked for coverage but none found: running on would skip every existing function and pass. It could not run.
            if (coverageDir is not null && reports.Count == 0) { error.WriteLine($"self-ratchet: --coverage {coverageDir}: no Cobertura report (*.xml) found"); return 2; }
            measured = Measure(repo, reports);
            baseline = File.Exists(baselinePath) ? ReadBaseline(File.ReadAllText(baselinePath)) : new SelfBaseline(FSharpList<SelfSize>.Empty, FSharpList<SelfFn>.Empty);
        }
        catch (Exception e) when (e is System.Xml.XmlException or JsonException or IOException or InvalidOperationException or NullReferenceException or KeyNotFoundException)
        {
            error.WriteLine($"self-ratchet: could not read its inputs: {e.Message}");
            return 2;
        }
        var (sizes, functions) = measured;
        // Reports read but not one function matched a report line (paths did not resolve): every existing function would be skipped.
        if (reports.Count > 0 && functions.Count > 0 && functions.All(f => f.CrapValue is null))
        {
            error.WriteLine("self-ratchet: coverage reports were read but matched no function (file paths did not resolve); not judging without coverage");
            return 2;
        }

        var violations = SelfRatchet.check(baseline, ListModule.OfSeq(sizes), ListModule.OfSeq(functions)).ToList();
        var covered = functions.Count(f => f.CrapValue is not null);
        var lost = baseline.Functions.Count(b => b.CrapValue is not null && functions.FirstOrDefault(f => f.FnKey == b.FnKey) is { CrapValue: null });
        if (reports.Count > 0 && lost > 0) error.WriteLine($"self-ratchet: warning: {lost} function(s) had coverage in the baseline and none now; they are skipped, not judged");
        output.WriteLine($"self-ratchet: {sizes.Count(s => s.LineCount > FileSizeModule.defaultLimit)} file(s) over {FileSizeModule.defaultLimit} lines, " +
            $"{functions.Count(f => (f.CrapValue?.Value ?? f.Cc * f.Cc + f.Cc) > SelfRatchet.crapLimit)} function(s) over CRAP {SelfRatchet.crapLimit}, " +
            $"{covered} of {functions.Count} tracked function(s) with coverage data ({reports.Count} report(s))");

        if (!update)
        {
            foreach (var v in violations) output.WriteLine(v.Text);
            output.WriteLine(violations.Count == 0 ? "self-ratchet: pass" : $"self-ratchet: FAIL, {violations.Count} problem(s) (fix them; do not raise the baseline)");
            return violations.Count == 0 ? 0 : 1;
        }
        if (violations.Count > 0 && !allowRaise)
        {
            foreach (var v in violations) output.WriteLine(v.Text);
            error.WriteLine("self-ratchet: --update only lowers the baseline, and the numbers above are higher. Fix them, or add --allow-raise for an agreed raise.");
            return 1;
        }
        var next = SelfRatchet.update(allowRaise ? new SelfBaseline(FSharpList<SelfSize>.Empty, baseline.Functions) : baseline, ListModule.OfSeq(sizes), ListModule.OfSeq(functions));
        Directory.CreateDirectory(Path.GetDirectoryName(baselinePath)!);
        File.WriteAllText(baselinePath, WriteBaseline(next));
        output.WriteLine($"self-ratchet: wrote {baselinePath} ({next.FrozenFiles.Length} frozen file(s), {next.Functions.Length} tracked function(s))");
        return 0;
    }

    private static List<string> ReadReports(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir, "*.xml", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => Absolute(File.ReadAllText(p)))];
    }

    /// coverlet writes a class's file name relative to one of the report's <sources> roots (`Paths.fs`, `Factory.Core/Board.fs`),
    /// and `Cobertura.Join` matches on the repo-relative tail of a full path: make each name full where a source root holds the file.
    private static string Absolute(string xml)
    {
        var doc = XDocument.Parse(xml);
        var roots = doc.Descendants("source").Select(e => e.Value).Where(Directory.Exists).ToList();
        foreach (var c in doc.Descendants("class"))
        {
            var name = (string?)c.Attribute("filename");
            if (name is null || Path.IsPathRooted(name)) continue;
            var full = roots.Select(r => Path.Combine(r, name)).FirstOrDefault(File.Exists);
            if (full is not null) c.SetAttributeValue("filename", full.Replace('\\', '/'));
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    /// Every hand-written .cs and .fs file under src/: its line count, and (joined with coverage) its functions.
    private static (List<SelfSize> Sizes, List<SelfFn> Functions) Measure(string repo, IReadOnlyList<string> reports)
    {
        var sizes = new List<SelfSize>();
        var metrics = new List<FunctionMetrics>();
        var files = Directory.EnumerateFiles(Path.Combine(repo, "src"), "*.*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(repo, p).Replace('\\', '/'))
            .Where(p => FileSizeModule.isMeasured(FSharpList<string>.Empty, p)).Order(StringComparer.Ordinal);
        foreach (var rel in files)
        {
            var text = File.ReadAllText(Path.Combine(repo, rel));
            sizes.Add(new SelfSize(rel, FileSizeModule.countLines(text)));
            if (rel.EndsWith(".cs", StringComparison.Ordinal)) metrics.AddRange(CSharpMetrics.Measure(rel, text));
            else if (rel.EndsWith(".fs", StringComparison.Ordinal)) metrics.AddRange(FSharpMetrics.measure(rel, text));
        }
        var joined = Cobertura.Join(metrics, reports);
        return (sizes, [.. SelfRatchet.functions(ListModule.OfSeq(joined))]);
    }

    private static SelfBaseline ReadBaseline(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var frozen = (root["frozenFiles"]?.AsObject() ?? []).Select(kv => new SelfSize(kv.Key, kv.Value!.GetValue<int>()));
        var fns = (root["functions"]?.AsObject() ?? []).Select(kv =>
        {
            var o = kv.Value!.AsObject();
            var sep = kv.Key.IndexOf("::", StringComparison.Ordinal);
            var file = kv.Key[..sep];
            var name = kv.Key[(sep + 2)..];
            var crap = o["crap"] is { } c ? FSharpOption<double>.Some(c.GetValue<double>()) : FSharpOption<double>.None;
            return new SelfFn(file, name.Split('#')[0], kv.Key, o["cc"]!.GetValue<int>(), crap);
        });
        return new SelfBaseline(ListModule.OfSeq(frozen), ListModule.OfSeq(fns));
    }

    private static string WriteBaseline(SelfBaseline b)
    {
        var frozen = new JsonObject();
        foreach (var s in b.FrozenFiles) frozen[s.FilePath] = s.LineCount;
        var fns = new JsonObject();
        foreach (var f in b.Functions)
            fns[f.FnKey] = new JsonObject { ["cc"] = f.Cc, ["crap"] = f.CrapValue is null ? null : JsonValue.Create(f.CrapValue.Value) };
        var root = new JsonObject
        {
            ["_about"] = "Factory's own ratchet on src/ (factory-s2 self-ratchet, scripts/self-ratchet.sh). frozenFiles: files over 1000 lines, frozen at their line count. " +
                         "functions: every function that could exceed CRAP 30, keyed file::Type.Member, with complexity and CRAP (null: no coverage data). Lower it with --update; never raise it by hand.",
            ["frozenFiles"] = frozen,
            ["functions"] = fns,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }
}
