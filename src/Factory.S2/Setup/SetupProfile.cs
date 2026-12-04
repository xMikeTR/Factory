using System.Text.RegularExpressions;

namespace Factory.S2.Setup;

/// `factory-s2 setup profile <name>`: asks for what `features` needs on every run and saves it as `profiles.<name>` in the config file.
/// Existing values are the defaults, so re-running changes one thing at a time. The auth file is a path to designc's saved sign-in (absolute, must exist).
public static partial class SetupProfile
{
    public static Task<int> RunAsync(string[] rest, SetupContext ctx, TextReader stdin, TextWriter o, TextWriter err)
    {
        var name = rest.FirstOrDefault() ?? throw new ArgumentException("usage: factory-s2 setup profile <name>");
        if (!NameRule().IsMatch(name)) throw new ArgumentException("the profile name may hold letters, digits, '.', '_' and '-' only");
        var file = FactoryConfigFile.Load(ctx.ConfigPath);
        var cur = file.Profiles[name] is System.Text.Json.Nodes.JsonObject j ? FeaturesProfile.FromJson(j) : null;
        var ask = new Prompter(stdin, o, echo: Console.IsInputRedirected || stdin is StringReader);

        o.WriteLine($"factory-s2 setup profile {name}: saved in {ctx.ConfigPath} (paths only, no secrets). Enter accepts the [default].");
        var registry = Required(ask, "Registry folder (absolute)", cur?.Registry, v => AbsoluteOrWhy(v));
        if (!Directory.Exists(registry)) o.WriteLine($"  note: {registry} does not exist yet");
        var repo = Required(ask, "App repo folder (absolute)", cur?.Repo, v => AbsoluteOrWhy(v));
        if (!Directory.Exists(repo)) o.WriteLine($"  note: {repo} does not exist yet");
        var designc = Required(ask, "designc app folder (absolute)", cur?.Designc ?? ctx.Effective(file).GetValueOrDefault("FACTORY_DESIGNC_DIR"), v => AbsoluteOrWhy(v));
        if (!File.Exists(Path.Combine(designc, "scripts", "feature-run.js"))) o.WriteLine($"  note: {designc} has no scripts/feature-run.js");

        var starts = new List<string>();
        for (int k = 0; ;)
        {
            var def = cur is not null && k < cur.Start.Count ? cur.Start[k] : "";
            var s = ask.Ask($"Start command {starts.Count + 1}{(starts.Count == 0 ? " (the Factory starts the app itself)" : " (Enter when done)")}{(def.Length > 0 ? "; - removes it" : "")}", def);
            if (s == "-" && def.Length > 0) { k++; continue; }
            if (s.Length == 0)
            {
                if (starts.Count == 0) { o.WriteLine("  at least one start command is needed"); continue; }
                break;
            }
            starts.Add(s);
            k++;
        }

        string Url(string q, string? def, bool optional) => ask.Ask(q, def ?? "", v =>
            v.Length == 0 ? optional ? null : "a URL is required"
            : Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? null : "must be an absolute http(s) URL");
        var baseUrl = Url("Base URL the app answers on", cur?.BaseUrl, optional: false);
        var apiBase = Url("API base URL (Enter for none)", cur?.ApiBaseUrl, optional: true);
        var auth = ask.Ask("Auth file saved by designc's auth-save.js (absolute; Enter for none)", cur?.Auth ?? "", v =>
            v.Length == 0 ? null : !Path.IsPathRooted(v) ? "must be an absolute path" : !File.Exists(v) ? $"{v} does not exist" : null);
        var scope = auth.Length > 0 ? Required(ask, "API scope", cur?.ApiScope, _ => null) : "";

        var parms = new List<(string, string)>();
        o.WriteLine("Extra --param values, name=value (Enter when done).");
        var existing = cur?.Params.Where(x => x.Name is not ("auth" or "apiScope")).Select(x => $"{x.Name}={x.Value}").ToList() ?? [];
        for (int k = 0; ;)
        {
            var def = k < existing.Count ? existing[k] : "";
            var p = ask.Ask($"Param {parms.Count + 1}{(def.Length > 0 ? " (- removes it)" : "")}", def, v =>
            {
                if (v.Length == 0 || (v == "-" && def.Length > 0)) return null;
                var eq = v.IndexOf('=');
                if (eq < 1) return "needs name=value";
                return SettingsCatalog.IsSecret(v[..eq]) ? $"{v[..eq]} looks like a secret and is never stored; the sign-in token comes from the auth file at run time" : null;
            });
            if (p == "-" && def.Length > 0) { k++; continue; }
            if (p.Length == 0) break;
            parms.Add((p[..p.IndexOf('=')], p[(p.IndexOf('=') + 1)..]));
            k++;
        }

        var profile = new FeaturesProfile(registry, repo, designc, starts, baseUrl, apiBase.Length > 0 ? apiBase : null,
            auth.Length > 0 ? auth : null, auth.Length > 0 ? scope : null, parms);
        o.WriteLine($"profile {name}:");
        foreach (var l in profile.Lines()) o.WriteLine("  " + l);
        if (!ask.Confirm($"Save it in {ctx.ConfigPath}?", true)) { o.WriteLine("nothing written"); return Task.FromResult(0); }
        file.Profiles[name] = profile.ToJson();
        file.Save(ctx.ConfigPath);
        o.WriteLine($"saved. Run: factory-s2 features --profile {name} [--feature id] [--item W-1]");
        return Task.FromResult(0);
    }

    private static string Required(Prompter ask, string q, string? def, Func<string, string?> check) =>
        ask.Ask(q, def ?? "", v => v.Length == 0 ? "required" : check(v));

    private static string? AbsoluteOrWhy(string v) => Path.IsPathRooted(v) ? null : "must be an absolute path";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex NameRule();
}
