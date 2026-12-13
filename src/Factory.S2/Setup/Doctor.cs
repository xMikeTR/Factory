using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;

namespace Factory.S2.Setup;

/// `factory-s2 doctor`: the Factory's own start-up validation on the effective configuration (environment, then the file), plus the tools a run
/// needs. One line per problem and the exact fix. Never makes a model call. Exit 0 when all is fine, 1 when there are problems.
public static class Doctor
{
    public static int Run(SetupContext ctx, TextWriter o)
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
                Note("same-family reviewer: valid only with dry-run merges (no --github or --azdo)");
        }
        catch (FactoryRejectedException e)
        {
            var title = e.Message.Split('\n')[0].TrimEnd(':');
            Problem(title, FixesFor(title, e.Errors));
        }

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
            if (FallbackSandboxFactory.Parse(Get("FACTORY_SANDBOX") is { Length: > 0 } s ? s : null).Contains("docker"))
            {
                var engine = Get("FACTORY_CONTAINER_ENGINE") is { Length: > 0 } e ? e : "podman";
                if (ctx.OnPath(engine)) Ok($"container engine {engine} is on the PATH");
                else Problem($"the sandbox needs a container engine and {engine} is not on the PATH",
                    engine == "podman" ? "factory-s2 config set FACTORY_CONTAINER_ENGINE docker   (if you use docker), or install podman" : $"install {engine}",
                    "or run without containers: factory-s2 config set FACTORY_SANDBOX local   (see README, Sandbox)");
            }
        }
        catch (ArgumentException e) { Problem(e.Message, "factory-s2 config set FACTORY_SANDBOX docker"); }

        if (Get("FACTORY_NPMRC") is { Length: > 0 } npmrc)
        {
            var feed = new NpmFeed(NpmFeed.Expand(npmrc), []);
            var feedProblems = feed.Problems();
            if (feedProblems.Count == 0) Ok($"private npm feed: {feed.Path} (mounted read-only into the npm install's own container; where agents' code can read is checked at each run)");
            foreach (var why in feedProblems) Problem(why, "factory-s2 config set FACTORY_NPMRC <path of your npmrc>   (or factory-s2 config unset FACTORY_NPMRC)");
        }

        var contracts = Get("FACTORY_CONTRACTS");
        if (contracts.Length > 0 && SettingsCatalog.Refusal("FACTORY_CONTRACTS", contracts) is { } contractsWhy)
            Problem(contractsWhy, "factory-s2 config set FACTORY_CONTRACTS warn");

        if (Get("LANGFUSE_HOST").Length > 0 && Get("OTEL_EXPORTER_OTLP_ENDPOINT").Length == 0)
        {
            var missing = new[] { "LANGFUSE_PUBLIC_KEY", "LANGFUSE_SECRET_KEY" }.Where(n => Get(n).Length == 0).ToArray();
            if (missing.Length == 0) Ok("Langfuse tracing is configured");
            else Problem($"LANGFUSE_HOST is set but {string.Join(" and ", missing)} {(missing.Length == 1 ? "is" : "are")} not, so tracing stays off",
                missing.Select(n => $"export {n}=<value>   (in ~/.profile; keys are never stored in the config file)").ToArray());
        }

        o.WriteLine(problems == 0 ? "all fine" : $"{problems} problem(s)");
        return problems == 0 ? 0 : 1;
    }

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
