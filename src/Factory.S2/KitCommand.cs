using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Factory.S2;

/// `factory-s2 kit add|status --app <dir> [--update] [--json]`: the UI preview kit ships with Factory (`kit/`), an app gets a copy
/// under `<app>/ui-contract/preview/` and `KIT_VERSION` beside it. Nothing outside that folder is read or written.
/// Status rule: the app's files are compared with the shipped ones.
///   missing = none of the kit's files and no KIT_VERSION in the app.
///   current = every shipped file is there and identical, and KIT_VERSION equals the shipped version.
///   edited  = KIT_VERSION equals the shipped version and a file differs (listed in `edited`).
///   behind  = anything else: KIT_VERSION older, newer or unreadable, or a shipped file absent. `edited` still lists existing files that differ.
/// Exit codes: 0 ok, 1 add refused (a file differs and no --update), 2 usage error.
public static class KitCommand
{
    public const string PreviewDir = "ui-contract/preview";
    public const string VersionFile = "KIT_VERSION";

    /// Where the kit is shipped: next to the host (copied by the csproj).
    public static string ShippedRoot => Path.Combine(AppContext.BaseDirectory, "kit");

    public static int Run(string[] args, string kitRoot, TextWriter stdout, TextWriter stderr)
    {
        var sub = args.FirstOrDefault();
        var rest = args.Skip(1).ToArray();
        var opts = CliOptions.ParseOptions(rest);
        var json = opts.ContainsKey("json");
        if (sub is not ("add" or "status")) return Usage("kit needs a subcommand: add or status", stderr);
        if (!opts.TryGetValue("app", out var app) || app == "true") return Usage($"kit {sub} needs --app <dir>", stderr);
        if (!Directory.Exists(app)) return Usage($"--app {app}: no such folder", stderr);
        if (!Directory.Exists(Path.Combine(kitRoot, PreviewDir)) || !int.TryParse(ReadText(Path.Combine(kitRoot, "VERSION")), out var factoryVersion))
            return Usage($"the shipped kit was not found at {kitRoot}", stderr);

        var shipped = Shipped(kitRoot);
        // A link anywhere under <app>/ui-contract/preview would send a read or a write outside that folder.
        if (LinkedPath(app, shipped.Keys.Append(VersionFile)) is { } linked)
        {
            stderr.WriteLine($"refusing: {linked} is a symbolic link or junction; the kit is only written under {PreviewDir} itself");
            return sub == "add" ? 1 : 2;
        }
        return sub == "status" ? Status(app, factoryVersion, shipped, json, stdout) : Add(app, factoryVersion, shipped, opts.ContainsKey("update"), json, stdout);
    }

    /// The first existing path, from `<app>/ui-contract` down to a kit file, that is a link (symlink, junction); null when none is.
    public static string? LinkedPath(string app, IEnumerable<string> relatives)
    {
        static bool IsLink(string path)
        {
            var info = new FileInfo(path);
            return info.LinkTarget is not null || (info.Exists || Directory.Exists(path)) && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        foreach (var rel in relatives)
        {
            var path = app;
            foreach (var part in (PreviewDir + "/" + rel).Split('/'))
            {
                path = Path.Combine(path, part);
                if (IsLink(path)) return Path.GetRelativePath(app, path).Replace('\\', '/');
                if (!File.Exists(path) && !Directory.Exists(path)) break;
            }
        }
        return null;
    }

    /// Relative path (under the preview folder) to the shipped file's full path, in a stable order.
    public static SortedDictionary<string, string> Shipped(string kitRoot)
    {
        var dir = Path.Combine(kitRoot, PreviewDir);
        return new(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), f => f), StringComparer.Ordinal);
    }

    public static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static (string State, int? AppVersion, List<string> Edited) Inspect(string app, int factoryVersion, SortedDictionary<string, string> shipped)
    {
        var target = Path.Combine(app, PreviewDir);
        var versionText = ReadText(Path.Combine(target, VersionFile));
        int? appVersion = int.TryParse(versionText, out var v) ? v : null;
        var present = shipped.Keys.Where(k => File.Exists(Path.Combine(target, k))).ToList();
        var edited = present.Where(k => Sha256(Path.Combine(target, k)) != Sha256(shipped[k])).ToList();
        var absent = present.Count < shipped.Count;
        var state = present.Count == 0 && versionText is null ? "missing"
            : appVersion == factoryVersion && edited.Count == 0 && !absent ? "current"
            : appVersion == factoryVersion && edited.Count > 0 ? "edited"
            : "behind";
        return (state, appVersion, edited);
    }

    private static JsonObject Shape(bool? ok, string state, int factoryVersion, int? appVersion, List<string> edited)
    {
        var o = new JsonObject();
        if (ok is { } k) o["ok"] = k;
        o["state"] = state; o["factory_version"] = factoryVersion; o["app_version"] = appVersion;
        o["edited"] = new JsonArray(edited.Select(e => (JsonNode?)e).ToArray());
        return o;
    }

    private static int Status(string app, int factoryVersion, SortedDictionary<string, string> shipped, bool json, TextWriter stdout)
    {
        var (state, appVersion, edited) = Inspect(app, factoryVersion, shipped);
        stdout.WriteLine(json ? Shape(null, state, factoryVersion, appVersion, edited).ToJsonString()
            : $"preview kit: {state} (factory v{factoryVersion}, app {(appVersion is { } a ? "v" + a : "none")})" + string.Concat(edited.Select(e => $"\n  differs: {e}")));
        return 0;
    }

    private static int Add(string app, int factoryVersion, SortedDictionary<string, string> shipped, bool update, bool json, TextWriter stdout)
    {
        var target = Path.Combine(app, PreviewDir);
        var (state, appVersion, differing) = Inspect(app, factoryVersion, shipped);
        if (differing.Count > 0 && !update)
        {
            stdout.WriteLine(json ? Shape(false, state, factoryVersion, appVersion, differing).ToJsonString()
                : "refused: these files differ from the kit (use --update to overwrite):\n" + string.Join("\n", differing.Select(d => "  " + d)));
            return 1;
        }
        var written = 0;
        foreach (var (rel, source) in shipped)
        {
            var dest = Path.Combine(target, rel);
            if (File.Exists(dest) && Sha256(dest) == Sha256(source)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source, dest, overwrite: true);
            written++;
        }
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, VersionFile), factoryVersion + "\n");
        stdout.WriteLine(json ? Shape(true, "current", factoryVersion, factoryVersion, []).ToJsonString()
            : $"preview kit v{factoryVersion}: {written} file(s) written under {PreviewDir}");
        return 0;
    }

    private static string? ReadText(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

    private static int Usage(string message, TextWriter stderr) { stderr.WriteLine(message); return 2; }
}
