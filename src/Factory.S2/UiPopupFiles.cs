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
            if (MissingRole(popup, path, code) is { } missing) result.Add(((UiScreen?)null, missing));
        }
        return result;
    }

    /// The popup's outermost element needs a role from its mode (`UiBrief.modalRoles` / `anchoredRoles`), or the page walk finds no popup.
    /// Judged on the file's text, so it stays silent whenever the role could come from somewhere else: a `role={...}` expression, a
    /// pack component the file uses that is the modal provider, the template's layout, or any used component whose manifest mentions a role.
    /// A popup without `host.mode` (an old handover) is not judged.
    public static PageFinding? MissingRole(UiScreen popup, string path, string code)
    {
        var mode = UiPageBrief.hostMode(popup);
        if (mode is null) return null;
        var roles = mode.Value == "modal" ? new[] { "dialog", "alertdialog" } : new[] { "menu", "listbox", "dialog", "alertdialog" };
        if (Regex.IsMatch(code, @"role\s*=\s*\{")) return null;
        if (Regex.IsMatch(code, @"role\s*=\s*[""'](" + string.Join("|", roles) + @")[""']")) return null;
        if (UsesProvider(popup, code)) return null;
        var need = mode.Value == "modal" ? "role=\"dialog\" with aria-modal=\"true\"" : "role=\"menu\", \"listbox\" or \"dialog\"";
        return new PageFinding("popup-role",
            $"popup '{popup.Screen}' ({mode.Value}) has no {need} on its outermost element, so the page walk cannot find it; add the role to the wrapper (the approved outline shows the contents only), or use the pack component that provides it", path, null);
    }

    private static bool UsesProvider(UiScreen popup, string code)
    {
        foreach (var m in popup.ModalComponents.Concat(popup.Components))
        {
            try
            {
                using var d = JsonDocument.Parse(m.Text);
                var provides = popup.ModalComponents.Contains(m) || Regex.IsMatch(m.Text, @"""(role|provides)""", RegexOptions.IgnoreCase);
                if (provides && d.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    && Regex.IsMatch(code, @"<" + Regex.Escape(n.GetString()!) + @"\b")) return true;
            }
            catch (JsonException) { }
        }
        if (UiBrief.layoutOf(popup.Template.Text) is { } l)
        {
            var (import, export) = (l.Value.Item1, l.Value.Item2);
            if (export != "default" ? Regex.IsMatch(code, @"<" + Regex.Escape(export) + @"\b") : code.Contains(import)) return true;
        }
        return false;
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
