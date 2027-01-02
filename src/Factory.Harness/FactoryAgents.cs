using System.ClientModel;
using Anthropic;
using System.Text.Json;
using Factory.Harness.Telemetry;
using Factory.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Factory.Harness;

/// Which wire protocol the gateway speaks. FACTORY_PROVIDER = openai (default) | anthropic | vertex | claude-code.
/// `claude-code` runs the local `claude` CLI on your Claude subscription (`claude login`): no key, no gateway.
/// `vertex` is Claude on Google Vertex AI with Application Default Credentials: no key, no gateway.
public enum ModelProvider { Anthropic, OpenAICompatible, Vertex, ClaudeCode }

/// Agents never call a provider directly: Vertex with Application Default Credentials (Claude via the
/// Anthropic client, others over Vertex's OpenAI-compatible endpoint), the native Anthropic client, or
/// an OpenAI-compatible gateway. Model names are config (FACTORY_MODEL_* or catalog/models.yaml),
/// so routing changes are config, not code. A null Endpoint is the provider's public endpoint.
/// CacheControl (FACTORY_GATEWAY_CACHE_CONTROL = auto | on | off) puts Anthropic's cache breakpoints on the
/// OpenAI-compatible wire. Null (auto, the default) sends them to a model whose name says Claude, which caches only
/// where asked; other models (Gemini, OpenAI) cache the prefix themselves. The Anthropic client always sends them.
public sealed record GatewayOptions(ModelProvider Provider, Uri? Endpoint, string ApiKey, string FrontierModel, string StandardModel, string SmallModel,
    bool? CacheControl = null, string? VertexProject = null, string? VertexRegion = null, TimeSpan? Timeout = null)
{
    /// Anthropic requires max_tokens on every request; the IChatClient default is too small for a whole file.
    public const int AnthropicMaxOutputTokens = 16_000;

    public static GatewayOptions FromEnvironment() =>
        FromEnvironment(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? ""));

    public static GatewayOptions FromEnvironment(IReadOnlyDictionary<string, string> env)
    {
        string? Get(string name) => env.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
        var provider = Get("FACTORY_PROVIDER") switch
        {
            null or "openai" => ModelProvider.OpenAICompatible,
            "anthropic" => ModelProvider.Anthropic,
            "vertex" => ModelProvider.Vertex,
            "claude-code" => ModelProvider.ClaudeCode,
            var other => throw new FactoryRejectedException("FACTORY_PROVIDER is invalid", [$"'{other}' is not openai|anthropic|vertex|claude-code"]),
        };
        var vertex = provider == ModelProvider.Vertex;
        var anthropic = provider != ModelProvider.OpenAICompatible; // Claude model ids and defaults on both Claude providers
        var project = vertex ? Get("FACTORY_VERTEX_PROJECT") ?? Get("GOOGLE_CLOUD_PROJECT")
            ?? throw new FactoryRejectedException("no Vertex project", ["set FACTORY_VERTEX_PROJECT or GOOGLE_CLOUD_PROJECT"]) : null;
        var region = vertex ? Get("FACTORY_VERTEX_REGION") ?? Get("CLOUD_ML_REGION") ?? "global" : null;
        var key = vertex || provider == ModelProvider.ClaudeCode ? "" : Get("FACTORY_GATEWAY_KEY") ?? (anthropic ? Get("ANTHROPIC_API_KEY") : null)
            ?? throw new FactoryRejectedException("no gateway key",
                [anthropic ? "set FACTORY_GATEWAY_KEY or ANTHROPIC_API_KEY" : "set FACTORY_GATEWAY_KEY"]);
        var url = vertex ? null : Get("FACTORY_GATEWAY_URL") ?? (anthropic ? null : "http://localhost:4000/v1");
        var cacheControl = Get("FACTORY_GATEWAY_CACHE_CONTROL") switch
        {
            null or "auto" => (bool?)null,
            "off" => false,
            "on" => true,
            var other => throw new FactoryRejectedException("FACTORY_GATEWAY_CACHE_CONTROL is invalid", [$"'{other}' is not auto|on|off"]),
        };
        // FACTORY_GATEWAY_TIMEOUT_SEC: per-call network timeout on the OpenAI-compatible wire; unset keeps the SDK's 100 s.
        // Slow local models (Ollama on CPU) need more than that for a large prompt.
        TimeSpan? timeout = Get("FACTORY_GATEWAY_TIMEOUT_SEC") switch
        {
            null => null,
            var s when int.TryParse(s, out var n) && n > 0 => TimeSpan.FromSeconds(n),
            var other => throw new FactoryRejectedException("FACTORY_GATEWAY_TIMEOUT_SEC is invalid", [$"'{other}' is not a whole number of seconds above 0"]),
        };
        return new(provider, url is null ? null : new Uri(url), key,
            Get("FACTORY_MODEL_FRONTIER") ?? (anthropic ? "claude-opus-5-5" : "frontier"),
            Get("FACTORY_MODEL_STANDARD") ?? (anthropic ? "claude-sonnet-5-5" : "standard"),
            Get("FACTORY_MODEL_SMALL") ?? (anthropic ? "claude-haiku-4-5" : "small"), cacheControl, project, region, timeout);
    }

    public string ModelFor(ModelTier tier) =>
        tier.IsFrontier ? FrontierModel : tier.IsStandard ? StandardModel : SmallModel;

    public IChatClient ChatClientFor(ModelTier tier) => Provider switch
    {
        ModelProvider.Anthropic => new AnthropicClient
        {
            ApiKey = ApiKey,
            BaseUrl = Endpoint?.ToString() ?? "https://api.anthropic.com",
        }.AsIChatClient(ModelFor(tier), AnthropicMaxOutputTokens).AsBuilder().Use(inner => new PromptCachingChatClient(inner)).Build(),
        // Application Default Credentials (gcloud auth application-default login, or the VM's service account).
        // Claude models use Anthropic's Vertex client; any other model id (Gemini, Model Garden) goes through Vertex's
        // OpenAI-compatible endpoint, so the reviewer can be another family on the same login.
        ModelProvider.ClaudeCode => new ClaudeCodeChatClient(ModelFor(tier)),
        ModelProvider.Vertex when VertexAuthPolicy.IsClaude(ModelFor(tier)) => VertexClaudeClient(ModelFor(tier)),
        ModelProvider.Vertex => VertexOpenAIClient(ModelFor(tier)),
        ModelProvider.OpenAICompatible => new OpenAIClient(new ApiKeyCredential(ApiKey), OpenAIOptions(ModelFor(tier)))
            .GetChatClient(ModelFor(tier)).AsIChatClient().AsBuilder().Use(inner => new OpenAIPromptCacheKeyChatClient(inner)).Build(),
        _ => throw new InvalidOperationException($"unsupported model provider: {Provider}"),
    };

    /// The client for a catalog row, by its protocol. Catalog routing calls Vertex directly with ADC (decision D1).
    public IChatClient ChatClientFor(ModelEntry entry) =>
        Provider != ModelProvider.Vertex
            ? throw new FactoryRejectedException("FACTORY_ROUTING=catalog needs Vertex", ["set FACTORY_PROVIDER=vertex and FACTORY_VERTEX_PROJECT (catalog routing calls Vertex directly with ADC)"])
            : entry.Protocol.IsAnthropicVertex ? VertexClaudeClient(entry.ModelName) : VertexOpenAIClient(entry.ModelName);

    private IChatClient VertexClaudeClient(string model) =>
        new Anthropic.Vertex.AnthropicVertexClient(new Anthropic.Vertex.AnthropicVertexCredentials(VertexRegion ?? "global", VertexProject
                ?? throw new FactoryRejectedException("no Vertex project", ["set FACTORY_VERTEX_PROJECT or GOOGLE_CLOUD_PROJECT"])))
            .AsIChatClient(model, AnthropicMaxOutputTokens).AsBuilder().Use(inner => new PromptCachingChatClient(inner)).Build();

    private IChatClient VertexOpenAIClient(string model)
    {
        var o = new OpenAIClientOptions { Endpoint = VertexAuthPolicy.OpenAIEndpoint(
            VertexProject ?? throw new FactoryRejectedException("no Vertex project", ["set FACTORY_VERTEX_PROJECT or GOOGLE_CLOUD_PROJECT"]), VertexRegion ?? "global") };
        o.AddPolicy(new VertexAuthPolicy(), System.ClientModel.Primitives.PipelinePosition.PerCall);
        // the key is a placeholder: the policy replaces the Authorization header with the ADC token
        return new OpenAIClient(new ApiKeyCredential("adc"), o).GetChatClient(model).AsIChatClient().AsBuilder()
            .Use(inner => new OpenAIPromptCacheKeyChatClient(inner)).Build();
    }

    private OpenAIClientOptions OpenAIOptions(string model)
    {
        var o = new OpenAIClientOptions { Endpoint = Endpoint ?? new Uri("http://localhost:4000/v1") };
        if (Timeout is { } timeout) o.NetworkTimeout = timeout;
        if (CacheControl ?? model.Contains("claude", StringComparison.OrdinalIgnoreCase)) o.AddPolicy(new OpenAICacheControlPolicy(), System.ClientModel.Primitives.PipelinePosition.PerCall);
        return o;
    }

    // A record prints every member; the key must never reach a log, ledger row or trace.
    private bool PrintMembers(System.Text.StringBuilder b)
    {
        b.Append($"Provider = {Provider}, Endpoint = {Endpoint?.ToString() ?? "(default)"}, ApiKey = <redacted>, VertexProject = {VertexProject}, VertexRegion = {VertexRegion}, ");
        b.Append($"FrontierModel = {FrontierModel}, StandardModel = {StandardModel}, SmallModel = {SmallModel}, CacheControl = {CacheControl}, Timeout = {Timeout}");
        return true;
    }
}

/// Identity of one agent turn, stamped on every ledger row the middleware writes.
public sealed record AgentScope(string RunId, string Role, string? TeamId = null, string? TaskId = null);

/// The Factory.Harness entry point: every System 2 agent is built here, so every agent gets the
/// gateway client, the role's tool policy, and ledger rows for each tool call.
/// The chat client per tier is a seam: production goes through the gateway, tests script the model.
/// Every model call is a gen_ai span on FactoryTelemetry.Source, nested under the task span;
/// prompts and replies go on it only when `captureContent` is set.
public sealed class FactoryAgents(Func<string, ModelTier, IChatClient> chatFor, IToolPolicy policy, ILedger ledger, bool captureContent = false)
{
    public FactoryAgents(ModelGateways gateways, IToolPolicy policy, ILedger ledger, bool captureContent = false)
        : this(gateways.ChatClientFor, policy, ledger, captureContent) { }

    /// One model pool for every role (tests, single-provider setups).
    public FactoryAgents(Func<ModelTier, IChatClient> chatFor, IToolPolicy policy, ILedger ledger, bool captureContent = false)
        : this((_, tier) => chatFor(tier), policy, ledger, captureContent) { }

    public FactoryAgents(GatewayOptions gateway, IToolPolicy policy, ILedger ledger, bool captureContent = false)
        : this(gateway.ChatClientFor, policy, ledger, captureContent) { }

    /// The tool policy every agent here is governed by: run_started records what it loaded.
    public IToolPolicy Policy => policy;

    private Routing.RouteTable? _routes;
    private Func<ModelEntry, IChatClient>? _routedClient;

    /// Turns on catalog routing (FACTORY_ROUTING=catalog): an agent whose (task, role) was routed calls the model its
    /// ladder names for the turn's tier, built by `clientFor`. Other agents keep the env-var models.
    public void UseRouting(Routing.RouteTable routes, Func<ModelEntry, IChatClient> clientFor)
    {
        _routes = routes;
        _routedClient = clientFor;
    }

    private ModelEntry? RoutedEntry(string role, ModelTier tier, string? taskId) =>
        taskId is not null && _routes?.Find(taskId, role) is { } ladder && ladder.TryGetValue(tier, out var entry) ? entry : null;

    private IChatClient ClientFor(string role, ModelTier tier, string? taskId) =>
        RoutedEntry(role, tier, taskId) is { } entry ? _routedClient!(entry) : chatFor(role, tier);

    /// The model a role's tier calls, as its client names it (null when the client does not say): turn rows carry it
    /// so designc can show which model spent what. A routed task's turns carry the catalog id.
    public string? ModelIdFor(string role, ModelTier tier, string? taskId = null) =>
        RoutedEntry(role, tier, taskId)?.Id ?? chatFor(role, tier).GetService<ChatClientMetadata>()?.DefaultModelId;

    /// Tool results older than this many are replaced by stubs in what the model sees.
    public const int KeepRecentToolResults = 5;

    /// How many results are elided at once, so the prompt prefix holds still between elisions (prompt caching).
    /// Tool results are all kept while together under this many characters (about 20k tokens).
    public const int HoldResultChars = 80_000;
    public const int ElideBatch = 5;

    public AIAgent Create(AgentScope scope, ModelTier tier, string instructions, IList<AITool> tools, TurnBudget? budget = null, int keepRecentResults = KeepRecentToolResults)
    {
        var inner0 = ClientFor(scope.Role, tier, scope.TaskId);
        var chatBuilder = inner0.AsBuilder();
        if (inner0.GetService<ChatClientMetadata>()?.ProviderName == "claude-code")
            chatBuilder = chatBuilder.Use(inner => new ReplyTextLedgerChatClient(inner, ledger, scope, tier));
        var chat = chatBuilder
            .Use(inner => new TrimmingChatClient(inner, keepRecentResults, ElideBatch, HoldResultChars))
            .Use(inner => new PromptCacheKeyChatClient(inner, PromptCacheKey.For(scope)))
            .UseOpenTelemetry(sourceName: FactoryTelemetry.SourceName, configure: o => o.EnableSensitiveData = captureContent)
            .Build();

        AIAgent agent = new ChatClientAgent(chat, instructions: instructions, name: scope.Role, tools: tools);
        var refusals = new Dictionary<string, int>();

        // AGT governs through `policy` (AcsToolPolicy) inside this middleware, so its decisions are
        // ledgered with ours; AGT's own MAF extension (preview) is deliberately not used.
        return agent.AsBuilder()
            .Use((a, context, next, ct) => GovernedToolCallAsync(scope, tier, budget, refusals, context, next, ct))
            .Build();
    }

    /// Runs before every tool call of every agent. The governance seam: the policy decides, the
    /// ledger records the decision, and a denied call never reaches the tool.
    private async ValueTask<object?> GovernedToolCallAsync(
        AgentScope scope, ModelTier tier, TurnBudget? budget, Dictionary<string, int> refusals,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken ct)
    {
        var name = context.Function.Name;
        var args = context.Arguments.ToDictionary(kv => kv.Key, kv => kv.Value);
        var decision = policy.Evaluate(scope.Role, name, args);
        if (!decision.Allowed)
        {
            await LogToolCallAsync(scope, tier, name, args, "denied", decision.Reason, ct, policyRef: decision.PolicyForLedger);
            if (await RefusedAsync(scope, tier, budget, refusals, name, args, ct)) context.Terminate = true;
            return $"DENIED by policy: {decision.Reason}. This tool is not available to you; do not retry it.";
        }

        if (budget is not null && !budget.TryAdmit(name))
        {
            context.Terminate = true;
            if (budget.RefusalsExhausted)
            {
                await LogToolCallAsync(scope, tier, name, args, "refusal_capped", "turn refusal limit reached", ct);
                return "DENIED: this turn's limit of refused calls is reached. The turn is over.";
            }
            if (budget.RepeatsExhausted || budget.ExemptExhausted)
            {
                var which = budget.RepeatsExhausted ? "repeat_capped" : "exempt_capped";
                await LogToolCallAsync(scope, tier, name, args, which, "turn ended by the bound on free calls", ct);
                return "DENIED: this turn's bound on repeated checks is reached. The turn is over.";
            }
            await LogToolCallAsync(scope, tier, name, args, "capped", "turn tool-call limit reached", ct);
            return "DENIED: this turn's tool-call limit is reached. The turn is over.";
        }

        // A deliberate exception to "ledger records never block" (PR #132 covered preview, replay, features
        // and parity, not agent tool calls): an action that cannot be recorded does not happen. Nothing is
        // counted at admit (TurnBudget counts in Completed), so the budget needs no undo here.
        var callId = Guid.NewGuid().ToString("N");
        try { await LogToolDecisionAsync(scope, tier, callId, name, args, decision, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            context.Terminate = true;
            return "DENIED: the ledger could not record this call, so it was not run. The turn is over.";
        }

        // The tool itself can still refuse (a path outside the role's writes, a protected path, a
        // command off the allow-list); that is a denial too and is ledgered as one.
        object? result;
        try { result = await next(context, ct); }
        catch (Exception e)
        {
            budget?.Completed(name); // a call that blew up still ran
            try { await LogToolCallAsync(scope, tier, name, args, "failed", e.GetType().Name, CancellationToken.None, callId: callId, policyRef: decision.PolicyForLedger); }
            catch { /* never mask the original exception */ }
            throw;
        }
        var text = result switch { string str => str, JsonElement { ValueKind: JsonValueKind.String } j => j.GetString(), _ => null };
        var refused = text is not null && text.StartsWith("DENIED", StringComparison.Ordinal);
        if (refused)
        {
            await LogToolCallAsync(scope, tier, name, args, "denied", text, ct, callId: callId, policyRef: decision.PolicyForLedger);
            if (await RefusedAsync(scope, tier, budget, refusals, name, args, ct)) context.Terminate = true;
        }
        else
        {
            refusals.Clear();
            await LogToolCallAsync(scope, tier, name, args, "allowed", decision.Reason, ct, answer: AnswerOf(name, text), callId: callId, policyRef: decision.PolicyForLedger);
        }

        if (!refused && budget?.Completed(name) is { } note)
            result = text is not null ? text + note : result;
        if (budget?.Exhausted == true || budget?.IdleHandoff == true) context.Terminate = true;
        if (!refused && budget is { RepeatsExhausted: true } or { ExemptExhausted: true })
        {
            context.Terminate = true;
            await LogToolCallAsync(scope, tier, name, args, budget.RepeatsExhausted ? "repeat_capped" : "exempt_capped", "turn ended by the bound on free calls", ct);
        }
        return result;
    }

    /// Counts a refusal. True when the turn must end: the same call refused again and again, or too many refusals in the
    /// turn (ledgered as `refusal_capped`, distinct from the tool-call cap).
    private async ValueTask<bool> RefusedAsync(AgentScope scope, ModelTier tier, TurnBudget? budget, Dictionary<string, int> refusals, string name, Dictionary<string, object?> args, CancellationToken ct)
    {
        var repeated = RefusedAgain(refusals, name, args);
        var spent = budget?.Refused() == true;
        if (spent) await LogToolCallAsync(scope, tier, name, args, "refusal_capped", "turn refusal limit reached", ct);
        return repeated || spent;
    }

    /// The same call refused this many times in a row ends the turn: the agent is not learning from the refusal.
    public const int RepeatRefusalCap = 3;

    private static bool RefusedAgain(Dictionary<string, int> refusals, string tool, Dictionary<string, object?> args)
    {
        var key = tool + "|" + string.Join(",", args.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        refusals[key] = refusals.GetValueOrDefault(key) + 1;
        return refusals[key] >= RepeatRefusalCap;
    }

    private ValueTask LogToolCallAsync(AgentScope scope, ModelTier tier, string tool, Dictionary<string, object?> args, string outcome, string? reason, CancellationToken ct, string? answer = null, string? callId = null, object? policyRef = null)
    {
        var payload = new Dictionary<string, object?> { ["tool"] = tool, ["args"] = Summarise(args), ["args_sha256"] = CanonicalArgs.Sha256(args), ["reason"] = reason };
        if (callId is not null) payload["call_id"] = callId;
        if (answer is not null) payload["answer"] = answer;
        if (policyRef is not null) payload["policy"] = policyRef;
        return ledger.AppendAsync(new LedgerEvent(scope.RunId, "S2", scope.Role, LedgerKinds.ToolCall,
            TaskId: scope.TaskId, TeamId: scope.TeamId, Outcome: outcome, Model: tier.ToString(),
            Payload: JsonSerializer.Serialize(payload)), ct);
    }

    private ValueTask LogToolDecisionAsync(AgentScope scope, ModelTier tier, string callId, string tool, Dictionary<string, object?> args, PolicyDecision decision, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?> { ["call_id"] = callId, ["tool"] = tool, ["args"] = Summarise(args), ["args_sha256"] = CanonicalArgs.Sha256(args), ["reason"] = decision.Reason };
        if (decision.PolicyForLedger is { } p) payload["policy"] = p;
        return ledger.AppendAsync(new LedgerEvent(scope.RunId, "S2", scope.Role, LedgerKinds.ToolDecision,
            TaskId: scope.TaskId, TeamId: scope.TeamId, Outcome: "allowed", Model: tier.ToString(),
            Payload: JsonSerializer.Serialize(payload)), ct);
    }

    /// What a check answered, kept so a loop can be diagnosed from the ledger: the first lines only, never a whole file.
    public const int AnswerChars = 600;

    private static string? AnswerOf(string tool, string? text) =>
        tool == "check_quality" && text is not null ? (text.Length <= AnswerChars ? text : text[..AnswerChars] + $"…({text.Length} chars)") : null;

    // Tool arguments can be whole files; the ledger keeps the shape, not the content.
    private static Dictionary<string, string> Summarise(Dictionary<string, object?> args) =>
        args.ToDictionary(kv => kv.Key, kv =>
        {
            var s = kv.Value?.ToString() ?? "";
            return s.Length <= 200 ? s : $"<{s.Length} chars>";
        });
}
