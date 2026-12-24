using System.Text.RegularExpressions;
using Factory.Core;

namespace Factory.S2;

/// The files that make up one page: the page file and the local files it imports (its child components), followed through
/// relative imports only. How a page is split into files is not decided here; this reads what is on disk. UI mutants are applied
/// to whichever of these files holds the element they change.
public static class UiPageFiles
{
    private static readonly Regex Import = new(@"(?:from|import)\s*\(?\s*['""](\.{1,2}/[^'""]+)['""]", RegexOptions.Compiled);
    private static readonly string[] Extensions = [".tsx", ".ts", ".jsx", ".js"];
    private const int Cap = 40;

    /// Paths relative to `root` (forward slashes): the page first, then each local file it imports, depth first, once each.
    public static List<string> Of(string root, string pageFile)
    {
        var seen = new List<string>();
        void Visit(string rel)
        {
            if (seen.Count >= Cap || seen.Contains(rel)) return;
            seen.Add(rel);
            var full = Path.Combine(root, rel);
            if (!File.Exists(full)) return;
            var dir = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
            foreach (Match m in Import.Matches(File.ReadAllText(full)))
                if (Resolve(root, dir, m.Groups[1].Value) is { } child) Visit(child);
        }
        Visit(pageFile.Replace('\\', '/'));
        return seen;
    }

    private static string? Resolve(string root, string dir, string spec)
    {
        var combined = Path.GetFullPath(Path.Combine(root, dir, spec));
        var rootFull = Path.GetFullPath(root);
        if (!combined.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        var rel = Path.GetRelativePath(rootFull, combined).Replace('\\', '/');
        foreach (var candidate in Extensions.Select(e => rel + e).Concat(Extensions.Select(e => rel + "/index" + e)).Prepend(rel))
            if (Extensions.Contains(Path.GetExtension(candidate)) && File.Exists(Path.Combine(rootFull, candidate))) return candidate;
        return null;
    }

    /// Applies the mutant to the first file whose text holds its placement. The file and the mutated text, or why it was skipped
    /// (naming how many files were looked in when none had the placement).
    public static (string? File, string? Text, string? Skipped) Apply(IReadOnlyList<(string File, string Text)> files, UiMutant m)
    {
        string? last = null;
        foreach (var (file, text) in files)
        {
            var r = UiMutants.apply(text, m);
            if (!r.IsError) return (file, r.ResultValue, null);
            last = r.ErrorValue;
            if (!last.Contains("placement not found")) return (null, null, last);
        }
        return (null, null, files.Count > 1
            ? $"skipped: placement not found in the page or in the {files.Count - 1} local file(s) it imports"
            : last ?? "skipped: placement not found in the page");
    }
}
