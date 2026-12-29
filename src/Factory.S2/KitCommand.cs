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
        // `--update` is a bare switch. ParseOptions would read `--update true` as the bare form and keep only the last occurrence,
        // so every occurrence is checked in the raw arguments: a value (`--update x`, `--update=x`) is not consent to overwrite local edits.
        for (var i = 0; i < rest.Length; i++)
            if (rest[i].StartsWith("--update=", StringComparison.Ordinal) || rest[i] == "--update" && i + 1 < rest.Length && !rest[i + 1].StartsWith("--", StringComparison.Ordinal))
                return Usage("--update takes no value", stderr);
        var opts = CliOptions.ParseOptions(rest);
        var json = opts.ContainsKey("json");
        if (sub is not ("add" or "status")) return Usage("kit needs a subcommand: add or status", stderr);
        if (!opts.TryGetValue("app", out var app) || app == "true") return Usage($"kit {sub} needs --app <dir>", stderr);
        if (!Directory.Exists(app)) return Usage($"--app {app}: no such folder", stderr);
        if (!Directory.Exists(Path.Combine(kitRoot, PreviewDir)) || !int.TryParse(ReadText(Path.Combine(kitRoot, "VERSION")), out var factoryVersion))
            return Usage($"the shipped kit was not found at {kitRoot}", stderr);

        SortedDictionary<string, string> shipped;
        try { shipped = Shipped(kitRoot); }
        catch (InvalidDataException e) { return Usage($"the shipped kit is not intact: {e.Message}", stderr); }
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

    /// Relative path (under the preview folder) to the shipped file's full path, in a stable order. The kit's own file list is
    /// `MANIFEST.sha256`: a file in the folder that it does not list (an editor backup, a stale build leftover) is not part of the kit, and a
    /// listed file that is missing or has another hash makes the kit unusable (InvalidDataException).
    public static SortedDictionary<string, string> Shipped(string kitRoot)
    {
        var manifest = Path.Combine(kitRoot, "MANIFEST.sha256");
        if (!File.Exists(manifest)) throw new InvalidDataException("MANIFEST.sha256 is missing");
        var prefix = PreviewDir + "/";
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(manifest).Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var parts = line.Split("  ", 2);
            var rel = parts.Length == 2 ? parts[1].Replace('\\', '/') : "";
            if (parts.Length != 2 || !rel.StartsWith(prefix, StringComparison.Ordinal) || rel.Split('/').Any(p => p is "" or "." or ".."))
                throw new InvalidDataException($"MANIFEST.sha256 has an entry that is not under {PreviewDir}");
            var path = Path.Combine(kitRoot, rel);
            if (!File.Exists(path)) throw new InvalidDataException($"{rel} is listed in MANIFEST.sha256 but missing");
            if (!string.Equals(Sha256(path), parts[0].Trim(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{rel} does not match MANIFEST.sha256");
            result[rel[prefix.Length..]] = path;
        }
        if (result.Count == 0) throw new InvalidDataException("MANIFEST.sha256 lists no files");
        return result;
    }

    public static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    /// The hash that "same file" means for an app's copy: line endings are ignored, so `core.autocrlf=true` in the app's checkout does not make an
    /// unchanged kit look edited. (The shipped files are LF, and their manifest hash stays byte exact.)
    public static string ContentHash(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var lf = new List<byte>(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
            if (!(bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')) lf.Add(bytes[i]);
        return Convert.ToHexString(SHA256.HashData(lf.ToArray())).ToLowerInvariant();
    }

    private static (string State, int? AppVersion, List<string> Edited) Inspect(string app, int factoryVersion, SortedDictionary<string, string> shipped)
    {
        var target = Path.Combine(app, PreviewDir);
        var versionText = ReadText(Path.Combine(target, VersionFile));
        int? appVersion = int.TryParse(versionText, out var v) ? v : null;
        var present = shipped.Keys.Where(k => File.Exists(Path.Combine(target, k))).ToList();
        var edited = present.Where(k => ContentHash(Path.Combine(target, k)) != ContentHash(shipped[k])).ToList();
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
        // Before anything is written: a folder where a kit file (or KIT_VERSION) goes, or a file where a folder goes, would fail halfway through.
        var conflicts = PathConflicts(app, shipped.Keys.Append(VersionFile));
        if (conflicts.Count > 0)
        {
            stdout.WriteLine(json ? new JsonObject { ["ok"] = false, ["state"] = "conflict", ["conflicts"] = new JsonArray(conflicts.Select(c => (JsonNode?)c).ToArray()) }.ToJsonString()
                : "refused: these paths are the wrong kind (a folder where a file goes, or the reverse); nothing was written:\n" + string.Join("\n", conflicts.Select(c => "  " + c)));
            return 1;
        }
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
            if (File.Exists(dest) && ContentHash(dest) == ContentHash(source)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            ReplaceFile(dest, File.ReadAllBytes(source));
            written++;
        }
        Directory.CreateDirectory(target);
        ReplaceFile(Path.Combine(target, VersionFile), System.Text.Encoding.UTF8.GetBytes(factoryVersion + "\n"));
        stdout.WriteLine(json ? Shape(true, "current", factoryVersion, factoryVersion, []).ToJsonString()
            : $"preview kit v{factoryVersion}: {written} file(s) written under {PreviewDir}");
        return 0;
    }

    /// Kit paths whose existing entry is the wrong kind: a directory where a file goes, or a file where one of its folders goes.
    private static List<string> PathConflicts(string app, IEnumerable<string> relatives)
    {
        var found = new List<string>();
        foreach (var rel in relatives)
        {
            var parts = (PreviewDir + "/" + rel).Split('/'); // ui-contract and ui-contract/preview too: a file there fails CreateDirectory
            var path = app;
            for (var i = 0; i < parts.Length; i++)
            {
                path = Path.Combine(path, parts[i]);
                var last = i == parts.Length - 1;
                if (last ? Directory.Exists(path) : File.Exists(path)) { found.Add(string.Join('/', parts[..(i + 1)])); break; }
            }
        }
        return [.. found.Distinct()];
    }

    /// Writes a new file beside the destination and swaps it in, so the destination's directory entry is replaced: opening an existing file
    /// would truncate whatever a hard link shares it with, outside the preview folder.
    private static void ReplaceFile(string dest, byte[] content)
    {
        var temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, dest, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string? ReadText(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

    private static int Usage(string message, TextWriter stderr) { stderr.WriteLine(message); return 2; }
}
