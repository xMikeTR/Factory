namespace Factory.S2.Setup;

/// The FACTORY_* settings the Factory reads that a person may set (docs/configuration.md is the reference), the secrets that
/// must never reach the config file, and the values the few enum settings accept.
public static class SettingsCatalog
{
    private static readonly string[] Provider = ["openai", "anthropic", "vertex", "claude-code"];

    private static readonly Dictionary<string, string[]> Enums = new()
    {
        ["FACTORY_PROVIDER"] = Provider,
        ["FACTORY_REVIEWER_PROVIDER"] = Provider,
        ["FACTORY_GATEWAY_CACHE_CONTROL"] = ["auto", "on", "off"],
        ["FACTORY_REVIEWER_GATEWAY_CACHE_CONTROL"] = ["auto", "on", "off"],
        ["FACTORY_REVIEWER_SAME_FAMILY"] = ["allow"],
        ["FACTORY_CODE_PRS"] = ["host", "local"],
        ["FACTORY_CONTRACTS"] = ["off", "warn", "require"],
        ["FACTORY_FILE_SIZE_MODE"] = ["off", "report", "block"],
    };

    /// Every name `config set` accepts or `config show` lists, sorted. Secrets are in it (shown only as set/unset), not settable.
    public static readonly IReadOnlyList<string> Names =
    [
        .. new[]
        {
            "ANTHROPIC_API_KEY", "LANGFUSE_HOST", "LANGFUSE_PUBLIC_KEY", "LANGFUSE_SECRET_KEY", "OTEL_EXPORTER_OTLP_ENDPOINT",
            "FACTORY_ACCEPTANCE_CMD", "FACTORY_BASE_BRANCH", "FACTORY_BROWSER_TOOL", "FACTORY_CATALOG", "FACTORY_CODEGEN", "FACTORY_CODE_PRS", "FACTORY_COMMANDS",
            "FACTORY_CONTAINER_ENGINE", "FACTORY_CONTAINER_USER", "FACTORY_CONTEXT_DIR", "FACTORY_CONTEXT_INJECT", "FACTORY_CONTEXT_SOURCE", "FACTORY_CONTRACTS",
            "FACTORY_DESIGNC_CORE", "FACTORY_DESIGNC_DIR", "FACTORY_FEATURES_TOKEN", "FACTORY_FILE_SIZE_MODE", "FACTORY_GATEWAY_CACHE_CONTROL", "FACTORY_GATEWAY_KEY", "FACTORY_GATEWAY_TIMEOUT_SEC",
            "FACTORY_GATEWAY_URL", "FACTORY_HEAVY_SLOTS", "FACTORY_HOLDOUT_RETRIES", "FACTORY_IDLE_HANDOFF_SECONDS", "FACTORY_INTEGRATION_TEST_CMD",
            "FACTORY_LINT_REPORT", "FACTORY_MAX_FILE_LINES", "FACTORY_MAX_FIX_ROUNDS", "FACTORY_MAX_PLANNER_ATTEMPTS", "FACTORY_MAX_TURNS", "FACTORY_MAX_VERIFY_ATTEMPTS",
            "FACTORY_MERGE_APPROVERS", "FACTORY_MERGE_ENFORCEMENT", "FACTORY_MODEL_FAMILY", "FACTORY_MODEL_FRONTIER", "FACTORY_MODEL_SMALL",
            "FACTORY_MODEL_STANDARD", "FACTORY_MUTATION_FULL_TIMEOUT_MIN", "FACTORY_NPMRC", "FACTORY_OTEL_CAPTURE_CONTENT", "FACTORY_P2P_AFFECTED", "FACTORY_PLAYWRIGHT_CLI",
            "FACTORY_POBSERVE_CMD", "FACTORY_POBSERVE_LOGS", "FACTORY_POLICY_DIR", "FACTORY_PROBE", "FACTORY_PROBE_TIMEOUT_MIN", "FACTORY_PROVIDER", "FACTORY_REGISTRY",
            "FACTORY_REVIEWER_GATEWAY_CACHE_CONTROL", "FACTORY_REVIEWER_GATEWAY_KEY", "FACTORY_REVIEWER_GATEWAY_TIMEOUT_SEC", "FACTORY_REVIEWER_GATEWAY_URL", "FACTORY_REVIEWER_MODEL_FAMILY",
            "FACTORY_REVIEWER_MODEL_FRONTIER", "FACTORY_REVIEWER_MODEL_SMALL", "FACTORY_REVIEWER_MODEL_STANDARD", "FACTORY_REVIEWER_PROVIDER",
            "FACTORY_REVIEWER_SAME_FAMILY", "FACTORY_REVIEWER_VERTEX_PROJECT", "FACTORY_REVIEWER_VERTEX_REGION", "FACTORY_ROUTER_MIN_CONFIDENCE",
            "FACTORY_ROUTER_URL", "FACTORY_ROUTING", "FACTORY_RUNNER_IMAGE", "FACTORY_SANDBOX", "FACTORY_SCREENSHOT_CMD", "FACTORY_SCREENSHOT_DIR",
            "FACTORY_SHELL", "FACTORY_STATE_DIR", "FACTORY_TOKEN_LINT_CMD", "FACTORY_TOOL_POLICY", "FACTORY_UI_CMD", "FACTORY_UI_HOLDOUT_CMD",
            "FACTORY_UI_MUTANTS_MAX", "FACTORY_UI_PREVIEW_CMD", "FACTORY_VERTEX_PROJECT", "FACTORY_VERTEX_REGION",
        }.Order(StringComparer.Ordinal),
    ];

    /// `*KEY*`, `*TOKEN*` or `*SECRET*` in the name (so ANTHROPIC_API_KEY and FACTORY_FEATURES_TOKEN too).
    public static bool IsSecret(string name)
    {
        var n = name.ToUpperInvariant();
        return n.Contains("KEY") || n.Contains("TOKEN") || n.Contains("SECRET");
    }

    public static string? ClosestName(string name)
    {
        var n = name.ToUpperInvariant();
        if (!n.StartsWith("FACTORY_") && !n.StartsWith("ANTHROPIC_")) n = "FACTORY_" + n;
        return Names.OrderBy(c => Distance(n, c)).ThenBy(c => c, StringComparer.Ordinal).FirstOrDefault();
    }

    /// null when `name=value` may be stored in the config file, else why not (with the way forward).
    public static string? Refusal(string name, string value)
    {
        if (IsSecret(name))
            return $"{name} is a secret and is never stored in the config file; add `export {name}=<value>` to ~/.profile";
        if (!Names.Contains(name))
            return $"unknown setting {name}" + (ClosestName(name) is { } c ? $"; did you mean {c}?" : "");
        if (Enums.TryGetValue(name, out var allowed) && !allowed.Contains(value))
            return $"{name} must be {string.Join("|", allowed)}, not '{value}'";
        if (name is "FACTORY_GATEWAY_TIMEOUT_SEC" or "FACTORY_REVIEWER_GATEWAY_TIMEOUT_SEC" && !(int.TryParse(value, out var secs) && secs > 0))
            return $"{name} must be a whole number of seconds above 0, not '{value}'";
        if (name == "FACTORY_MAX_FILE_LINES" && !(int.TryParse(value, out var fileLines) && fileLines > 0))
            return $"{name} must be a whole number of lines above 0, not '{value}'";
        if (name == "FACTORY_CONTAINER_ENGINE" && value is not ("podman" or "docker")) return "must be podman or docker";
        if (name == "FACTORY_CONTAINER_USER" && Factory.Harness.Sandbox.ContainerUsers.Problem(value) is { } userProblem) return userProblem;
        if (name == "FACTORY_SANDBOX" && SandboxProblem(value) is { } sandbox) return sandbox;
        if (name == "FACTORY_NPMRC" && value.Length > 0 && NpmFeedProblem(value) is { } npmrc) return npmrc;
        if (value.Length == 0) return $"{name} needs a value (factory-s2 config unset {name} removes it)";
        return null;
    }

    /// null for a usable FACTORY_NPMRC value (a readable file with no ${VAR} and only https registries), else the first reason. Where agent code can read is checked at run time.
    public static string? NpmFeedProblem(string value)
    {
        var problems = new Factory.Harness.Sandbox.NpmFeed(Factory.Harness.Sandbox.NpmFeed.Expand(value), []).Problems();
        return problems.Count == 0 ? null : problems[0];
    }

    /// null for a valid FACTORY_SANDBOX value (docker, or local alone as the explicit opt-in to host execution), else why not.
    public static string? SandboxProblem(string value)
    {
        try { Factory.Harness.Sandbox.FallbackSandboxFactory.Parse(value); return null; }
        catch (ArgumentException e) { return e.Message; }
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
