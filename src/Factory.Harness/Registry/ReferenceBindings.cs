using Factory.Core;

namespace Factory.Harness.Registry;

/// Read-only references (a legacy app being replaced): the handover names each by key and kind, the person running the
/// build binds a key to a folder with `--reference key=path`. Nothing here opens the folder; it only decides whether the
/// bindings are usable, so a run fails up front instead of an agent finding a missing reference mid-task.
public static class ReferenceBindings
{
    /// One refusal: a stable `Code` (REFERENCE_FLAG_INVALID, REFERENCE_UNBOUND, REFERENCE_UNKNOWN_KEY, REFERENCE_PATH_MISSING,
    /// REFERENCE_INSIDE_REPO), the handover key it is about (null for a malformed flag) and the sentence a run prints.
    public sealed record Problem(string Code, string? Key, string Message);
    public sealed record Parsed(IReadOnlyDictionary<string, string> Bindings, IReadOnlyList<Problem> Problems)
    {
        public IReadOnlyList<string> Errors => Problems.Select(p => p.Message).ToList();
    }
    public sealed record Checked(IReadOnlyDictionary<string, string> Paths, IReadOnlyList<Problem> Problems)
    {
        public IReadOnlyList<string> Errors => Problems.Select(p => p.Message).ToList();
    }

    /// `key=path` per flag. The key ends at the first `=`, so a path may hold more.
    public static Parsed Parse(IEnumerable<string> specs)
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new List<Problem>();
        foreach (var spec in specs)
        {
            var eq = spec.IndexOf('=');
            if (eq <= 0 || eq == spec.Length - 1) { errors.Add(new("REFERENCE_FLAG_INVALID", null, $"--reference '{spec}' must be key=path")); continue; }
            var key = spec[..eq];
            if (!bindings.TryAdd(key, spec[(eq + 1)..])) errors.Add(new("REFERENCE_FLAG_INVALID", key, $"--reference '{key}' is given twice"));
        }
        return new Parsed(bindings, errors);
    }

    public sealed record Merged(IReadOnlyDictionary<string, string> Bindings, IReadOnlyDictionary<string, string> Sources);

    public const string FlagSource = "--reference flag";
    public const string RegistrySource = "designc.json";

    /// The flags, plus, for each handover key with no flag, `references.<key>.path` from `<registry>/designc.json` (a relative
    /// path is relative to the registry folder). An explicit flag always wins. A missing or unreadable file, or a missing key,
    /// binds nothing, so Check reports the key as unbound.
    public static Merged Merge(IEnumerable<Reference> declared, IReadOnlyDictionary<string, string> flags, string? registryPath)
    {
        var bindings = new Dictionary<string, string>(flags, StringComparer.Ordinal);
        var sources = flags.Keys.ToDictionary(k => k, _ => FlagSource, StringComparer.Ordinal);
        var missing = declared.Select(r => r.Key).Where(k => !flags.ContainsKey(k)).Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count == 0 || string.IsNullOrWhiteSpace(registryPath)) return new Merged(bindings, sources);
        var fromFile = RegistryReferences(registryPath);
        foreach (var key in missing)
        {
            if (!fromFile.TryGetValue(key, out var path)) continue;
            bindings[key] = Path.GetFullPath(path, Path.GetFullPath(registryPath));
            sources[key] = RegistrySource;
        }
        return new Merged(bindings, sources);
    }

    /// The references of `<registry>/designc.json`, keyed ignoring case; empty when the file is absent, unreadable or shaped otherwise.
    /// designc writes `"references": {"<key>": {"kind": "legacy", "path": "../folder", "label": "..."}}`. Also read, for hand-edited
    /// files: a plain string path as the value, `folder` or `dir` for `path`, and an array of `{key|name, path}` rows.
    private static Dictionary<string, string> RegistryReferences(string registryPath)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var file = Path.Combine(registryPath, "designc.json");
            if (!File.Exists(file)) return found;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file),
                new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("references", out var refs)) return found;
            if (refs.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var r in refs.EnumerateObject()) Add(found, r.Name, r.Value);
            else if (refs.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var r in refs.EnumerateArray())
                    if (r.ValueKind == System.Text.Json.JsonValueKind.Object && Text(r, "key", "name") is { } k) Add(found, k, r);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { }
        return found;
    }

    private static void Add(Dictionary<string, string> found, string key, System.Text.Json.JsonElement value)
    {
        var path = value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString()?.Trim()
            : value.ValueKind == System.Text.Json.JsonValueKind.Object ? Text(value, "path", "folder", "dir") : null;
        if (!string.IsNullOrWhiteSpace(path)) found.TryAdd(key, path);
    }

    private static string? Text(System.Text.Json.JsonElement obj, params string[] names)
    {
        foreach (var n in names)
            foreach (var p in obj.EnumerateObject())
                if (string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(p.Value.GetString())) return p.Value.GetString()!.Trim();
        return null;
    }

    /// The handover's keys against the bindings: every key bound, every binding a key, and each path an existing folder
    /// outside the repo (a reference inside the worktree would be writable through the ordinary tools).
    public static Checked Check(IEnumerable<Reference> declared, IReadOnlyDictionary<string, string> bindings, string? repoPath)
    {
        var errors = new List<Problem>();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var keys = declared.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var repo = repoPath is null ? null : Real(repoPath); // no repo given (a draft check): the inside-the-repo rule has nothing to compare with
        foreach (var key in keys.Where(k => !bindings.ContainsKey(k)).Order())
            errors.Add(new("REFERENCE_UNBOUND", key, $"the handover has a read-only reference '{key}' but no path was given; pass --reference {key}=<folder>, or set references.{key}.path in designc.json (designc: Settings → references)"));
        foreach (var (key, path) in bindings.OrderBy(b => b.Key, StringComparer.Ordinal))
        {
            if (!keys.Contains(key)) { errors.Add(new("REFERENCE_UNKNOWN_KEY", key, $"--reference {key}: '{key}' is not in the handover's references")); continue; }
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full)) { errors.Add(new("REFERENCE_PATH_MISSING", key, $"--reference {key}: {path} is not an existing folder")); continue; }
            var real = Real(full);
            if (repo is not null && (real == repo || real.StartsWith(repo + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            { errors.Add(new("REFERENCE_INSIDE_REPO", key, $"--reference {key}: {path} is inside the repo; a reference must live outside the worktree")); continue; }
            paths[key] = full;
        }
        return new Checked(paths, errors);
    }

    /// Where the path ends up with every link on the way followed, a symlinked parent folder included.
    private static string Real(string path) =>
        Factory.Harness.ScopedWorkspace.RealPath(Path.GetFullPath(path)).TrimEnd(Path.DirectorySeparatorChar);
}
