using System.Text;
using System.Text.RegularExpressions;
using Factory.Harness;
using Microsoft.Extensions.AI;

namespace Factory.Integration.Tests.Support;

/// A scripted model for runs whose teams work in parallel: each task id (T-001 ...) has its own queue, so the order the teams
/// interleave in does not matter. Calls with no task id in them are the planner's. A step can be the usage limit.
public sealed class TaskAwareModel : IChatClient
{
    public const string ResetsText = "resets 6:30pm (Europe/Lisbon)";
    /// A step that says the account's usage limit is reached instead of answering.
    public static readonly ChatResponse Limit = new(new ChatMessage(ChatRole.Assistant, "<usage limit>"));

    private readonly Queue<ChatResponse> _planner = new();
    private readonly Dictionary<string, Queue<ChatResponse>> _tasks = [];
    private readonly List<string> _calls = [];

    /// The task id of each call so far ("planner" for the planner's), in order.
    public IReadOnlyList<string> Calls { get { lock (_calls) return _calls.ToList(); } }
    public int CallsFor(string task) => Calls.Count(c => c == task);

    public TaskAwareModel Planner(params ChatResponse[] steps) { lock (_planner) foreach (var s in steps) _planner.Enqueue(s); return this; }

    public TaskAwareModel ForTask(string id, params ChatResponse[] steps)
    {
        lock (_tasks)
        {
            if (!_tasks.TryGetValue(id, out var q)) _tasks[id] = q = new();
            foreach (var s in steps) q.Enqueue(s);
        }
        return this;
    }

    /// The steps still unplayed, per task.
    public int Left(string id) { lock (_tasks) return _tasks.TryGetValue(id, out var q) ? q.Count : 0; }

    private static readonly Regex TaskId = new(@"\bT-\d{3}\b", RegexOptions.Compiled);

    private static string TaskOf(IEnumerable<ChatMessage> messages)
    {
        var text = new StringBuilder();
        foreach (var m in messages) text.AppendLine(m.Text);
        return TaskId.Match(text.ToString()) is { Success: true } hit ? hit.Value : "planner";
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var task = TaskOf(messages);
        lock (_calls) _calls.Add(task);
        ChatResponse step;
        if (task == "planner") { lock (_planner) step = _planner.Count > 0 ? _planner.Dequeue() : throw new InvalidOperationException("scripted model: planner ran out of steps"); }
        else lock (_tasks) step = _tasks.TryGetValue(task, out var q) && q.Count > 0 ? q.Dequeue() : throw new InvalidOperationException($"scripted model: {task} ran out of steps");
        if (ReferenceEquals(step, Limit)) throw new ModelUsageLimitException("claude reported an error: You've hit your 5-hour limit · " + ResetsText, ResetsText);
        if (step.AdditionalProperties?.TryGetValue("effect", out var effect) == true && effect is Action act) act(); // ScriptedChatClient.After: something happens on the disk as this step is taken
        return Task.FromResult(step);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var u in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return u;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
