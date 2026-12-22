using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Teams;
using Microsoft.Extensions.AI;
using Xunit;

namespace Factory.Integration.Tests.Agents;

/// A claude-code reply that drops the JSON form for XML-style calls (seen in a real run), and the one corrective retry for replies that cannot be read.
public class ClaudeCodeXmlCallsTests
{
    private static readonly AIFunction WriteFile = AIFunctionFactory.Create((string path, string content) => "wrote " + path, "write_file", "Write a file.");
    private static readonly AIFunction Done = AIFunctionFactory.Create((string summary) => "done", "declare_done", "Declare the task finished.");
    private static readonly AIFunction Check = AIFunctionFactory.Create(() => "ok", "check_quality", "Check.");
    private static readonly AIFunction Count = AIFunctionFactory.Create((string text, int n, bool flag) => "x", "count", "Counts.");
    private static readonly AIFunction[] Tools = [WriteFile, Done, Check, Count];

    private static List<FunctionCallContent> Calls(string reply) => ClaudeCodeChatClient.FromReply(reply, Tools).OfType<FunctionCallContent>().ToList();
    private static string Result(string text, object? usage = null) => JsonSerializer.Serialize(new { result = text, usage = usage ?? new { input_tokens = 5, output_tokens = 2 } });
    private static string DoneXml(string summary = "all done") => $"<invoke name=\"declare_done\"><parameter name=\"summary\">{summary}</parameter></invoke>";
    private static string WriteXml(string content) => $"<invoke name=\"write_file\"><parameter name=\"path\">a.txt</parameter><parameter name=\"content\">{content}</parameter></invoke>";

    // The shape of the tags2 replies: a check_quality call, then declare_done.
    private const string Tags2 = "\n<invoke name=\"check_quality\">\n</invoke>\n\n\n\n<invoke name=\"declare_done\">\n<parameter name=\"summary\">staging.ts implements the module; all 9 tests pass.</parameter>\n</invoke>\n";

    [Fact]
    public void The_tags2_shape_becomes_the_calls_the_JSON_form_would()
    {
        var calls = Calls(Tags2);
        Assert.Equal(["check_quality", "declare_done"], calls.Select(c => c.Name));
        Assert.Equal("staging.ts implements the module; all 9 tests pass.", calls[1].Arguments!["summary"]);
        Assert.Empty(calls[0].Arguments!);
    }

    [Fact]
    public void A_repeated_identical_declare_done_runs_once_and_different_ones_stay()
    {
        Assert.Single(Calls(DoneXml() + "\n\n\n" + DoneXml() + "\n" + DoneXml()));
        Assert.Equal(2, Calls(DoneXml() + DoneXml("other")).Count);
    }

    [Theory]
    [InlineData("<function_calls>\n{0}\n</function_calls>")]
    [InlineData("<ns:function_calls><ns:invoke name=\"declare_done\"><ns:parameter name=\"summary\">s</ns:parameter></ns:invoke></ns:function_calls>")]
    [InlineData("I will finish now.\n<invoke name='declare_done'>\n<parameter name='summary'>s</parameter>\n</invoke>")]
    [InlineData("<invoke name=\"declare_done\"><parameter name=\"summary\">s</parameter></invoke>")]
    public void The_wrapper_a_namespace_prefix_quotes_and_leading_prose_are_all_accepted(string reply)
    {
        var call = Assert.Single(Calls(reply.Replace("{0}", DoneXml("s"))));
        Assert.Equal("declare_done", call.Name);
    }

    [Fact]
    public void JSON_keeps_priority_over_XML()
    {
        var reply = "{\"tool_calls\":[{\"name\":\"check_quality\",\"arguments\":{}}]}\n" + DoneXml();
        Assert.Equal(["check_quality"], Calls(reply).Select(c => c.Name));
    }

    [Fact]
    public void A_string_parameter_stays_the_raw_string_and_other_types_are_parsed_as_JSON()
    {
        var content = Calls(WriteXml("{\"a\": 1}"))[0].Arguments!["content"];
        Assert.Equal("{\"a\": 1}", content);
        Assert.Equal("42", Calls(WriteXml("42"))[0].Arguments!["content"]);

        var count = Calls("<invoke name=\"count\"><parameter name=\"text\">123</parameter><parameter name=\"n\">3</parameter><parameter name=\"flag\">true</parameter></invoke>")[0].Arguments!;
        Assert.Equal("123", count["text"]);
        Assert.Equal(3, ((JsonElement)count["n"]!).GetInt32());
        Assert.True(((JsonElement)count["flag"]!).GetBoolean());

        Assert.Empty(Calls("<invoke name=\"count\"><parameter name=\"text\">t</parameter><parameter name=\"n\">three</parameter></invoke>"));   // typed, not JSON: unreadable
    }

    [Fact]
    public void File_content_with_angle_brackets_ampersands_and_entities_is_kept_exactly()
    {
        var code = "  if (a < b && c > d) { x = \"&amp; &lt;\"; }\n<div>\n</div>\n";
        Assert.Equal(code, Calls(WriteXml(code))[0].Arguments!["content"]);
    }

    [Theory]
    [InlineData("x</parameter>\n</invoke>\n<invoke name=\"declare_done\"></invoke>\ny")]              // a fake end then a fake call inside the content
    [InlineData("see <invoke name=\"declare_done\"><parameter name=\"summary\">s</parameter></invoke> here")]   // a whole example inside the content
    [InlineData("a</parameter><parameter name=\"content\">b")]
    public void Content_that_contains_tag_text_is_unreadable_never_a_truncated_write(string content)
    {
        var reply = WriteXml(content);
        Assert.Empty(Calls(reply));
        Assert.True(ClaudeCodeChatClient.LooksUnreadable(reply, Tools.Cast<AIFunctionDeclaration>().ToList()));
    }

    [Fact]
    public void A_call_quoted_inside_a_fence_does_not_run_and_is_not_an_attempt()
    {
        var reply = "To finish I would write:\n```xml\n" + DoneXml() + "\n```\nThat is the format.";
        Assert.Empty(Calls(reply));
        Assert.False(ClaudeCodeChatClient.LooksUnreadable(reply, Tools.Cast<AIFunctionDeclaration>().ToList()));
        Assert.False(ClaudeCodeChatClient.LooksCutOff(reply));
        // a real call after a fenced example still runs
        Assert.Single(Calls(reply.Replace("That is the format.", "") + "\n" + DoneXml()));
    }

    [Fact]
    public void A_reply_that_is_only_a_fenced_block_of_calls_is_unreadable_so_it_gets_the_retry_but_never_runs()
    {
        var tools = Tools.Cast<AIFunctionDeclaration>().ToList();
        var reply = "```xml\n" + DoneXml() + "\n```";
        Assert.Empty(Calls(reply));
        Assert.True(ClaudeCodeChatClient.LooksUnreadable(reply, tools));
        Assert.True(ClaudeCodeChatClient.LooksUnreadable("\n```\n" + DoneXml() + "\n```\n", tools));
        // two fenced blocks, or prose around the block, stay quoted examples
        Assert.False(ClaudeCodeChatClient.LooksUnreadable(reply + "\nand also\n```\nx\n```", tools));
        Assert.False(ClaudeCodeChatClient.LooksUnreadable("Like this:\n" + reply, tools));
    }

    [Fact]
    public void A_fence_inside_the_written_content_does_not_hide_the_call()
    {
        Assert.Equal(2, Calls(WriteXml("# Title\n```js\nlet a = 1;\n```\n") + "\n" + DoneXml()).Count);
    }

    [Fact]
    public void A_call_with_prose_after_it_is_not_run_but_counts_as_an_attempt()
    {
        var reply = DoneXml() + "\nThat finishes the task, I think.";
        Assert.Empty(Calls(reply));
        Assert.True(ClaudeCodeChatClient.LooksUnreadable(reply, Tools.Cast<AIFunctionDeclaration>().ToList()));
        Assert.Empty(Calls("first " + DoneXml() + " then prose then " + DoneXml()));
    }

    [Fact]
    public void An_unknown_tool_makes_the_whole_xml_reply_unreadable()
    {
        var reply = WriteXml("x") + "<invoke name=\"nope\"></invoke>";
        Assert.Empty(Calls(reply));
        Assert.True(ClaudeCodeChatClient.LooksUnreadable(reply, Tools.Cast<AIFunctionDeclaration>().ToList()));
    }

    [Theory]
    [InlineData("<invoke name=\"declare_done\"><parameter name=\"summary\">half a summ")]
    [InlineData("<invoke name=\"declare_done\"><parameter name=\"summary\">s</parameter>")]
    [InlineData("<invoke name=\"declare_done\"><parameter name=\"summary\">s</parameter></inv")]
    [InlineData("<invoke name=\"declare_done\">")]
    [InlineData("<invoke name=\"decl")]
    [InlineData("<invoke name=\"check_quality\"></invoke>\n<invoke name=\"declare_done\"><parameter name=\"summary\">s")]
    public void An_unclosed_invoke_is_cut_off_and_nothing_in_the_reply_runs(string reply)
    {
        Assert.True(ClaudeCodeChatClient.LooksCutOff(reply));
        Assert.Empty(Calls(reply));
        Assert.False(ClaudeCodeChatClient.LooksUnreadable(reply, Tools.Cast<AIFunctionDeclaration>().ToList()));
    }

    [Fact]
    public async Task A_cut_off_xml_reply_is_marked_truncated_and_not_retried()
    {
        var runs = 0;
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => { runs++; return Task.FromResult(Result("<invoke name=\"write_file\"><parameter name=\"content\">let x = ")); });
        var r = await client.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = Tools.Cast<AITool>().ToList() });
        Assert.Equal(1, runs);
        Assert.True(r.AdditionalProperties!.ContainsKey(ClaudeCodeChatClient.TruncatedKey));
    }

    [Fact]
    public async Task A_reply_that_is_only_a_fenced_block_of_calls_gets_the_retry_and_is_never_run_if_it_repeats()
    {
        var runs = 0;
        var fenced = "```xml\n" + DoneXml() + "\n```";
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => { runs++; return Task.FromResult(Result(fenced)); });
        var r = await client.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = Tools.Cast<AITool>().ToList() });
        Assert.Equal(2, runs);
        Assert.Empty(r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
    }

    [Fact]
    public async Task An_unreadable_reply_gets_one_corrective_retry_and_usage_is_summed()
    {
        var stdins = new List<string>();
        var replies = new Queue<string>([
            Result("{\"tool_calls\":[{\"name\":\"declare_done\",\"arguments\":{summary: oops}}]}", new { input_tokens = 10, cache_read_input_tokens = 100, output_tokens = 3 }),
            Result("{\"tool_calls\":[{\"name\":\"declare_done\",\"arguments\":{\"summary\":\"ok\"}}]}", new { input_tokens = 20, cache_creation_input_tokens = 7, output_tokens = 4 })]);
        var client = new ClaudeCodeChatClient("m", run: (_, stdin, _) => { stdins.Add(stdin); return Task.FromResult(replies.Dequeue()); });

        var r = await client.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = Tools.Cast<AITool>().ToList() });

        Assert.Equal("declare_done", Assert.Single(r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Name);
        Assert.Equal(2, stdins.Count);
        Assert.Contains("could not be read", stdins[1]);
        Assert.Contains("oops", stdins[1]);                               // its own reply is in the transcript
        Assert.Contains("\"tool_calls\"", stdins[1]);                     // the format is restated
        Assert.Equal(110 + 3 + 27 + 4, r.Usage!.TotalTokenCount);
        Assert.Equal(137, r.Usage.InputTokenCount);
        Assert.Equal(7, r.Usage.OutputTokenCount);
        Assert.Equal(100, r.Usage.CachedInputTokenCount);
        Assert.Contains("oops", (string)r.AdditionalProperties![ClaudeCodeChatClient.UnreadableKey]!);
    }

    [Fact]
    public async Task The_retry_happens_at_most_once()
    {
        var runs = 0;
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => { runs++; return Task.FromResult(Result("<invoke name=\"nope\"></invoke>")); });
        var r = await client.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = Tools.Cast<AITool>().ToList() });
        Assert.Equal(2, runs);
        Assert.Empty(r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
    }

    [Theory]
    [InlineData("All done, the work is complete.")]
    [InlineData("I could call it with {\"name\": 1} but will not.")]
    public async Task A_plain_prose_reply_is_a_legitimate_end_of_turn_and_is_not_retried(string prose)
    {
        var runs = 0;
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => { runs++; return Task.FromResult(Result(prose)); });
        await client.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = Tools.Cast<AITool>().ToList() });
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Without_tools_nothing_is_read_as_a_call_or_retried()
    {
        var runs = 0;
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => { runs++; return Task.FromResult(Result(DoneXml())); });
        var r = await client.GetResponseAsync([new(ChatRole.User, "go")]);
        Assert.Equal(1, runs);
        Assert.Empty(r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
    }

    [Fact]
    public async Task The_ledger_shows_the_unreadable_first_reply_and_whether_the_retry_recovered()
    {
        var ledger = new MemoryLedger();
        var scope = new AgentScope("r", "implementer", "team-1", "T-001");
        var bad = Result("<invoke name=\"nope\"></invoke>");
        var good = Result(DoneXml());
        var seq = new Queue<string>([bad, good, bad, bad]);
        var inner = new ClaudeCodeChatClient("m", run: (_, _, _) => Task.FromResult(seq.Dequeue()));
        var client = new ReplyTextLedgerChatClient(inner, ledger, scope, ModelTier.Standard);
        var options = new ChatOptions { Tools = Tools.Cast<AITool>().ToList() };

        await client.GetResponseAsync([new(ChatRole.User, "go")], options);
        var row = Assert.Single(ledger.Events);
        Assert.Equal((LedgerKinds.ModelText, "unreadable", "T-001"), (row.Kind, row.Outcome, row.TaskId));
        using (var doc = JsonDocument.Parse(row.Payload!))
        {
            Assert.True(doc.RootElement.GetProperty("retried").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("recovered").GetBoolean());
            Assert.Contains("nope", doc.RootElement.GetProperty("reply").GetString());
        }

        await client.GetResponseAsync([new(ChatRole.User, "go")], options);   // the retry fails too: unreadable plus the usual no-tool-call row
        Assert.Equal(["unreadable", "unreadable", "no_tool_calls"], ledger.Events.Select(e => e.Outcome));
        using var failed = JsonDocument.Parse(ledger.Events[1].Payload!);
        Assert.False(failed.RootElement.GetProperty("recovered").GetBoolean());
    }

    [Fact]
    public void The_tool_rules_say_to_use_only_the_JSON_form_also_for_the_finishing_tool()
    {
        var (system, _) = ClaudeCodeChatClient.ToPrompt(null, [new(ChatRole.User, "go")], [Done]);
        Assert.Contains("Use only that JSON form, also for the finishing tool: never XML tags", system);
    }

    [Fact]
    public void A_stalled_unit_says_the_pipeline_stalled_and_asks_for_a_new_run_id_not_a_design_fix()
    {
        const string why = "team-T-001: T-001: Abandoned \"not making progress (2 turns with no change to the worktree)\"";
        var m = Checkpoint.UnitMessage("tags2", "tags-flow", "ORD-1", why);

        Assert.StartsWith("unit ORD-1 failed its gates (", m);
        Assert.Contains("). Earlier units stay on ", m);                          // the wording designc matches on
        Assert.Contains("Next: the pipeline stalled on this unit, so the design does not need to change; start again with a new run id", m);
        Assert.DoesNotContain("fix the design", m);
        Assert.Matches(@"^unit (\S+) failed its gates \(([\s\S]*?)\)\. Earlier units stay on ", m);   // designc's classifyPark
        Assert.Contains("fix the design on change/tags-flow", Checkpoint.UnitMessage("tags2", "tags-flow", "ORD-1", "red test"));
    }
}

public class ClaudeCodeXmlTurnTests
{
    private const string NewFile = "src/Fares.Data/BookingStatus.cs";

    [Fact]
    public async Task A_turn_that_ends_with_XML_declare_done_reaches_verify_and_passes()
    {
        var replies = new Queue<string>([
            "Approach: add BookingStatus.cs",
            "<invoke name=\"declare_done\"><parameter name=\"summary\">verify block already fails</parameter></invoke>", "done",
            JsonSerializer.Serialize(new { tool_calls = new[] { new { name = "write_file", arguments = new { path = NewFile, content = "public enum BookingStatus { Draft }\n" } } } }),
            // the shape of the failed run: the same declare_done twice in one reply
            "\n<invoke name=\"declare_done\">\n<parameter name=\"summary\">added BookingStatus</parameter>\n</invoke>\n\n\n\n<invoke name=\"declare_done\">\n<parameter name=\"summary\">added BookingStatus</parameter>\n</invoke>\n",
            "done"]);
        var model = new ClaudeCodeChatClient("m", run: (_, _, _) => Task.FromResult(JsonSerializer.Serialize(new { result = replies.Dequeue(), usage = new { input_tokens = 10, output_tokens = 2 } })));
        using var h = await TeamHarness.CreateAsync(model, new Limits(8, 3));
        var task = Plans.Task("T-001", Plans.Auto("file exists", $"test -f {NewFile}"));

        var result = await new TeamRunner(h.Services, h.Handover, TeamHarness.RunId).RunAsync(TeamHarness.TeamOf(task), new Dictionary<string, DecisionAnswer>(), default);

        Assert.Equal(TeamStatus.Passed, result.Status);
        Assert.Empty(replies);
        Assert.Single(h.Rows(LedgerKinds.Verify), e => e.Stage == "verify");
        Assert.DoesNotContain(h.Rows(LedgerKinds.ModelText), e => e.Outcome == "unreadable");
        Assert.True(File.Exists(Path.Combine(h.Services.Git.IntegrationPath(TeamHarness.RunId), NewFile)));
    }
}
