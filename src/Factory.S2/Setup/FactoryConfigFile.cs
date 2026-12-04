using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.S2.Setup;

/// `~/.config/factory/factory.json` (FACTORY_CONFIG overrides the path): `{ "kind": "factory.config/1", "env": {...}, "profiles": {...} }`.
/// Precedence is a real environment variable, then this file, then the built-in default: the file only fills in FACTORY_* variables that are unset.
/// Secrets are never written (see SettingsCatalog.IsSecret); one found in a hand-edited file is ignored.
public sealed class FactoryConfigFile
{
    public const string Kind = "factory.config/1";

    public SortedDictionary<string, string> Env { get; } = new(StringComparer.Ordinal);
    public JsonObject Profiles { get; private set; } = new();

    public static FactoryConfigFile Load(string path)
    {
        var file = new FactoryConfigFile();
        if (!File.Exists(path)) return file;
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(path)); }
        catch (JsonException e) { throw new ArgumentException($"{path} is not valid JSON ({e.Message}); fix it or delete it and run `factory-s2 setup`"); }
        if (root is not JsonObject o || o["kind"]?.GetValue<string>() != Kind)
            throw new ArgumentException($"{path} is not a {Kind} file; fix it or delete it and run `factory-s2 setup`");
        if (o["env"] is JsonObject env)
            foreach (var (k, v) in env)
                file.Env[k] = v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s
                    : throw new ArgumentException($"{path}: env.{k} must be a string");
        if (o["profiles"] is JsonObject profiles) file.Profiles = (JsonObject)profiles.DeepClone();
        return file;
    }

    /// Mode 0600, written through a temp file so a crash never leaves half a config.
    public void Save(string path)
    {
        var bad = Env.Keys.FirstOrDefault(SettingsCatalog.IsSecret);
        if (bad is not null) throw new InvalidOperationException($"{bad} is a secret and is never written to the config file");
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var root = new JsonObject
        {
            ["kind"] = Kind,
            ["env"] = new JsonObject(Env.Select(e => KeyValuePair.Create<string, JsonNode?>(e.Key, e.Value))),
            ["profiles"] = Profiles.DeepClone(),
        };
        var tmp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var s = new FileStream(tmp, options))
        using (var w = new StreamWriter(s)) w.WriteLine(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }

    /// The environment with this file's values filled in for every name that is unset or empty (a real variable wins). Secrets in the file are ignored.
    public Dictionary<string, string> Overlay(IReadOnlyDictionary<string, string> env)
    {
        var merged = env.ToDictionary(e => e.Key, e => e.Value);
        foreach (var (k, v) in Env)
            if (!SettingsCatalog.IsSecret(k) && (!merged.TryGetValue(k, out var cur) || cur.Length == 0)) merged[k] = v;
        return merged;
    }

    /// Start-up: sets the unset FACTORY_* variables of this process, before anything reads the environment. Returns the names it set.
    public static IReadOnlyList<string> ApplyToProcess(string path)
    {
        var file = Load(path);
        var set = new List<string>();
        foreach (var (k, v) in file.Env)
            if (!SettingsCatalog.IsSecret(k) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)))
            {
                Environment.SetEnvironmentVariable(k, v);
                set.Add(k);
            }
        return set;
    }
}
