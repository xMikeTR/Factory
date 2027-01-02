using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Factory.Harness;

/// FACTORY_PROVIDER=claude-code: model calls go through the local `claude` CLI, so they run on the Claude subscription
/// (after `claude login`) instead of an API key. Each call is one `claude -p` process with the CLI's own tools off.
/// The factory's tools are offered to the model as text and it asks for them with a JSON reply
/// ({"tool_calls":[{"name":..,"arguments":{..}}]}); that is parsed back into FunctionCallContent, so the
/// function-invocation layer above runs them exactly as with any other provider. ANTHROPIC_API_KEY and
/// ANTHROPIC_AUTH_TOKEN are removed from the child's environment so a stray key cannot override the subscription.
public sealed class ClaudeCodeChatClient(string model, string command = "claude",
    Func<IReadOnlyList<string>, string, CancellationToken, Task<string>>? run = null) : IChatClient
{
    private const string ToolRules = "You can call these tools. To call one or more, reply with ONLY this JSON and nothing else: " +
        "{\"tool_calls\":[{\"name\":\"<tool>\",\"arguments\":{...}}]}. You will get the results in the next message. " +
        "Keep working through tool calls until the task is done: a reply without a tool call ends your turn, and nothing you say in prose does the work. " +
        "If one of the tools is how you declare you are finished (declare_done, submit_plan, submit_approach and the like), finish by calling it, not by saying so. " +
        "Use only that JSON form, also for the finishing tool: never XML tags such as <invoke>. " +
        "Answer in plain text only when no tools are offered or your instructions ask for a text answer. Never invent tool results.";

    /// ChatResponse.AdditionalProperties key set on a reply that looks like a tool call cut off before its end (the output limit).
    public const string TruncatedKey = "claude_code.truncated";

    /// ChatResponse.AdditionalProperties key (value: the first reply's text) set when the model's first reply looked like a tool call but could not be read,
    /// so the client asked once more. The ledger wrapper writes it as a model_text row with outcome "unreadable".
    public const string UnreadableKey = "claude_code.unreadable_reply";

    private readonly Func<IReadOnlyList<string>, string, CancellationToken, Task<string>> _run = run ?? ((args, stdin, ct) => RunProcess(command, args, stdin, ct));
    private int _seq;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var tools = (options?.Tools ?? []).OfType<AIFunctionDeclaration>().ToList();
        var history = messages.ToList();
        var (response, reply) = await CallOnceAsync(history, options, tools, cancellationToken);
        if (tools.Count == 0 || HasCalls(response) || response.AdditionalProperties?.ContainsKey(TruncatedKey) == true || !LooksUnreadable(reply, tools)) return response;

        // The reply tried to call a tool and could not be read: one corrective retry, then whatever comes back stands.
        history.Add(new ChatMessage(ChatRole.Assistant, reply));
        history.Add(new ChatMessage(ChatRole.User, "Your last reply could not be read as a tool call, so nothing was run. Reply again with ONLY this JSON and nothing else: " +
            "{\"tool_calls\":[{\"name\":\"<tool>\",\"arguments\":{...}}]}. Use only these tool names: " + string.Join(", ", tools.Select(t => t.Name)) + ". Do not use XML tags such as <invoke>, also for the finishing tool."));
        var (second, _) = await CallOnceAsync(history, options, tools, cancellationToken);
        if (response.Usage is { } first)
        {
            if (second.Usage is { } u) first.Add(u);
            second.Usage = first;
        }
        (second.AdditionalProperties ??= new AdditionalPropertiesDictionary())[UnreadableKey] = reply;
        return second;
    }

    private static bool HasCalls(ChatResponse r) => r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any();

    private async Task<(ChatResponse Response, string Reply)> CallOnceAsync(IReadOnlyList<ChatMessage> messages, ChatOptions? options, IReadOnlyList<AIFunctionDeclaration> tools, CancellationToken cancellationToken)
    {
        var (system, transcript) = ToPrompt(options?.Instructions, messages, tools);
        var args = new List<string> { "-p", "--output-format", "json", "--tools", "", "--no-session-persistence", "--strict-mcp-config", "--safe-mode" };
        var m = options?.ModelId ?? model;
        if (!string.IsNullOrEmpty(m)) { args.Add("--model"); args.Add(m); }
        if (system.Length > 0) { args.Add("--system-prompt"); args.Add(system); }

        string stdout;
        try { stdout = await _run(args, transcript, cancellationToken); }
        catch (InvalidOperationException e) when (UnknownFlag(e.Message) is { } flag)
        {
            throw new InvalidOperationException($"this claude CLI does not know {flag}, which the Factory passes to keep your own MCP servers, plugins and CLAUDE.md out of every call; update Claude Code (`claude update`). Original error: {e.Message}", e);
        }
        JsonNode? j;
        try { j = JsonNode.Parse(stdout); } catch (JsonException) { throw new InvalidOperationException("claude printed something that is not JSON: " + Trim(stdout)); }
        if (j?["is_error"]?.GetValue<bool>() == true)
        {
            var result = j["result"]?.ToString();
            var said = "claude reported an error: " + Trim(result ?? stdout);
            if (ModelUsageLimitException.TryRead(result, out var resets)) throw new ModelUsageLimitException(said, resets);
            throw new InvalidOperationException(said);
        }

        var seq = Interlocked.Increment(ref _seq);
        var reply = j?["result"]?.ToString() ?? "";
        var contents = FromReply(reply, tools, seq);
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)) { ModelId = m };
        var stop = j?["stop_reason"]?.ToString();
        if (tools.Count > 0 && !contents.OfType<FunctionCallContent>().Any() && (stop == "max_tokens" || LooksCutOff(reply)))
            response.AdditionalProperties = new AdditionalPropertiesDictionary { [TruncatedKey] = true };
        if (j?["usage"] is JsonObject u)
        {
            long In(string k) => u[k]?.GetValue<long>() ?? 0;
            var input = In("input_tokens") + In("cache_creation_input_tokens") + In("cache_read_input_tokens");
            response.Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = In("output_tokens"), TotalTokenCount = input + In("output_tokens"),
                CachedInputTokenCount = In("cache_read_input_tokens"),
                AdditionalCounts = new AdditionalPropertiesDictionary<long> { [TurnUsage.CacheWriteCount] = In("cache_creation_input_tokens") } };
        }
        return (response, reply);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var u in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return u;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("claude-code", null, model)
        : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    /// The system string (instructions, system messages, tool list) and the plain transcript sent on stdin.
    public static (string System, string Transcript) ToPrompt(string? instructions, IEnumerable<ChatMessage> messages, IReadOnlyList<AIFunctionDeclaration> tools)
    {
        var sys = new StringBuilder(instructions ?? "");
        var t = new StringBuilder();
        var names = new Dictionary<string, string>();
        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System) { if (sys.Length > 0) sys.Append("\n\n"); sys.Append(msg.Text); continue; }
            foreach (var c in msg.Contents)
                switch (c)
                {
                    case FunctionCallContent f:
                        names[f.CallId] = f.Name;
                        t.Append("Assistant: ").Append(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["name"] = f.Name,
                            ["arguments"] = JsonSerializer.SerializeToNode(f.Arguments ?? new Dictionary<string, object?>()) }) }.ToJsonString()).Append("\n\n"); break;
                    case FunctionResultContent r:
                        t.Append("Tool result (").Append(names.GetValueOrDefault(r.CallId, "tool")).Append("): ")
                            .Append(r.Result is string s ? s : JsonSerializer.Serialize(r.Result)).Append("\n\n"); break;
                    case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                        t.Append(msg.Role == ChatRole.Assistant ? "Assistant: " : "User: ").Append(tc.Text).Append("\n\n"); break;
                }
        }
        if (tools.Count > 0)
        {
            if (sys.Length > 0) sys.Append("\n\n");
            sys.Append(ToolRules).Append("\n\nTools:\n");
            foreach (var f in tools) sys.Append("- ").Append(f.Name).Append(": ").Append(f.Description).Append("\n  parameters (JSON Schema): ").Append(f.JsonSchema.GetRawText()).Append('\n');
        }
        return (sys.ToString(), t.ToString().TrimEnd());
    }

    /// A reply that is a {"tool_calls":[..]} object with known tool names becomes function calls; anything else is text.
    public static List<AIContent> FromReply(string text, IReadOnlyList<AIFunctionDeclaration> tools, int seq = 0)
    {
        if (tools.Count > 0 && FindToolCalls(text) is { } calls)
        {
            var known = tools.Select(t => t.Name).ToHashSet();
            var list = new List<AIContent>();
            var n = 0;
            foreach (var c in calls)
            {
                var name = c?["name"]?.GetValue<string>();
                if (name is null || !known.Contains(name)) continue;
                var args = c?["arguments"] is JsonObject o ? o.Deserialize<Dictionary<string, object?>>() : new();
                list.Add(new FunctionCallContent($"call_cc{seq}_{n++}", name, args));
            }
            if (list.Count > 0) return list;
        }
        if (tools.Count > 0 && ClaudeCodeXmlCalls.Parse(text, tools) is { Kind: ClaudeCodeXmlCalls.Kind.Calls } xml)
            return xml.Calls.Select((c, n) => (AIContent)new FunctionCallContent($"call_cc{seq}_{n}", c.Name, c.Args)).ToList();
        return [new TextContent(text)];
    }

    /// True when the text starts a tool_calls object that never closes: the reply was cut off, not prose.
    public static bool LooksCutOff(string text)
    {
        var cut = ClaudeCodeXmlCalls.Parse(text, null) is { Kind: ClaudeCodeXmlCalls.Kind.CutOff };
        foreach (var i in CallStarts(text))
        {
            if (Close(text, i) >= 0) return false;
            cut = true;
        }
        return cut;
    }

    /// True when a reply that gave no usable call still tried to make one: a {"tool_calls"..} object that is not readable or names no offered tool,
    /// or XML-style calls that are malformed, name an unknown tool or sit in the middle of prose. Calls quoted inside a ``` fence and plain prose are not attempts.
    public static bool LooksUnreadable(string text, IReadOnlyList<AIFunctionDeclaration> tools) =>
        !LooksCutOff(text) && (CallStarts(text).Any() || ClaudeCodeXmlCalls.Parse(text, tools) is { Kind: ClaudeCodeXmlCalls.Kind.Unreadable });

    /// The first {"tool_calls":[..]} object anywhere in the text (bare, after prose, or inside a ```json fence).
    /// Only a '{' directly followed by the "tool_calls" key is tried, so prose braces and stray quotes before it
    /// do not matter and the scan stays linear in the common case.
    private static JsonArray? FindToolCalls(string text)
    {
        foreach (var i in CallStarts(text))
        {
            var end = Close(text, i);
            if (end < 0) continue;
            try { if (JsonNode.Parse(text[i..(end + 1)]) is JsonObject o && o["tool_calls"] is JsonArray a) return a; } catch (JsonException) { /* not JSON, keep scanning */ }
        }
        return null;
    }

    private static IEnumerable<int> CallStarts(string text)
    {
        for (var at = text.IndexOf("\"tool_calls\"", StringComparison.Ordinal); at >= 0; at = text.IndexOf("\"tool_calls\"", at + 1, StringComparison.Ordinal))
        {
            var k = at - 1;
            while (k >= 0 && char.IsWhiteSpace(text[k])) k--;
            if (k >= 0 && text[k] == '{') yield return k;
        }
    }

    /// Index of the '}' that closes the object opened at `start`, or -1 when it never closes.
    private static int Close(string text, int start)
    {
        int depth = 0; var inStr = false;
        for (var k = start; k < text.Length; k++)
        {
            var ch = text[k];
            if (inStr) { if (ch == '\\') k++; else if (ch == '"') inStr = false; }
            else if (ch == '"') inStr = true;
            else if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return k;
        }
        return -1;
    }

    /// The flag an "unknown option" error from the CLI names, when it is one of the isolation flags the Factory adds.
    private static string? UnknownFlag(string message) =>
        message.Contains("unknown option", StringComparison.OrdinalIgnoreCase) || message.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
            ? new[] { "--safe-mode", "--strict-mcp-config" }.FirstOrDefault(message.Contains) : null;

    private static string Trim(string s) => s.Length > 400 ? s[..400] + "…" : s;

    /// Linux error numbers Process.Start reports in a Win32Exception.
    private const int NoSuchFile = 2, TextFileBusy = 26;

    /// Starts the CLI. "Text file busy" is retried a few times: an executable that was just written (a test's fake `claude`, or a
    /// CLI mid-update) cannot be run while another process's fork still holds a handle open for writing to it, for a moment.
    /// Only a missing file is reported as a missing CLI; any other start failure keeps what the OS said.
    private static async Task<Process> StartAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return Process.Start(psi)!; }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == TextFileBusy && attempt < 5) { await Task.Delay(50 * attempt, ct); }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == NoSuchFile)
            { throw new InvalidOperationException("the claude CLI was not found; install Claude Code and run `claude login`", e); }
            catch (System.ComponentModel.Win32Exception e) { throw new InvalidOperationException($"the claude CLI could not be started: {e.Message}", e); }
        }
    }

    private static async Task<string> RunProcess(string command, IReadOnlyList<string> args, string stdin, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Remove("ANTHROPIC_API_KEY");
        psi.Environment.Remove("ANTHROPIC_AUTH_TOKEN");
        using (var p = await StartAsync(psi, ct))
        {
            using var reg = ct.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
            var err = p.StandardError.ReadToEndAsync(ct);
            await p.StandardInput.WriteAsync(stdin); p.StandardInput.Close();
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
            {
                // Nothing on stdout: the CLI may have said the usage limit on stderr instead of as a JSON result.
                var said = $"claude exited {p.ExitCode}: {Trim(await err)}";
                throw ModelUsageLimitException.TryRead((await err).Trim(), out var resets) ? new ModelUsageLimitException(said, resets) : new InvalidOperationException(said);
            }
            return output; // a non-zero exit with a JSON result on stdout is read as the result (is_error and all)
        }
    }
}
