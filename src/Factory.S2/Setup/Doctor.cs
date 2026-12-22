using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.S2.Verify;

namespace Factory.S2.Setup;

/// `factory-s2 doctor`: the Factory's own start-up validation on the effective configuration (environment, then the file), plus the tools a run
/// needs. One line per problem and the exact fix. Never makes a model call. Exit 0 when all is fine, 1 when there are problems.
public static class Doctor
{
    public static async Task<int> RunAsync(SetupContext ctx, TextWriter o, CancellationToken ct)
    {
        var problems = 0;
        void Ok(string what) => o.WriteLine($"ok       {what}");
        void Note(string what) => o.WriteLine($"note     {what}");
        void Problem(string what, params string[] fixes)
        {
            problems++;
            o.WriteLine($"PROBLEM  {what}");
            foreach (var f in fixes) o.WriteLine($"  fix: {f}");
        }

        FactoryConfigFile file;
        try { file = FactoryConfigFile.Load(ctx.ConfigPath); }
        catch (ArgumentException e)
        {
            Problem(e.Message.Split('\n')[0], $"fix or delete {ctx.ConfigPath}, then run `factory-s2 setup`");
            return 1;
        }
        var hasFile = File.Exists(ctx.ConfigPath);
        // Nothing chosen yet: model checks would only report defaults the user never picked (e.g. a gateway key a Vertex user never needs).
        var unconfigured = !hasFile && string.IsNullOrEmpty(ctx.Effective(file).GetValueOrDefault("FACTORY_PROVIDER"));
        if (unconfigured) Problem("no Factory config yet", "factory-s2 setup");
        else Ok(hasFile ? $"config file {ctx.ConfigPath}" : $"no config file ({ctx.ConfigPath}); the environment and built-in defaults apply");
        foreach (var secret in file.Env.Keys.Where(SettingsCatalog.IsSecret))
            Problem($"{secret} is a secret and is in the config file (it is ignored)", $"factory-s2 config unset {secret}", $"export {secret}=<value>   (in ~/.profile)");

        var env = ctx.Effective(file);
        string Get(string n) => env.GetValueOrDefault(n) ?? "";

        if (!unconfigured) try
        {
            var gateways = ModelGateways.FromEnvironment(env, mergesAreDryRun: true);
            Ok($"model settings: provider {Get("FACTORY_PROVIDER") switch { "" => "openai", var p => p }}, "
               + $"implementer {gateways.Implementer.StandardModel}, reviewer {gateways.Reviewer.StandardModel} ({gateways.ReviewerIndependence})");
            if (gateways.ReviewerIndependence == Independence.SameFamily)
                Note("same-family reviewer: valid only with dry-run merges (no --github or --azdo, or FACTORY_CODE_PRS=local, which keeps code PRs local while --github/--azdo still reads registry approval)");
        }
        catch (FactoryRejectedException e)
        {
            var title = e.Message.Split('\n')[0].TrimEnd(':');
            Problem(title, FixesFor(title, e.Errors));
        }

        var codePrsSource = ctx.Env.TryGetValue(CodePrs.Name, out var cpe) && cpe.Length > 0 ? "env" : file.Env.ContainsKey(CodePrs.Name) ? "file" : "default";
        try
        {
            var local = CodePrs.IsLocal(Get(CodePrs.Name));
            Ok(local ? $"code PRs: local ({CodePrs.Name}=local, from {codePrsSource}); --github/--azdo only reads registry approval, merges are dry-run"
                     : $"code PRs: host ({CodePrs.Name}=host, from {codePrsSource}); --github/--azdo opens and merges them");
        }
        catch (ArgumentException e) { Problem(e.Message, $"factory-s2 config set {CodePrs.Name} host"); }

        var commandsSource = ctx.Env.TryGetValue(CommandList.Name, out var cme) && cme.Length > 0 ? "env" : file.Env.ContainsKey(CommandList.Name) ? "file" : "default";
        var commands = Get(CommandList.Name);
        if (CommandList.NodeOnlyButDotnetList(ctx.RepoDir, commands))
            Note($"warning: {CommandList.Name} is {(commands.Length == 0 ? CommandList.DotnetDefault + " (default)" : commands)} (from {commandsSource}) but {ctx.RepoDir} is a Node repo (package.json, no .sln/.csproj), so agents cannot run its tests. "
                + $"Fix: factory-s2 config set {CommandList.Name} \"{CommandList.NodeSuggestion}\"   (or: factory-s2 setup --section commands)");
        else Ok($"commands the agent may run: {(commands.Length == 0 ? CommandList.DotnetDefault : commands)} ({CommandList.Name}, from {commandsSource})");

        var vertex = !unconfigured && new[] { "FACTORY_PROVIDER", "FACTORY_REVIEWER_PROVIDER" }.Any(n => Get(n) == "vertex");
        if (vertex)
        {
            if (ctx.AdcFound()) Ok("Application Default Credentials found");
            else Problem($"no Application Default Credentials (GOOGLE_APPLICATION_CREDENTIALS or {(ctx.IsWindows ? @"%APPDATA%\gcloud\application_default_credentials.json" : "~/.config/gcloud/application_default_credentials.json")})",
                "gcloud auth application-default login   (not needed on a GCP VM with a service account)");
        }

        var designc = Get("FACTORY_DESIGNC_DIR");
        if (designc.Length == 0) Note("FACTORY_DESIGNC_DIR is not set (needed by features, parity and preview)");
        else if (!File.Exists(Path.Combine(designc, "scripts", "feature-run.js")))
            Problem($"FACTORY_DESIGNC_DIR {designc} has no scripts/feature-run.js", "factory-s2 config set FACTORY_DESIGNC_DIR <designc app dir>");
        else Ok($"designc app folder {designc}");

        if (designc.Length > 0)
        {
            if (ctx.OnPath("node")) Ok("node is on the PATH");
            else Problem("node is not on the PATH (designc's feature-run and auth-save are node scripts)", "install Node.js 20+ and open a new shell");
        }

        try
        {
            var names = FallbackSandboxFactory.Parse(Get("FACTORY_SANDBOX") is { Length: > 0 } s ? s : null);
            var engine = Get("FACTORY_CONTAINER_ENGINE") is { Length: > 0 } e ? e : "podman";
            if (await SandboxPreflight.ProblemAsync(names, localFallbackOk: false, ctx.IsWindows, ctx.OnPath, engine, ctx.Engine(engine),
                    ContainerEngine.Image(Get), ct) is { } sandbox) Problem(sandbox.What, [.. sandbox.Fixes]);
            else if (names.Contains("docker"))
                Ok(ctx.IsWindows ? $"container engine {engine} is running, has the runner image and enough memory" : $"container engine {engine} is on the PATH");
            if (names.Contains("local"))
                Note("FACTORY_SANDBOX=local: agent-written code runs on this machine with no isolation (your files and network are reachable). Use it only on a machine and repo you trust; factory-s2 config set FACTORY_SANDBOX docker restores the container sandbox");
            if (names.Contains("docker") && Get("FACTORY_CONTAINER_USER") is { Length: > 0 } user)
            {
                if (ContainerUsers.Problem(user) is { } userWhy) Problem(userWhy, "factory-s2 config set FACTORY_CONTAINER_USER 0:0   (or unset it: factory-s2 config unset FACTORY_CONTAINER_USER)");
                else Ok($"sandbox user {user}");
            }
            else if (names.Contains("docker") && ctx.IsWindows)
                Note("FACTORY_CONTAINER_USER is not set: the sandbox runs as 0:0 inside the podman machine; factory-s2 setup --section sandbox tests which user works");
        }
        catch (ArgumentException e) { Problem(e.Message, "factory-s2 config set FACTORY_SANDBOX docker"); }

        if (designc.Length > 0 || NamesOf(Get("FACTORY_SANDBOX")).Contains("docker"))
        {
            var py = ctx.FindPython();
            if (py is null) Note(PythonLookup.Missing + "   (used by features and preview)");
            else if (await ctx.PyYamlLoads(py, ct)) Ok($"python: {py.Name}, PyYAML loads");
            else Problem($"python found ({py.Name}) but PyYAML does not load", $"{py.Name} -m pip install pyyaml");
        }

        if (Get("FACTORY_NPMRC") is { Length: > 0 } npmrc)
        {
            var feed = new NpmFeed(NpmFeed.Expand(npmrc), []);
            var feedProblems = feed.Problems();
            if (feedProblems.Count == 0) Ok($"private npm feed: {feed.Path} (mounted read-only into the npm install's own container; where agents' code can read is checked at each run)");
            foreach (var why in feedProblems) Problem(why, "factory-s2 config set FACTORY_NPMRC <path of your npmrc>   (or factory-s2 config unset FACTORY_NPMRC)");
            try { if (NpmFeed.LocalProblem(true, FallbackSandboxFactory.Parse(Get("FACTORY_SANDBOX") is { Length: > 0 } sb ? sb : null)) is { } warn) Note(warn); }
            catch (ArgumentException) { /* reported above */ }
        }

        var contracts = Get("FACTORY_CONTRACTS");
        if (contracts.Length > 0 && SettingsCatalog.Refusal("FACTORY_CONTRACTS", contracts) is { } contractsWhy)
            Problem(contractsWhy, "factory-s2 config set FACTORY_CONTRACTS warn");

        var pobserveLogs = Get("FACTORY_POBSERVE_LOGS") is { Length: > 0 } pl ? pl : PObserveRun.DefaultLogs;
        Note($"PObserve logs folder: {pobserveLogs} (inside each run's worktree, so it is checked at the run)");

        if (Get("LANGFUSE_HOST").Length > 0 && Get("OTEL_EXPORTER_OTLP_ENDPOINT").Length == 0)
        {
            var missing = new[] { "LANGFUSE_PUBLIC_KEY", "LANGFUSE_SECRET_KEY" }.Where(n => Get(n).Length == 0).ToArray();
            if (missing.Length == 0) Ok("Langfuse tracing is configured");
            else Problem($"LANGFUSE_HOST is set but {string.Join(" and ", missing)} {(missing.Length == 1 ? "is" : "are")} not, so tracing stays off",
                missing.Select(n => $"export {n}=<value>   (in ~/.profile; keys are never stored in the config file)").ToArray());
        }

        // Azure DevOps origin: the Factory only trusts an approval the branch policy gives, so a missing policy is worth a warning (not a failure).
        var baseBranch = Get("FACTORY_BASE_BRANCH") is { Length: > 0 } bb ? bb : "main";
        if (await ctx.AzdoBranchPolicies(baseBranch, ct) is { } policyJson)
        {
            try
            {
                if (AzdoPolicies.BranchProblem(policyJson, baseBranch) is { } why)
                    Note($"WARNING  {why}. Fix: Azure DevOps > Repos > Branches > {baseBranch} > Branch policies > require reviewers (blocking) and tick \"Reset all approval votes\" on new changes");
                else Ok($"Azure DevOps {baseBranch} has a blocking reviewer policy that resets votes on push");
            }
            catch (System.Text.Json.JsonException) { Note($"WARNING  could not read `az repos policy list` output for {baseBranch}"); }
        }

        o.WriteLine(problems == 0 ? "all fine" : $"{problems} problem(s)");
        return problems == 0 ? 0 : 1;
    }

    private static string[] NamesOf(string v) { try { return [.. FallbackSandboxFactory.Parse(v.Length > 0 ? v : null)]; } catch (ArgumentException) { return []; } }

    private static string[] FixesFor(string title, string[] errors)
    {
        if (title.StartsWith("no Vertex project")) return ["factory-s2 config set FACTORY_VERTEX_PROJECT <project>"];
        if (title.StartsWith("no gateway key"))
            return [$"export {(errors.Any(e => e.Contains("ANTHROPIC_API_KEY")) ? "ANTHROPIC_API_KEY" : "FACTORY_GATEWAY_KEY")}=<key>   (in ~/.profile; keys are never stored in the config file)"];
        if (title.StartsWith("FACTORY_PROVIDER is invalid")) return ["factory-s2 config set FACTORY_PROVIDER vertex   (or anthropic, claude-code, openai)"];
        if (title.StartsWith("the reviewer is not independent"))
            return [.. errors, "factory-s2 setup   (picks a Gemini reviewer on Vertex, or same-family)"];
        return errors;
    }
}
