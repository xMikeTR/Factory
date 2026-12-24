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
    private static readonly string[] CodeExtensions = [".tsx", ".ts", ".jsx", ".js"];
    private static readonly Regex NotJudged = new(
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
        }
        return result;
    }

    private static bool IsPopupFile(UiScreen popup, string path, string code) =>
        Path.GetFileNameWithoutExtension(path) == popup.Component || Ids(popup).Any(id => Regex.IsMatch(code, @"data-ui-id\s*=\s*[""']" + Regex.Escape(id) + @"[""']"));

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
