using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core;

namespace Factory.S2;

/// The popup files a task wrote, judged on their own by the file rules of the page check (style, import, raw element, uncatalogued).
/// A popup has no file in the handover, so a file is recognised by what it is: it carries a literal `data-ui-id` of a popup spec, or it
/// is named like the popup's component. Tests, mocks, kits and the seeded contract copies are not judged, and neither is a file the
/// task may not write. A file a page of this task already judged is left to that check, so one file never gets two verdicts.
public static class UiPopupFiles
{
    internal static readonly string[] CodeExtensions = [".tsx", ".ts", ".jsx", ".js"];
    internal static readonly Regex NotJudged = new(
        @"(^|/)(__tests__|__mocks__|tests?|mocks?|fixtures|kits?|stories|ui-contract|node_modules)/|\.(test|spec|stories)\.[a-z]+$", RegexOptions.IgnoreCase);

    public static List<(UiScreen? Screen, PageFinding Finding)> Findings(Handover handover, PlannedTask task, IEnumerable<string> written, string root, ISet<string> judged)
    {
        var result = new List<(UiScreen?, PageFinding)>();
        var popups = UiOverlay.names(handover.Ui).Select(n => handover.Ui.FirstOrDefault(s => s.Screen == n)).Where(s => s is not null).Select(s => s!).ToList();
        if (popups.Count == 0) return result;
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        foreach (var path in written.Select(p => p.Replace('\\', '/')).Distinct())
        {
            if (judged.Contains(path) || NotJudged.IsMatch(path) || !CodeExtensions.Contains(Path.GetExtension(path))) continue;
            if (!task.Writes.Any(w => Factory.Core.Core.Matches(w, path)) || task.TestWrites.Any(w => Core.Core.Matches(w, path))) continue;
            var full = Path.GetFullPath(Path.Combine(root, path));
            if (!full.StartsWith(rootFull, StringComparison.Ordinal) || !File.Exists(full)) continue;
            var code = File.ReadAllText(full);
            if (popups.FirstOrDefault(p => IsPopupFile(p, path, code)) is not { } popup) continue;
            var hosts = handover.Ui.Where(s => s.Overlays.Contains(popup.Screen));
            var manifests = UiPageStatic.Manifests(popup).Concat(hosts.SelectMany(UiPageStatic.Manifests)).Distinct().ToList();
            result.AddRange(UiPageFindings.OfFile(path, code, manifests).Select(f => ((UiScreen?)null, f)));
            if (MissingRole(popup, path, code) is { } missing) result.Add(((UiScreen?)null, missing));
        }
        return result;
    }

    /// The popup's outermost element needs a role from its mode (`UiBrief.modalRoles` / `anchoredRoles`), or the page walk finds no popup.
    /// Judged only on the popup's own component file, and only when the element that component returns is clearly a plain lowercase HTML tag
    /// (a native `<dialog>` included: the walk selects `[role=dialog]`) with no spread, and the file sets no `role` anywhere. Anything else
    /// (a component or fragment as root, a ternary, a helper file, a spec without `host.mode`) stays silent: the role may come from elsewhere.
    public static PageFinding? MissingRole(UiScreen popup, string path, string code)
    {
        var mode = UiPageBrief.hostMode(popup);
        if (mode is null || PlainRootTag(popup.Component, code) is not { } tag) return null;
        if (Regex.IsMatch(code, @"\brole\s*[=:]")) return null;
        var need = mode.Value == "modal" ? "role=\"dialog\" with aria-modal=\"true\"" : "role=\"menu\", \"listbox\" or \"dialog\"";
        return new PageFinding("popup-role",
            $"popup '{popup.Screen}' ({mode.Value}) has no {need} on its outermost element (<{tag}>), so the page walk cannot find it; add the role to the wrapper (the approved outline shows the contents only)", path, null);
    }

    /// The tag of the element the component `name` returns, when it is a lowercase HTML tag without a spread; null when unsure. Only a
    /// `return <` or `=> <` outside any call's parentheses and at most one brace deep counts, so a mapped inner callback is never the root.
    private static string? PlainRootTag(string name, string code)
    {
        var decl = Regex.Match(code, @"\b(?:function|const|let|class)\s+" + Regex.Escape(name) + @"\b");
        if (!decl.Success) return null;
        int paren = 0, brace = 0;
        for (var i = decl.Index + decl.Length; i < code.Length; i++)
        {
            var c = code[i];
            if (c is '"' or '\'' or '`') { i = code.IndexOf(c, i + 1); if (i < 0) return null; continue; }
            if (c == '(') paren++; else if (c == ')') paren--; else if (c == '{') brace++; else if (c == '}') brace--;
            if (paren != 0 || brace > 1 || (c == 'r' && i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] == '_'))) continue;
            var m = Regex.Match(code.Substring(i), @"^(?:return|=>)\s*\(?\s*<([A-Za-z][\w.]*)?");
            if (!m.Success) continue;
            var tag = m.Groups[1].Value;
            if (!Regex.IsMatch(tag, "^[a-z][a-z0-9]*$")) return null;
            int j = i + m.Length, depth = 0;
            for (; j < code.Length && !(code[j] == '>' && depth == 0); j++)
            {
                if (code[j] == '{') depth++; else if (code[j] == '}') depth--;
            }
            return code.Substring(i + m.Length, Math.Max(0, j - i - m.Length)).Contains("...") ? null : tag;
        }
        return null;
    }

    public static bool IsPopupFile(UiScreen popup, string path, string code) =>
        Path.GetFileNameWithoutExtension(path) == popup.Component || Ids(popup).Any(id => Regex.IsMatch(code, @"data-ui-id\s*=\s*[""']" + Regex.Escape(id) + @"[""']"));

    /// The files on `checkout` (the base branch) that already hold this popup, found with the same recogniser the page check uses. The
    /// pages' own files are never counted: a popup built inside its page is not in a file of its own.
    /// When exactly one of them is named after the component, it is the popup and the others are its helpers, so only that one is returned.
    public static List<string> Holders(UiScreen popup, IEnumerable<string> pageFiles, string checkout)
    {
        var own = pageFiles.ToHashSet();
        var result = new List<string>();
        foreach (var f in Directory.EnumerateFiles(checkout, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(checkout, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal))
        {
            if (own.Contains(f) || f.StartsWith(".git/", StringComparison.Ordinal) || NotJudged.IsMatch(f) || !CodeExtensions.Contains(Path.GetExtension(f))) continue;
            if (IsPopupFile(popup, f, File.ReadAllText(Path.Combine(checkout, f)))) result.Add(f);
        }
        var named = result.Where(f => Path.GetFileNameWithoutExtension(f) == popup.Component).ToList();
        return named.Count == 1 ? named : result;
    }

    private static IEnumerable<string> Ids(UiScreen popup)
    {
        try
        {
            using var doc = JsonDocument.Parse(popup.Spec.Text);
            return UiPageIds.placements(doc.RootElement).Select(p => p.Item1).ToList();
        }
        catch (JsonException) { return []; }
    }
}
