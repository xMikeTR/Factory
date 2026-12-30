using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.Harness.Telemetry;
using Factory.S2.Verify;



namespace Factory.S2.Setup;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// `factory-s2 doctor`: the Factory's own start-up validation on the effective configuration (environment, then the file), plus the tools a run
/// needs. One line per problem and the exact fix. Never makes a model call. Exit 0 when all is fine, 1 when there are problems.
public static class Doctor
{
    private static readonly string[] VertexProviderVars = ["FACTORY_PROVIDER", "FACTORY_REVIEWER_PROVIDER"];

    public static async Task<int> RunAsync(SetupContext ctx, TextWriter o, CancellationToken ct)
    {
        var problems = 0;
        void Ok(string what) => o.WriteLine($"ok       {what}");
        void Note(string what) => o.WriteLine($"note     {what}");
        // The browser is needed only by runs that bind UI pages, which doctor cannot know: say so as a note, never as a failure.
        static string UiOnly(Factory.Harness.Sandbox.SandboxProblem p) =>
            $"{p.What} (only runs that bind UI pages need it, so this does not fail doctor; fix: {string.Join("; ", p.Fixes)})";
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

        // The file-size ratchet: the effective mode and limit, and where each came from (the repo's policy.yaml beats the setting).
        void FileSizeCheck()
        {
            var bad = false;
            foreach (var n in new[] { FileSizePolicy.ModeVariable, FileSizePolicy.LinesVariable })
                if (Get(n).Length > 0 && SettingsCatalog.Refusal(n, Get(n)) is { } why)
                {
                    bad = true;
                    Problem(why, n == FileSizePolicy.ModeVariable ? $"factory-s2 config set {n} block" : $"factory-s2 config set {n} {FileSizePolicy.Default.MaxLines}");
                }
            if (bad) return;
            QualityPolicy? file = null;
            try { file = QualityPolicyFile.Load(ctx.RepoDir); }
            catch (FactoryRejectedException) { } // the policy check above names it
            var fs = FileSizePolicy.Resolve(file, Get(FileSizePolicy.ModeVariable), Get(FileSizePolicy.LinesVariable));
            Ok($"file size: {fs.Mode.ToString().ToLowerInvariant()}, limit {fs.MaxLines} lines per source file "
                + $"({FileSizePolicy.ModeVariable} from {FileSizePolicy.Source(file, Get(FileSizePolicy.ModeVariable), true)}, {FileSizePolicy.LinesVariable} from {FileSizePolicy.Source(file, Get(FileSizePolicy.LinesVariable), false)}); "
                + "change with: factory-s2 setup --section file-size");
        }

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

        var vertex = !unconfigured && VertexProviderVars.Any(n => Get(n) == "vertex");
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
                    ContainerEngine.Image(Get), ct,
                    limitsStatus: v => { if (SandboxPreflight.IsLimitsWarning(v)) o.WriteLine($"WARNING  {v}"); }) is { } sandbox) Problem(sandbox.What, [.. sandbox.Fixes]);
            else if (await SandboxPreflight.StaleImageProblemAsync(names, engine, ctx.Engine(engine), ContainerEngine.Image(Get), ct) is { } stale)
                Note(UiOnly(stale));
            else if (names.Contains("docker") && ctx.BrowserProbe is { } browser && await browser(engine, ContainerEngine.Image(Get), ct) is { } noBrowser)
                Note(UiOnly(noBrowser));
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

        FileSizeCheck();

        var pobserveLogs = Get("FACTORY_POBSERVE_LOGS") is { Length: > 0 } pl ? pl : PObserveRun.DefaultLogs;
        Note($"PObserve logs folder: {pobserveLogs} (inside each run's worktree, so it is checked at the run)");

        // Tracing: off is a normal state (one note, exit code unchanged); configured means it is tested with a short timeout.
        var otlp = Get("OTEL_EXPORTER_OTLP_ENDPOINT").Trim();
        var langfuseMissing = LangfuseTarget.MissingWhenPartial(env);
        var probeTimeout = TimeSpan.FromSeconds(4);
        if (otlp.Length == 0 && langfuseMissing.Length > 0)
        {
            var isSet = LangfuseTarget.Variables.Except(langfuseMissing).ToArray();
            string Are(string[] names) => names.Length == 1 ? "is" : "are";
            Problem($"{string.Join(" and ", isSet)} {Are(isSet)} set but {string.Join(" and ", langfuseMissing)} {Are(langfuseMissing)} not, so tracing stays off",
                [.. langfuseMissing.Select(n => n == "LANGFUSE_HOST" ? "factory-s2 config set LANGFUSE_HOST https://cloud.langfuse.com   (or factory-s2 setup --section langfuse)"
                    : EnvHint.Set(n, "<value>", ctx.IsWindows) + "   (keys are never stored in the config file)")]);
        }
        else if (LangfuseTarget.From(env) is { } langfuse)
        {
            var (probe, detail) = await langfuse.ProbeAsync(probeTimeout, ct);
            switch (probe)
            {
                case LangfuseTarget.ProbeResult.Ok: Ok($"Langfuse tracing: {langfuse.Host} answered and accepted the keys"); break;
                case LangfuseTarget.ProbeResult.WrongKeys:
                    Problem($"Langfuse at {langfuse.Host} refused the keys ({detail}), so traces and the task_passed score will not arrive",
                        "check LANGFUSE_PUBLIC_KEY and LANGFUSE_SECRET_KEY are the pair of one project, and from the same Langfuse region or server as LANGFUSE_HOST");
                    break;
                case LangfuseTarget.ProbeResult.Unreachable:
                    // tracing is optional and a run never waits on it: a Langfuse that is simply not up (stopped with its podman machine, say) is a note, not a problem
                    Note($"Langfuse at {langfuse.Host} is not answering ({detail}), so this run's traces will not arrive; runs are not affected. " +
                        "If you host it yourself, start it again (a podman machine restart stops it); otherwise check LANGFUSE_HOST (factory config set LANGFUSE_HOST <url>) and your network or proxy");
                    break;
                default:
                    Problem($"Langfuse at {langfuse.Host} answered {detail} to a read-only check",
                        "check LANGFUSE_HOST is the Langfuse base URL (no /api path), and that a self-hosted Langfuse is version 3.22 or later");
                    break;
            }
        }
        else if (otlp.Length > 0)
        {
            var (reachable, detail) = await LangfuseTarget.ReachAsync(otlp, probeTimeout, ct);
            if (reachable) Ok($"trace endpoint {detail} accepts connections (OTEL_EXPORTER_OTLP_ENDPOINT; keys and headers are not checked)");
            else Note($"trace endpoint {otlp} is not answering ({detail}), so this run's traces will not arrive; runs are not affected. " +
                "Start the collector, or check OTEL_EXPORTER_OTLP_ENDPOINT (factory config set OTEL_EXPORTER_OTLP_ENDPOINT <url>), or unset it to turn tracing off");
        }
        else Note("tracing is off (optional). To turn it on: factory-s2 setup --section langfuse, then set LANGFUSE_PUBLIC_KEY and LANGFUSE_SECRET_KEY in your shell; or set OTEL_EXPORTER_OTLP_ENDPOINT for another collector");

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

        // The frozen acceptance checks of the newest frozen handover: can they start in this repo? (Same question the run asks before any model call; nothing is installed.)
        var stateDir = Get("FACTORY_STATE_DIR") is { Length: > 0 } sd ? sd : Path.Combine(ctx.RepoDir, ".factory");
        var handovers = Path.Combine(stateDir, "handovers");
        if (Directory.Exists(handovers) && Directory.EnumerateFiles(handovers, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() is { } newest)
        {
            try
            {
                var frozen = Core.ParseHandover(await File.ReadAllTextAsync(newest, ct));
                var command = Get("FACTORY_ACCEPTANCE_CMD") is { Length: > 0 } ac ? ac : "npx playwright test --reporter=json";
                if (frozen.AcceptanceSpecs.IsEmpty) { }
                else if (!Directory.Exists(HandoverInput.SpecsFolder(newest)))
                    Problem($"{Path.GetFileName(newest)} lists acceptance specs but their files are not beside it", $"freeze the handover directory again: factory-s2 run --handover <handover dir>");
                else if (await RunnableChecksPreflight.RefusalAsync(ctx.RepoDir, baseBranch0(), command, HandoverInput.SpecsFolder(newest), frozen, ct) is { } refusal)
                    Problem($"the frozen acceptance checks of {Path.GetFileName(newest)} cannot start in {ctx.RepoDir}", [.. refusal.Split('\n').Skip(1).Where(l => l.Length > 0)]);
                else Ok($"the frozen acceptance checks of {Path.GetFileName(newest)} can start (runner, config and imported packages are declared)");
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException) { Note($"could not read {newest} to check its acceptance specs"); }
        }
        string baseBranch0() => Get("FACTORY_BASE_BRANCH") is { Length: > 0 } b0 ? b0 : "main";

        await o.WriteLineAsync(problems == 0 ? "all fine" : $"{problems} problem(s)");
        return problems == 0 ? 0 : 1;
    }

    private static string[] NamesOf(string v) { try { return [.. FallbackSandboxFactory.Parse(v.Length > 0 ? v : null)]; } catch (ArgumentException) { return []; } }

    private static string[] FixesFor(string title, string[] errors)
    {
        if (title.StartsWith("no Vertex project", StringComparison.Ordinal)) return ["factory-s2 config set FACTORY_VERTEX_PROJECT <project>"];
        if (title.StartsWith("no gateway key", StringComparison.Ordinal))
            return [$"export {(errors.Any(e => e.Contains("ANTHROPIC_API_KEY")) ? "ANTHROPIC_API_KEY" : "FACTORY_GATEWAY_KEY")}=<key>   (in ~/.profile; keys are never stored in the config file)"];
        if (title.StartsWith("FACTORY_PROVIDER is invalid", StringComparison.Ordinal)) return ["factory-s2 config set FACTORY_PROVIDER vertex   (or anthropic, claude-code, openai)"];
        if (title.StartsWith("the reviewer is not independent", StringComparison.Ordinal))
            return [.. errors, "factory-s2 setup   (picks a Gemini reviewer on Vertex, or same-family)"];
        return errors;
    }
}
