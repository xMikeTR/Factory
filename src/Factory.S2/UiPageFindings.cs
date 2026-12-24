using System.Text.RegularExpressions;
using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// One finding of the static page check. `File` (repo-relative) and `Line` are set for the rules that judge one file's text; the rules that
/// need the whole page text (ids, placements) have no file.
public sealed record PageFinding(string Rule, string Detail, string? File, int? Line)
{
    public string Where => File is null ? "" : Line is { } l ? $"{File}:{l}: " : $"{File}: ";
    public override string ToString() => $"{Rule}: {Where}{Detail}";
}

/// The static check of one file's own text: the style, import, raw-element and uncatalogued rules (`PageRule.perFile`).
public static class UiPageFindings
{
    /// The per-file findings of `code`, each tagged with `file` and the first line it shows on.
    public static List<PageFinding> OfFile(string file, string code, IEnumerable<string> manifests)
    {
        var found = UiCodeCheck.checkPage("{}", FSharpList<string>.Empty, true, ListModule.OfSeq(manifests.Distinct()), code)
            .Where(p => PageRuleModule.isPerFile(p.Rule)).ToList();
        return found.Select(p => new PageFinding(p.Rule, p.Detail, file, LineOf(p, code))).ToList();
    }

    private static int? LineOf(UiCodeProblem p, string code)
    {
        var pattern =
            p.Rule == PageRuleModule.name(PageRule.InlineStyle) ? @"style=\{\{"
            : p.Rule == PageRuleModule.name(PageRule.RawValue) ? "[\"'`](\\d+(?:\\.\\d+)?px|#[0-9a-fA-F]{3,8}|rgba?\\([^)]*\\))[\"'`]"
            : p.Rule == PageRuleModule.name(PageRule.RawElement) ? @"<(button|table|input|select|h[1-6])\b"
            : Regex.Match(p.Detail, @"<([A-Z][A-Za-z0-9]*)") is { Success: true } t ? @"<" + t.Groups[1].Value + @"\b" : null;
        if (pattern is null || Regex.Match(code, pattern) is not { Success: true } m) return null;
        return code.Take(m.Index).Count(c => c == '\n') + 1;
    }
}
