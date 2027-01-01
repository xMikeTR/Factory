using System.Diagnostics;
using System.Text.RegularExpressions;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.S2.Git;
using Factory.S2.Setup;

namespace Factory.S2;

public sealed record FeaturesOptions(string? Registry, string Repo, string Designc, IReadOnlyList<string> Starts, string BaseUrl, int StartTimeoutSeconds,
    string Feature, string? Journey, string? Item, string Adapter, IReadOnlyList<(string Name, string Value)> Params, string? Out, string? Handover = null, string? ApiBaseUrl = null, bool TokenFromAuth = false);

/// `factory-s2 features`: starts the app itself, runs each journey through designc's feature executor, reads back each journey's
/// effect, and records one `feature_result` per feature at the repo's HEAD through `designc record`. Never writes `ledger/` or
/// `features/` itself. Exit: 0 every recorded feature passed, 1 any failed, 3 could not run (or the app did not come up), 2 an error or a usage error (nothing recorded).
/// `--handover <dir>` reads the journeys from a frozen handover's `features/` (its hashes are checked first) instead of the registry's; `--registry` is
/// still where `designc.json` (verify.ready) comes from and where results are recorded. With `--handover` alone the journeys are judged as far as designc
/// can without a registry's `designc.json` (normally `could_not_run`), nothing is recorded, and that alone does not change the exit code.
public static class FeaturesCommand
{
    /// The command-line entry: `--profile <name>` (saved by `factory-s2 setup profile <name>`) fills in every option not given.
    public static async Task<int> RunCliAsync(CommandInput i)
    {
        var featureArgs = i.Args.ToList();
        FeaturesProfile? profile = null;
        if (featureArgs.IndexOf("--profile") is var at and >= 0)
        {
            if (at + 1 >= featureArgs.Count) throw new ArgumentException("--profile needs a name");
            profile = FeaturesProfile.Load(SetupContext.FromProcess().ConfigPath, featureArgs[at + 1]);
            featureArgs.RemoveRange(at, 2);
        }
        return await RunAsync(Parse(featureArgs.ToArray(), Environment.GetEnvironmentVariable("FACTORY_DESIGNC_DIR"), profile), i.Out, i.Error, i.Ct);
    }

    private static readonly string[] Valued = ["registry", "handover", "repo", "designc", "start", "base-url", "start-timeout", "feature", "journey", "item", "adapter", "param", "out", "api-base-url"];

    /// `args` are the flags after the command word. `--start` and `--param` repeat. A saved `--profile` fills in every option not given
    /// (the command line wins; `--param`s merge per name, the command line winning); its auth file and scope are forwarded as `--param auth` and `--param apiScope`.
    public static FeaturesOptions Parse(string[] args, string? designcFromEnv, FeaturesProfile? profile = null)
    {
        var single = new Dictionary<string, string>();
        var starts = new List<string>();
        var parms = new List<(string, string)>();
        if (profile is not null)
        {
            foreach (var (key, value) in new[] { ("registry", profile.Registry), ("repo", profile.Repo), ("designc", profile.Designc), ("base-url", profile.BaseUrl), ("api-base-url", profile.ApiBaseUrl) })
                if (value is not null) single[key] = value;
        }
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) throw new ArgumentException($"unexpected argument '{args[i]}'");
            var key = args[i][2..];
            if (!Valued.Contains(key)) throw new ArgumentException($"unknown flag --{key}");
            if (i + 1 >= args.Length) throw new ArgumentException($"--{key} needs a value");
            var value = args[++i];
            if (key == "start") starts.Add(value);
            else if (key == "param")
            {
                var eq = value.IndexOf('=');
                if (eq < 1) throw new ArgumentException($"--param needs name=value, got '{value}'");
                parms.Add((value[..eq], value[(eq + 1)..]));
            }
            else single[key] = value;
        }
        if (profile is not null)
        {
            if (starts.Count == 0) starts.AddRange(profile.Start);
            var given = parms.Select(p => p.Item1).ToHashSet();
            var fromProfile = profile.Params.Concat(profile.Auth is null ? [] : [("auth", profile.Auth)]).Concat(profile.ApiScope is null ? [] : [("apiScope", profile.ApiScope)])
                .Where(p => !given.Contains(p.Item1)).DistinctBy(p => p.Item1);
            parms = [.. fromProfile, .. parms];
        }
        string Need(string k) => single.GetValueOrDefault(k) ?? throw new ArgumentException($"--{k} is required");
        var designc = single.GetValueOrDefault("designc") ?? designcFromEnv ?? throw new ArgumentException("--designc <designc app dir> (or FACTORY_DESIGNC_DIR) is required");
        if (starts.Count == 0) throw new ArgumentException("--start \"<command>\" is required (the Factory starts the app itself)");
        var timeout = 60;
        if (single.TryGetValue("start-timeout", out var t) && !int.TryParse(t, out timeout)) throw new ArgumentException("--start-timeout needs whole seconds");
        var handover = single.GetValueOrDefault("handover");
        var registry = handover is null ? Need("registry") : single.GetValueOrDefault("registry");
        if (registry is null && single.ContainsKey("item")) throw new ArgumentException("--item needs --registry (the item is recorded on the registry's ledger)");
        var api = single.GetValueOrDefault("api-base-url");
        if (api is not null && (!Uri.TryCreate(api, UriKind.Absolute, out var apiUri) || apiUri.Scheme is not ("http" or "https")))
            throw new ArgumentException($"--api-base-url must be an absolute http(s) URL, not '{api}'");
        return new FeaturesOptions(registry, Need("repo"), designc, starts, Need("base-url"), timeout, single.GetValueOrDefault("feature") ?? "all",
            single.GetValueOrDefault("journey"), single.GetValueOrDefault("item"), single.GetValueOrDefault("adapter") ?? "web", parms, single.GetValueOrDefault("out"), handover, api,
            profile?.HasAuthAndScope == true);
    }

    /// The bearer for the effect read-back: an exported FACTORY_FEATURES_TOKEN wins; else, when the profile has an auth file and scope, the stdout of
    /// `node <designc>/scripts/auth-save.js token --base-url <base-url> --file <auth> --api-scope <scope>`; else none. The token is returned, never printed;
    /// a failure is a reason taken from auth-save's stderr (with the token scrubbed if it appears there).
    public static async Task<(string? Token, string? Reason)> ResolveTokenAsync(FeaturesOptions o, string? envToken, string node, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(envToken)) return (envToken, null);
        if (!o.TokenFromAuth) return (null, null);
        var auth = o.Params.LastOrDefault(p => p.Name == "auth").Value;
        var scope = o.Params.LastOrDefault(p => p.Name == "apiScope").Value;
        if (auth is null || scope is null) return (null, null);
        var designc = Path.GetFullPath(o.Designc);
        var psi = new ProcessStartInfo(node) { WorkingDirectory = Directory.Exists(designc) ? designc : null, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in new[] { Path.Combine(designc, "scripts", "auth-save.js"), "token", "--base-url", o.BaseUrl, "--file", auth, "--api-scope", scope }) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("node did not start");
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            await p.WaitForExitAsync(limit.Token);
            var token = (await stdout).Trim();
            if (p.ExitCode == 0 && token.Length > 0) return (token, null);
            var why = (await stderr).Trim();
            if (token.Length > 0) why = why.Replace(token, "[token]");
            why = why.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            return (null, p.ExitCode == 0 ? "auth-save printed no token" : why.Length > 0 ? why : $"auth-save exited {p.ExitCode}");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        { return (null, $"{node} did not start ({e.Message}); is Node.js on the PATH?"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return (null, "auth-save did not answer within 60 seconds"); }
    }

    /// Where the effect read-back goes, and so the only origin the bearer is sent to: the API's when `--api-base-url` is set, else the app's.
    public static string ReadBackBase(FeaturesOptions o) => o.ApiBaseUrl ?? o.BaseUrl;

    /// The params designc receives: `--api-base-url` becomes `apiBaseUrl=<url>` unless the caller already passed `--param apiBaseUrl=...` (that wins).
    public static IReadOnlyList<(string Name, string Value)> ForwardedParams(FeaturesOptions o) =>
        o.ApiBaseUrl is null || o.Params.Any(p => p.Name == "apiBaseUrl") ? o.Params : [.. o.Params, ("apiBaseUrl", o.ApiBaseUrl)];

    /// `node` is the executable that runs designc's scripts for the token (a test stands in for it).
    public static async Task<int> RunAsync(FeaturesOptions o, TextWriter stdout, TextWriter stderr, CancellationToken ct, string node = "node")
    {
        var registry = o.Registry is null ? null : Path.GetFullPath(o.Registry);
        var handover = o.Handover is null ? null : Path.GetFullPath(o.Handover);
        if (registry is null && handover is null) { stderr.WriteLine("--registry is required"); return 2; }
        var repo = Path.GetFullPath(o.Repo);
        var designc = Path.GetFullPath(o.Designc);
        var outDir = Path.GetFullPath(o.Out ?? Path.Combine(Path.GetTempPath(), $"factory-features-{DateTime.UtcNow:yyyyMMddTHHmmssZ}"));
        if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
        { stderr.WriteLine($"--base-url must be an http(s) URL, not '{o.BaseUrl}'"); return 2; }
        foreach (var dir in new[] { registry, handover }.OfType<string>())
            if (!Directory.Exists(dir)) { stderr.WriteLine($"no folder {dir}"); return 2; }
        if (!File.Exists(Path.Combine(designc, "scripts", "feature-run.js"))) { stderr.WriteLine($"{designc} is not a designc app folder (no scripts/feature-run.js)"); return 2; }
        foreach (var (what, dir) in new[] { ("the repo", repo), ("the registry", registry), ("the handover", handover) })
            if (dir is not null && Inside(dir, outDir)) { stderr.WriteLine($"--out {outDir} is inside {what}; evidence is kept outside it"); return 2; }

        // A profile with an auth file and scope: the bearer comes from designc's auth-save, in memory only, so nothing is exported by hand.
        var (token, tokenReason) = await ResolveTokenAsync(o, Environment.GetEnvironmentVariable("FACTORY_FEATURES_TOKEN"), node, ct);
        if (tokenReason is not null) { stderr.WriteLine($"could not get a token from auth-save: {tokenReason}"); stderr.WriteLine("nothing recorded"); return 3; }

        using var git = new GitWorkspace(repo, Path.Combine(repo, ".factory"));
        var dirty = await CommitGuard.BlockingPathsAsync(git, repo, registry, ct);
        if (dirty.Count > 0)
        { stderr.WriteLine(CommitGuard.Describe("the repo has uncommitted changes", dirty) + ": features are recorded against a commit, so commit first"); return 2; }
        var commit = await git.HeadAsync(repo, ct);

        if (handover is not null)
        {
            var broken = await CheckHandoverAsync(handover, ct);
            if (broken.Count > 0) { foreach (var b in broken) stderr.WriteLine($"handover {b}"); return 2; }
        }
        var reg = await WorkRegistryReader.ReadAsync(handover ?? registry!, ct);
        var (picked, pickError) = FeatureRunner.Pick(reg.Features, o.Feature, o.Journey);
        var featureProblems = reg.Problems.Where(p => p.StartsWith("features/") && (o.Feature == "all" || p.StartsWith($"features/{o.Feature}."))).ToList();
        if (pickError is not null || featureProblems.Count > 0)
        {
            foreach (var p in featureProblems) stderr.WriteLine(p);
            if (pickError is not null) stderr.WriteLine(pickError);
            return 2;
        }
        var parms = o.Params.ToDictionary(p => p.Name, p => p.Value);

        Directory.CreateDirectory(outDir);
        var launcher = new AppLauncher(o.Starts, repo, o.BaseUrl, outDir, TimeSpan.FromSeconds(o.StartTimeoutSeconds));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancelled.Cancel(); };
        EventHandler onExit = (_, _) => launcher.StopAsync().GetAwaiter().GetResult();
        Console.CancelKeyPress += onCancel;
        AppDomain.CurrentDomain.ProcessExit += onExit;
        try
        {
            var launched = await launcher.StartAsync(cancelled.Token);
            if (!launched.Up) { stderr.WriteLine(launched.Reason); return 3; }
            var runFrom = handover is null ? registry! : ComposeView(Path.Combine(outDir, "view"), handover, registry);
            return await JudgeAndRecordAsync(o, picked!, parms, runFrom, registry, designc, commit, outDir, token, stdout, stderr, cancelled.Token);
        }
        catch (OperationCanceledException) { stderr.WriteLine("cancelled; nothing recorded"); return 2; }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            AppDomain.CurrentDomain.ProcessExit -= onExit;
            await launcher.StopAsync();
        }
    }

    private static async Task<int> JudgeAndRecordAsync(FeaturesOptions o, IReadOnlyList<FeatureFile> picked, Dictionary<string, string> parms,
        string runFrom, string? registry, string designc, string commit, string outDir, string? token, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        using var http = new HttpClient();
        // Sent per request and only to the read-back origin, ReadBackBase(o) (see EffectReadBack.AttachBearer); the value is never printed.
        var results = new List<(string Feature, IReadOnlyList<JourneyRun> Runs)>();
        foreach (var feature in picked)
        {
            var runs = new List<JourneyRun>();
            foreach (var journey in feature.Journeys.Where(j => o.Journey is null || j.Id == o.Journey))
            {
                var call = new JourneyCall(runFrom, feature.Id, journey.Id, o.Adapter, o.BaseUrl, ForwardedParams(o), Path.Combine(outDir, "evidence"));
                var (exit, outText, errText) = await FeatureRunner.RunAsync(designc, call, ct);
                var (parsed, error) = FeatureRunner.Interpret(exit, outText, errText);
                if (parsed is null) { stderr.WriteLine($"{feature.Id}/{journey.Id}: {error}"); stderr.WriteLine("nothing recorded"); return 2; }
                var journeyRuns = parsed.SelectMany(p => p.Journeys).ToList() as IReadOnlyList<JourneyRun>;

                if (journey.Effect is { } effect && journeyRuns.Any(r => r.Outcome == "pass"))
                {
                    var (result, body) = await EffectReadBack.ReadAsync(http, ReadBackBase(o), effect, parms, ct, token);
                    if (body is not null) await SaveEffectAsync(outDir, feature.Id, journey.Id, body, ct);
                    if (result.Outcome == "could_not_run") stderr.WriteLine(result.Message);
                    journeyRuns = FeatureRunner.ApplyEffect(journeyRuns, journey.Id, result, EffectReadBack.ExpandedStepCount(journey, feature.EntryPoints.Count > 0) + 1);
                }
                runs.AddRange(journeyRuns);
            }
            if (runs.Count > 0) results.Add((feature.Id, runs));
        }
        if (results.Count == 0) { stderr.WriteLine("no journey ran; nothing recorded"); return 2; }

        if (registry is not null)
        {
            var rows = results.Select(r => FeatureResultRow.Build(r.Feature, commit, r.Runs, o.Item)).ToList();
            var (recorded, recordError) = await RecordAsync(designc, registry, rows, ct);
            if (!recorded) { stderr.WriteLine(recordError); stderr.WriteLine("nothing recorded"); return 2; }
        }

        foreach (var (feature, runs) in results)
            stdout.WriteLine($"{feature}: {FeatureRunner.OutcomeOf(runs)} ({runs.Count} runs, {runs.Count(r => r.Outcome == "fail")} failed)");
        if (registry is null) stdout.WriteLine("nothing recorded (no --registry): add --registry to record these results and to supply designc.json (verify.ready)");
        stdout.WriteLine($"evidence: {outDir}");
        var outcomes = results.Select(r => FeatureRunner.OutcomeOf(r.Runs)).ToList();
        return outcomes.Contains("fail") ? 1 : outcomes.Contains("could_not_run") ? 3 : 0;
    }

    /// A handover is trusted only while every file handover.yaml lists still hashes to what designc froze (the same check as DesigncHandoverReader),
    /// and every `features:` entry is listed; a feature file the manifest does not name is refused too. Cheap: no repo, no elements.json.
    public static async Task<IReadOnlyList<string>> CheckHandoverAsync(string handover, CancellationToken ct)
    {
        var manifestPath = Path.Combine(handover, "handover.yaml");
        if (!File.Exists(manifestPath)) return ["handover.yaml is missing"];
        Dictionary<string, object?> manifest;
        try { manifest = new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(await File.ReadAllTextAsync(manifestPath, ct)) ?? []; }
        catch (YamlDotNet.Core.YamlException e) { return [$"handover.yaml is not readable: {e.Message}"]; }
        var problems = new List<string>();
        var listed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in (manifest.GetValueOrDefault("files") as List<object?> ?? []).OfType<Dictionary<object, object?>>())
        {
            var rel = entry.GetValueOrDefault("path") as string;
            var hash = entry.GetValueOrDefault("hash")?.ToString();
            if (rel is null || hash is null) { problems.Add("handover.yaml: every file needs path and hash"); continue; }
            listed[rel] = hash;
            var full = Path.Combine(handover, rel);
            if (!File.Exists(full)) problems.Add($"{rel} is listed in handover.yaml but missing");
            else if (Factory.Harness.Registry.DesigncHandoverReader.Hash16(await File.ReadAllTextAsync(full, ct)) != hash)
                problems.Add($"{rel} does not match its frozen hash (changed after the handover was frozen)");
        }
        var named = (manifest.GetValueOrDefault("features") as List<object?> ?? []).Select(x => x?.ToString()).OfType<string>().ToHashSet();
        foreach (var f in named.Where(f => !listed.ContainsKey(f))) problems.Add($"{f} is named under features but not listed with a hash");
        var dir = Path.Combine(handover, "features");
        if (Directory.Exists(dir))
            foreach (var file in Directory.GetFiles(dir).Select(f => $"features/{Path.GetFileName(f)}").Where(f => !named.Contains(f)))
                problems.Add($"{file} is not one of the features handover.yaml lists");
        return problems;
    }

    /// What feature-run reads as its "registry" when journeys come from a handover: the handover's frozen `features/` and `ui/specs/`,
    /// plus `designc.json` from the registry when there is one (designc's ready probe needs verify.ready, and a handover does not carry it).
    /// Built under --out, so nothing is written into the repo, registry or handover.
    private static string ComposeView(string view, string handover, string? registry)
    {
        if (Directory.Exists(view)) Directory.Delete(view, true);
        foreach (var sub in new[] { "features", Path.Combine("ui", "specs") })
        {
            var from = Path.Combine(handover, sub);
            if (!Directory.Exists(from)) continue;
            Directory.CreateDirectory(Path.Combine(view, sub));
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(view, sub, Path.GetFileName(f)));
        }
        Directory.CreateDirectory(view);
        if (registry is not null && File.Exists(Path.Combine(registry, "designc.json"))) File.Copy(Path.Combine(registry, "designc.json"), Path.Combine(view, "designc.json"));
        return view;
    }

    private static async Task SaveEffectAsync(string outDir, string feature, string journey, string body, CancellationToken ct)
    {
        var dir = Path.Combine(outDir, "effects");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, $"{Safe(feature)}--{Safe(journey)}.json"), body, ct);
    }

    private static string Safe(string s) => Regex.Replace(s, "[^A-Za-z0-9._-]", "_");

    /// All rows in one batch through `python3 -m designc record <registry> --by <by> --json`, which validates them all or writes none.
    private static async Task<(bool Ok, string? Error)> RecordAsync(string designc, string registry, IReadOnlyList<string> rows, CancellationToken ct)
    {
        var python = PythonLookup.FindOnProcessPath();
        if (python is null) return (false, PythonLookup.Missing);
        var psi = new ProcessStartInfo(python.File) { WorkingDirectory = Path.Combine(designc, "python"), RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in python.With(["-m", "designc", "record", registry, "--by", RegistryLedgerProjector.By, "--json"])) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{python.Name} did not start");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.StandardInput.WriteAsync(string.Join("\n", rows) + "\n");
        p.StandardInput.Close();
        await p.WaitForExitAsync(ct);
        return p.ExitCode == 0 ? (true, null) : (false, $"designc record refused the rows (exit {p.ExitCode}):\n{(await stdout).Trim()}\n{(await stderr).Trim()}".Trim());
    }

    private static bool Inside(string parent, string child)
    {
        var rel = Path.GetRelativePath(parent, child);
        return rel == "." || (!rel.StartsWith("..") && !Path.IsPathRooted(rel));
    }
}
