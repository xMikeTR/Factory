using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.S2.Verify;
using static Factory.S2.CliOptions;

namespace Factory.S2.Setup;

/// `factory-s2 setup [--section models|sandbox|contracts|pobserve|file-size|langfuse|npm|code-prs|commands] [--code-prs host|local --commands "<prefixes;...>" --repo <folder to suggest commands from> --sandbox s --designc-dir <designc app folder> (sandbox section) --contracts c --pobserve-logs <folder> --file-size-mode off|report|block --max-file-lines <n> --langfuse-host u --capture-content --npmrc <path>] [--provider p --project x --region r --gateway-url u --gateway-timeout s --model-frontier m --model-standard m --model-small m --reviewer-model m --reviewer-same-family --yes]`.
/// One question at a time, each with a detected default (Enter accepts it); a flag answers its question. It shows the change as a diff against the
/// current file and asks before writing. It writes only FACTORY_* values that are not secrets, and makes no model call unless asked to test.
/// `setup profile <name>` saves a run profile for `features` (SetupProfile).
public static class SetupWizard
{
    private static readonly string[] Providers = ["vertex", "anthropic", "claude-code", "openai"];
    private const string DefaultGemini = "google/gemini-2.5-pro";

    public static async Task<int> RunAsync(string[] rest, SetupContext ctx, TextReader stdin, TextWriter o, TextWriter err, CancellationToken ct)
    {
        if (rest.FirstOrDefault() == "profile") return await SetupProfile.RunAsync(rest.Skip(1).ToArray(), ctx, stdin, o, err);

        var flags = ParseOptions(rest);
        var yes = flags.ContainsKey("yes");
        var ask = new Prompter(stdin, o, echo: Console.IsInputRedirected || stdin is StringReader);
        var file = FactoryConfigFile.Load(ctx.ConfigPath);
        var effective = ctx.Effective(file);
        string Cur(string name) => effective.GetValueOrDefault(name) ?? "";

        // flag, else (--yes) the default, else ask
        string Answer(string flag, string question, string def, Func<string, string?>? check = null)
        {
            if (flags.TryGetValue(flag, out var given))
            {
                if (check?.Invoke(given) is { } why) throw new ArgumentException($"--{flag}: {why}");
                return given;
            }
            return yes ? def : ask.Ask(question, def, check);
        }

        o.WriteLine($"factory-s2 setup: writes {ctx.ConfigPath} (no secrets, no model call). Enter accepts the [default].");
        var section = flags.GetValueOrDefault("section") ?? "all";
        if (section is not ("all" or "models" or "sandbox" or "contracts" or "pobserve" or "file-size" or "langfuse" or "npm" or "code-prs" or "commands"))
            throw new ArgumentException("--section must be models|sandbox|contracts|pobserve|langfuse|npm|code-prs|commands|file-size");
        var want = new Dictionary<string, string?>();
        var secretHints = new List<(string Name, string Value)>();
        var runModels = section is "all" or "models";
        var sandboxFailed = false;

        // an optional section runs when it is named, when its flags are given, or when the person says yes (never under --yes alone)
        bool Wants(string name, string label, params string[] sectionFlags) =>
            section == name || (section == "all" && (sectionFlags.Any(flags.ContainsKey) || (!yes && ask.Confirm($"Set up the {label} now?", false))));

        if (runModels)
        {
            var adc = ctx.AdcFound();
            var providerDefault = Cur("FACTORY_PROVIDER") is { Length: > 0 } cp ? cp : adc ? "vertex" : "openai";
            var provider = Answer("provider", $"Provider ({string.Join(" | ", Providers)})", providerDefault,
                v => Providers.Contains(v) ? null : $"'{v}' is not {string.Join("|", Providers)}");

            want["FACTORY_PROVIDER"] = provider;
            if (provider == "vertex")
            {
                if (adc) o.WriteLine("Application Default Credentials found.");
                else o.WriteLine("No Application Default Credentials found. Run: gcloud auth application-default login");
                var projectDefault = Cur("FACTORY_VERTEX_PROJECT") is { Length: > 0 } p ? p
                    : Cur("GOOGLE_CLOUD_PROJECT") is { Length: > 0 } g ? g : await ctx.GcloudProject(ct) ?? "";
                want["FACTORY_VERTEX_PROJECT"] = Answer("project", "Vertex project", projectDefault, v => v.Length > 0 ? null : "a project is required");
                want["FACTORY_VERTEX_REGION"] = Answer("region", "Vertex region", Cur("FACTORY_VERTEX_REGION") is { Length: > 0 } r ? r : "global");
            }
            else
            {
                want["FACTORY_VERTEX_PROJECT"] = null;
                want["FACTORY_VERTEX_REGION"] = null;
            }
            if (provider == "openai")
            {
                want["FACTORY_GATEWAY_URL"] = Answer("gateway-url", "Gateway URL", Cur("FACTORY_GATEWAY_URL") is { Length: > 0 } u ? u : "http://localhost:4000/v1",
                    v => Uri.TryCreate(v, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? null : "must be an http(s) URL");
                secretHints.Add(("FACTORY_GATEWAY_KEY", "<your gateway key>"));
                // 100 s is the client default and is not pinned; raise it for slow local models (e.g. Ollama on CPU)
                var timeout = Answer("gateway-timeout", "Seconds to wait for one model call (raise for slow local models)",
                    Cur("FACTORY_GATEWAY_TIMEOUT_SEC") is { Length: > 0 } ts ? ts : "100",
                    v => int.TryParse(v, out var n) && n > 0 ? null : "must be a whole number of seconds above 0");
                want["FACTORY_GATEWAY_TIMEOUT_SEC"] = timeout == "100" ? null : timeout;
            }
            else
            {
                want["FACTORY_GATEWAY_TIMEOUT_SEC"] = null;
                want["FACTORY_GATEWAY_URL"] = Cur("FACTORY_GATEWAY_URL") is { Length: > 0 } gu && provider == "anthropic" && file.Env.ContainsKey("FACTORY_GATEWAY_URL") ? gu : null;
            }
            if (provider == "anthropic") secretHints.Add(("ANTHROPIC_API_KEY", "<your key>"));
            if (provider == "claude-code") o.WriteLine("Claude subscription: run `claude login` once; no key is needed.");

            var builtin = Defaults.ModelsFor(provider);
            string Tier(string flag, string label, string name, string def) =>
                Answer(flag, $"Model for the {label} tier", Cur(name) is { Length: > 0 } c ? c : def);
            var frontier = Tier("model-frontier", "frontier", "FACTORY_MODEL_FRONTIER", builtin.Frontier);
            var standard = Tier("model-standard", "standard", "FACTORY_MODEL_STANDARD", builtin.Standard);
            var small = Tier("model-small", "small", "FACTORY_MODEL_SMALL", builtin.Small);
            // a built-in default is not pinned: switching provider later then picks up the new provider's defaults
            want["FACTORY_MODEL_FRONTIER"] = frontier == builtin.Frontier ? null : frontier;
            want["FACTORY_MODEL_STANDARD"] = standard == builtin.Standard ? null : standard;
            want["FACTORY_MODEL_SMALL"] = small == builtin.Small ? null : small;

            string[] reviewerKeys = ["FACTORY_REVIEWER_MODEL_FRONTIER", "FACTORY_REVIEWER_MODEL_STANDARD", "FACTORY_REVIEWER_MODEL_SMALL"];
            var reviewerConfigured = reviewerKeys.Any(k => Cur(k).Length > 0);
            if (flags.ContainsKey("reviewer-same-family") && flags.ContainsKey("reviewer-model"))
                throw new ArgumentException("--reviewer-same-family and --reviewer-model are exclusive");
            var anotherFamily = provider == "vertex";
            string choice;
            if (flags.ContainsKey("reviewer-same-family")) choice = "same";
            else if (flags.ContainsKey("reviewer-model"))
                choice = anotherFamily ? "another" : throw new ArgumentException("--reviewer-model needs --provider vertex (other providers: factory-s2 config set FACTORY_REVIEWER_PROVIDER ...)");
            else
            {
                var def = anotherFamily ? (Cur("FACTORY_REVIEWER_SAME_FAMILY") == "allow" && !reviewerConfigured ? "same" : "another") : reviewerConfigured ? "keep" : "same";
                var options = anotherFamily ? "another | same" : "keep | same";
                choice = yes ? def : ask.Ask($"Reviewer ({options}); another = a different model family, same = dry-run merges only", def,
                    v => (anotherFamily ? v is "another" or "same" : v is "keep" or "same") ? null : $"answer {options}");
            }
            foreach (var k in reviewerKeys) want[k] = null;
            want["FACTORY_REVIEWER_SAME_FAMILY"] = null;
            if (choice == "same")
            {
                want["FACTORY_REVIEWER_SAME_FAMILY"] = "allow";
                o.WriteLine("Same-family reviews are stamped as such and work only with dry-run merges (no --github or --azdo, or FACTORY_CODE_PRS=local: factory-s2 setup --section code-prs).");
            }
            else if (choice == "another")
            {
                var model = Answer("reviewer-model", "Reviewer model (a Gemini id; the family is inferred)", Cur("FACTORY_REVIEWER_MODEL_STANDARD") is { Length: > 0 } rm ? rm : DefaultGemini);
                foreach (var k in reviewerKeys) want[k] = model;
            }
            else foreach (var k in reviewerKeys) want[k] = Cur(k).Length > 0 ? Cur(k) : null; // keep
        }

        if (Wants("sandbox", "sandbox", "sandbox"))
        {
            var sandbox = Answer("sandbox", "Sandbox (docker | local); local runs agent code on the host with no isolation",
                Cur("FACTORY_SANDBOX") is { Length: > 0 } cs ? cs : "docker", v => SettingsCatalog.SandboxProblem(v));
            want["FACTORY_SANDBOX"] = sandbox == "docker" ? null : sandbox;
            var engine = Cur("FACTORY_CONTAINER_ENGINE") is { Length: > 0 } ce ? ce : "podman";
            want["FACTORY_CONTAINER_ENGINE"] = Cur("FACTORY_CONTAINER_ENGINE") is { Length: > 0 } ke ? ke : null;
            if (sandbox.Contains("docker") && !ctx.OnPath(engine))
            {
                if (engine == "podman" && ctx.OnPath("docker") && (yes || ask.Confirm("Use docker as the container engine?", true))) want["FACTORY_CONTAINER_ENGINE"] = "docker";
                else o.WriteLine($"note: the container engine {engine} is not on the PATH (install it, or factory-s2 config set FACTORY_CONTAINER_ENGINE docker)");
            }
            // Named only (--section sandbox): the steps start a VM, build a 5 GB image and run containers, so never as a side effect of the other sections.
            if (section == "sandbox" && sandbox.Contains("docker") && ctx.SandboxSetup is { } steps)
            {
                bool Confirm(string q, bool def)
                {
                    if (!yes) return ask.Confirm(q, def);
                    o.WriteLine($"  --yes: {q} -> {(def ? "yes" : "no")} (the default)");
                    return def;
                }
                var chosenEngine = want["FACTORY_CONTAINER_ENGINE"] is { Length: > 0 } we ? we : engine;
                var result = await SandboxSetup.RunAsync(steps, ctx, chosenEngine, ContainerEngine.Image(Cur), Cur("FACTORY_DESIGNC_DIR"), Confirm,
                    (q, def) => Answer("designc-dir", q, def), o, ct);
                if (result.ContainerUser is { } cu) want["FACTORY_CONTAINER_USER"] = cu;
                if (result.DesigncDir is { } dd && dd != Cur("FACTORY_DESIGNC_DIR")) want["FACTORY_DESIGNC_DIR"] = dd;
                sandboxFailed = !result.Ok;
            }
        }
        if (Wants("contracts", "agent contracts check", "contracts"))
        {
            var contracts = Answer("contracts", "Agents without a compiled contract (warn | require | off)", Cur("FACTORY_CONTRACTS") is { Length: > 0 } cc ? cc : "warn",
                v => v is "warn" or "require" or "off" ? null : "answer warn, require or off");
            want["FACTORY_CONTRACTS"] = contracts == "warn" ? null : contracts;
        }
        // asked for only when named (--section code-prs or --code-prs), like pobserve, so the default walk-through keeps its questions
        if (section == "code-prs" || flags.ContainsKey("code-prs"))
        {
            var codePrs = Answer("code-prs", "Code PRs (host | local); local writes them under .factory/runs/<id>/ while --github/--azdo still reads registry approval",
                Cur(CodePrs.Name) is { Length: > 0 } cp2 ? cp2 : "host", v => CodePrs.Values.Contains(v) ? null : "answer host or local");
            want[CodePrs.Name] = codePrs == "host" ? null : codePrs;
        }
        // asked for only when named (--section commands or --commands), like code-prs. The default comes from what the repo holds (--repo <dir>, else the current folder); the person confirms or edits it.
        if (section == "commands" || flags.ContainsKey("commands"))
        {
            var repoDir = flags.GetValueOrDefault("repo") is { Length: > 0 } rd ? rd : ctx.RepoDir;
            var suggested = Cur(CommandList.Name) is { Length: > 0 } cc2 ? cc2 : CommandList.Suggest(repoDir);
            o.WriteLine($"Commands an agent may run, ';'-separated prefixes (a command must equal a prefix or start with it and a space). Suggested from {repoDir}.");
            var commands = Answer("commands", "Allowed commands", suggested, v => CommandList.Split(v).Length > 0 && v.Trim().Length > 0 ? null : "at least one command is required");
            want[CommandList.Name] = commands == CommandList.DotnetDefault ? null : commands;
        }
        // asked for only when named (--section pobserve or --pobserve-logs), like npm, so the default walk-through keeps its questions
        if (section == "pobserve" || flags.ContainsKey("pobserve-logs"))
        {
            var logs = Answer("pobserve-logs", "Folder of the PObserve event logs, in the worktree", Cur("FACTORY_POBSERVE_LOGS") is { Length: > 0 } pl ? pl : PObserveRun.DefaultLogs,
                v => v.Trim().Length > 0 ? null : "a folder is required");
            want["FACTORY_POBSERVE_LOGS"] = logs == PObserveRun.DefaultLogs ? null : logs;
        }
        // asked for only when named (--section file-size, --file-size-mode or --max-file-lines), like pobserve. A value equal to the default is not pinned.
        if (section == "file-size" || flags.ContainsKey("file-size-mode") || flags.ContainsKey("max-file-lines"))
        {
            o.WriteLine("The file-size ratchet: a source or test file over the limit may not grow, and no file may cross it. A repo's .factory/policy.yaml (quality.fileSize, quality.maxFileLines) overrides these.");
            var mode = Answer("file-size-mode", "File-size rule (block | report | off)", Cur(FileSizePolicy.ModeVariable) is { Length: > 0 } fm ? fm : "block",
                v => FileSizePolicy.ParseMode(v) is not null && v == v.Trim().ToLowerInvariant() ? null : "answer block, report or off");
            want[FileSizePolicy.ModeVariable] = mode == "block" ? null : mode;
            var lines = Answer("max-file-lines", "Most lines a source file may have", Cur(FileSizePolicy.LinesVariable) is { Length: > 0 } fl ? fl : FileSizePolicy.Default.MaxLines.ToString(),
                v => SettingsCatalog.Refusal(FileSizePolicy.LinesVariable, v));
            want[FileSizePolicy.LinesVariable] = lines == FileSizePolicy.Default.MaxLines.ToString() ? null : lines;
        }
        if (Wants("langfuse", "Langfuse tracing", "langfuse-host", "capture-content"))
        {
            want["LANGFUSE_HOST"] = Answer("langfuse-host", "Langfuse URL", Cur("LANGFUSE_HOST") is { Length: > 0 } lh ? lh : "https://cloud.langfuse.com",
                v => Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? null : "must be an http(s) URL");
            var captured = Cur("FACTORY_OTEL_CAPTURE_CONTENT") == "1";
            if (flags.ContainsKey("capture-content")) captured = true;
            else if (!yes) captured = ask.Confirm("Also put prompts and replies on spans (FACTORY_OTEL_CAPTURE_CONTENT)?", captured);
            want["FACTORY_OTEL_CAPTURE_CONTENT"] = captured ? "1" : null;
            secretHints.Add(("LANGFUSE_PUBLIC_KEY", "<value>"));
            secretHints.Add(("LANGFUSE_SECRET_KEY", "<value>"));
        }

        // The private npm feed is asked for only when named (--section npm or --npmrc): the path of the person's own npmrc, never its content.
        if (section == "npm" || flags.ContainsKey("npmrc"))
        {
            var npmrc = Answer("npmrc", "Path of your npmrc for a private npm feed (blank = none)", Cur("FACTORY_NPMRC"), v => v.Length == 0 ? null : SettingsCatalog.NpmFeedProblem(v));
            want["FACTORY_NPMRC"] = npmrc.Length == 0 ? null : npmrc;
            if (npmrc.Length > 0)
                o.WriteLine("Only the path is stored. The login stays in your file (use a read-only token, chmod 600); it is mounted read-only into the npm install's own container and nowhere else.");
        }

        void PrintSecretHints()
        {
            foreach (var h in secretHints.Where(h => !ctx.Env.TryGetValue(h.Name, out var set) || set.Length == 0))
                o.WriteLine(ctx.IsWindows ? $"Secrets are never stored. In PowerShell: {EnvHint.Set(h.Name, h.Value, true)}" : $"Secrets are never stored. Add to ~/.profile: {EnvHint.Set(h.Name, h.Value, false)}");
        }

        // the change, as a diff against the current file
        var after = new FactoryConfigFile();
        foreach (var (k, v) in file.Env) after.Env[k] = v;
        foreach (var (k, v) in want)
            if (v is not null) after.Env[k] = v;
            else after.Env.Remove(k);
        var diff = Diff(file.Env, after.Env);
        if (diff.Count == 0) o.WriteLine(sandboxFailed ? "Nothing saved: the sandbox section did not finish." : "No changes: the file already says this.");
        else
        {
            o.WriteLine($"Changes to {ctx.ConfigPath}:");
            foreach (var d in diff) o.WriteLine("  " + d);
        }
        foreach (var (k, v) in after.Env.Where(e => want.ContainsKey(e.Key)))
            if (ctx.Env.TryGetValue(k, out var real) && real.Length > 0 && real != v)
                o.WriteLine($"note: {k} is set in your environment ({real}), which wins over the file");

        if (diff.Count > 0)
        {
            if (!yes && !ask.Confirm($"Write {ctx.ConfigPath}?", true)) { o.WriteLine("nothing written"); PrintSecretHints(); return sandboxFailed ? 1 : 0; }
            after.Profiles.Clear();
            foreach (var (k, v) in file.Profiles) after.Profiles[k] = v?.DeepClone();
            after.Save(ctx.ConfigPath);
            o.WriteLine($"wrote {ctx.ConfigPath} (mode 600)");
        }
        PrintSecretHints();

        if (runModels && !yes && ask.Confirm("Test the connection now? (makes one small paid call)", false))
        {
            try { o.WriteLine($"connection ok (the model replied: {await ctx.TestConnection(after.Overlay(ctx.Env), ct)})"); }
            catch (Exception e) when (e is not OperationCanceledException) { o.WriteLine($"connection failed: {e.GetType().Name}: {e.Message.Split('\n')[0]}"); return 1; }
        }
        if (sandboxFailed) { o.WriteLine("The sandbox is not ready (see above). Fix it, then run: factory-s2 setup --section sandbox"); return 1; }
        o.WriteLine("Next: factory-s2 doctor");
        return 0;
    }

    public static List<string> Diff(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var lines = new List<string>();
        foreach (var k in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var had = before.TryGetValue(k, out var b);
            var has = after.TryGetValue(k, out var a);
            if (!had && has) lines.Add($"+ {k}={a}");
            else if (had && !has) lines.Add($"- {k}={b}");
            else if (b != a) lines.Add($"~ {k}: {b} -> {a}");
        }
        return lines;
    }
}

/// Line-at-a-time questions. A blank answer takes the default; the end of input ends the wizard (nothing is written).
public sealed class Prompter(TextReader input, TextWriter output, bool echo)
{
    public string Ask(string question, string def, Func<string, string?>? check = null)
    {
        while (true)
        {
            output.Write($"{question}{(def.Length > 0 ? $" [{def}]" : "")}: ");
            var line = input.ReadLine() ?? throw new InputEnded();
            var answer = line.Trim().Length == 0 ? def : line.Trim();
            if (echo) output.WriteLine(answer);
            if (check?.Invoke(answer) is { } why) { output.WriteLine($"  {why}"); continue; }
            return answer;
        }
    }

    public bool Confirm(string question, bool def)
    {
        while (true)
        {
            var a = Ask($"{question} ({(def ? "Y/n" : "y/N")})", "").ToLowerInvariant();
            if (a.Length == 0) return def;
            if (a is "y" or "yes") return true;
            if (a is "n" or "no") return false;
            output.WriteLine("  answer y or n");
        }
    }
}
