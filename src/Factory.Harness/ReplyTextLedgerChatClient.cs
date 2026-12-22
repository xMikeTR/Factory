using Factory.Core;
using Microsoft.Extensions.AI;

namespace Factory.Harness;

/// For FACTORY_PROVIDER=claude-code: when a model call was offered tools and came back without calling one, the start of
/// what it said goes on the ledger (a `model_text` row), so a stalled turn shows what the model answered instead.
/// The reply is cut at 500 characters. A reply that looks cut off by the output limit has outcome "truncated". A first reply that tried to call a tool but could not be read (the client then asks once more)
/// is logged with outcome "unreadable" and `retried`/`recovered` in the payload.
public sealed class ReplyTextLedgerChatClient(IChatClient inner, ILedger ledger, AgentScope scope, ModelTier tier) : DelegatingChatClient(inner)
{
    public const int MaxChars = 500;

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        if ((options?.Tools?.Count ?? 0) > 0 && response.AdditionalProperties?.GetValueOrDefault(ClaudeCodeChatClient.UnreadableKey) is string first)
            await ledger.AppendAsync(new LedgerEvent(scope.RunId, "S2", scope.Role, LedgerKinds.ModelText,
                TaskId: scope.TaskId, TeamId: scope.TeamId, Outcome: "unreadable", Model: tier.ToString(),
                Payload: System.Text.Json.JsonSerializer.Serialize(new { chars = first.Length, reply = first.Length <= MaxChars ? first : first[..MaxChars] + "…", truncated = false,
                    retried = true, recovered = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any() })), cancellationToken);
        if ((options?.Tools?.Count ?? 0) > 0 && !response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any())
        {
            var text = response.Text ?? "";
            var truncated = response.AdditionalProperties?.ContainsKey(ClaudeCodeChatClient.TruncatedKey) == true;
            await ledger.AppendAsync(new LedgerEvent(scope.RunId, "S2", scope.Role, LedgerKinds.ModelText,
                TaskId: scope.TaskId, TeamId: scope.TeamId, Outcome: truncated ? "truncated" : "no_tool_calls", Model: tier.ToString(),
                Payload: System.Text.Json.JsonSerializer.Serialize(new { chars = text.Length, reply = text.Length <= MaxChars ? text : text[..MaxChars] + "…", truncated })), cancellationToken);
        }
        return response;
    }

    /// The claude-code client answers a streaming call with one buffered reply, so streaming goes through the same path and is logged too.
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var u in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return u;
    }
}
