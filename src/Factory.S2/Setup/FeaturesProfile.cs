using System.Text.Json.Nodes;

namespace Factory.S2.Setup;

/// A saved run profile for `factory-s2 features --profile <name>`: `profiles.<name>` in the config file. Paths are absolute. No secret lives here:
/// the auth file is a path (designc's auth-save keeps the sign-in), and the bearer is fetched at run time, in memory only.
public sealed record FeaturesProfile(string? Registry, string? Repo, string? Designc, IReadOnlyList<string> Start, string? BaseUrl, string? ApiBaseUrl,
    string? Auth, string? ApiScope, IReadOnlyList<(string Name, string Value)> Params)
{
    public static FeaturesProfile FromJson(JsonObject o)
    {
        string? Str(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        var start = o["start"] is JsonArray a ? a.Select(x => x?.GetValue<string>()).OfType<string>().ToList() : [];
        var parms = o["params"] is JsonObject p ? p.Select(e => (e.Key, e.Value?.GetValue<string>() ?? "")).ToList() : [];
        return new(Str("registry"), Str("repo"), Str("designc"), start, Str("baseUrl"), Str("apiBaseUrl"), Str("auth"), Str("apiScope"), parms);
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        void Put(string k, string? v) { if (v is not null) o[k] = v; }
        Put("registry", Registry); Put("repo", Repo); Put("designc", Designc);
        o["start"] = new JsonArray(Start.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        Put("baseUrl", BaseUrl); Put("apiBaseUrl", ApiBaseUrl); Put("auth", Auth); Put("apiScope", ApiScope);
        if (Params.Count > 0) o["params"] = new JsonObject(Params.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name, p.Value)));
        return o;
    }

    public static FeaturesProfile Load(string configPath, string name) =>
        FactoryConfigFile.Load(configPath).Profiles[name] is JsonObject o ? FromJson(o)
            : throw new ArgumentException($"no profile '{name}' in {configPath}; create it with: factory-s2 setup profile {name}");

    public bool HasAuthAndScope => Auth is not null && ApiScope is not null;

    public IEnumerable<string> Lines()
    {
        if (Registry is not null) yield return $"registry: {Registry}";
        if (Repo is not null) yield return $"repo: {Repo}";
        if (Designc is not null) yield return $"designc: {Designc}";
        foreach (var s in Start) yield return $"start: {s}";
        if (BaseUrl is not null) yield return $"base-url: {BaseUrl}";
        if (ApiBaseUrl is not null) yield return $"api-base-url: {ApiBaseUrl}";
        if (Auth is not null) yield return $"auth: {Auth}";
        if (ApiScope is not null) yield return $"api-scope: {ApiScope}";
        foreach (var (n, v) in Params) yield return $"param: {n}={v}";
    }
}
