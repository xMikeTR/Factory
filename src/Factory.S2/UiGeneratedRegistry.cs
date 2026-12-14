using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// An app that has its own `ui-contract/registry.{ts,tsx,js,jsx}` keeps it. An app without one gets `ui-contract/registry.generated.tsx`,
/// written by the Factory into a scratch copy only (docs/ui-contract-verify.md, "Generated registry and setup").
public static class UiGeneratedRegistry
{
    public const string FileName = "registry.generated.tsx";
    public const string GeneratedModule = "../registry.generated";
    public const string AppModule = "../registry";

    private static readonly string[] AppFiles = ["registry.ts", "registry.tsx", "registry.js", "registry.jsx"];

    public static bool AppHasRegistry(string root) =>
        AppFiles.Any(f => File.Exists(Path.Combine(root, "ui-contract", f)));

    /// What the generated tests import: the app's registry when it has one, else the generated one (and `Prepare` writes it).
    public static string ModuleFor(string root) => AppHasRegistry(root) ? AppModule : GeneratedModule;

    /// Writes the generated registry for these screens' specs, manifests and templates; null when written, else the plain problem text.
    public static string? Write(string root, IEnumerable<string> specs, IEnumerable<string> manifests, IEnumerable<string> templates)
    {
        var result = UiRegistryGen.forSpecs(ListModule.OfSeq(specs), ListModule.OfSeq(manifests), ListModule.OfSeq(templates));
        if (result.IsError)
            return "could not generate ui-contract/" + FileName + " (the app has no ui-contract/registry.*):\n" + string.Join("\n", result.ErrorValue.Select(e => "  - " + e));
        Directory.CreateDirectory(Path.Combine(root, "ui-contract"));
        File.WriteAllText(Path.Combine(root, "ui-contract", FileName), result.ResultValue);
        return null;
    }

    /// The same, reading the manifests and templates from a registry's `ui/pack/`.
    public static string? WriteFromRegistry(string root, string registry, IEnumerable<string> specs)
    {
        static IEnumerable<string> Texts(string dir) =>
            Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText) : [];
        return Write(root, specs, Texts(Path.Combine(registry, "ui", "pack", "components")), Texts(Path.Combine(registry, "ui", "pack", "templates")));
    }
}
