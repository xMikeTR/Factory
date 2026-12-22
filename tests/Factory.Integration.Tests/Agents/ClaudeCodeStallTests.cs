using System.Diagnostics;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Setup;
using Factory.Integration.Tests.Cli;
using Microsoft.Extensions.AI;
using Xunit;

namespace Factory.Integration.Tests.Agents;

/// The claude-code stall: agents wrote a file, then answered in prose and never called declare_done.
public class ClaudeCodeStallTests
{
    private static readonly AIFunction WriteFile = AIFunctionFactory.Create((string path) => "wrote " + path, "write_file", "Write a file.");
    private static readonly AIFunction Done = AIFunctionFactory.Create(() => "done", "declare_done", "Declare the task finished.");

    private static string Reply(string text) => System.Text.Json.JsonSerializer.Serialize(new { result = text, usage = new { input_tokens = 5, output_tokens = 2 } });

    private static List<AIContent> Parse(string text) => ClaudeCodeChatClient.FromReply(text, [WriteFile, Done]);

    [Fact]
    public void The_tool_rules_tell_the_model_to_finish_by_calling_the_tool_not_by_prose()
    {
        var (system, _) = ClaudeCodeChatClient.ToPrompt(null, [new(ChatRole.User, "go")], [WriteFile, Done]);
        Assert.Contains("declare_done", system);
        Assert.Contains("finish by calling it", system);
        Assert.DoesNotContain("answer in plain text.", system);
    }

    [Theory]
    [InlineData("Plan: use { and then call the tool.\n{\"tool_calls\":[{\"name\":\"declare_done\",\"arguments\":{}}]}")]
    [InlineData("He said \"hello and then {\n{\"tool_calls\":[{\"name\":\"declare_done\",\"arguments\":{}}]}")]
    [InlineData("```json\n{\"tool_calls\":[{\"name\":\"declare_done\",\"arguments\":{}}]}\n```")]
    [InlineData("{ \"tool_calls\" : [ {\"name\":\"declare_done\",\"arguments\":{}} ] }")]
    public void A_stray_brace_or_quote_in_prose_before_the_object_does_not_hide_the_call(string reply)
    {
        var call = Assert.Single(Parse(reply).OfType<FunctionCallContent>());
        Assert.Equal("declare_done", call.Name);
    }

    [Fact]
    public void A_big_reply_full_of_braces_is_scanned_quickly_and_prose_stays_text()
    {
        var prose = string.Concat(Enumerable.Repeat("{ not json \" ", 20_000));
        var sw = Stopwatch.StartNew();
        var parsed = Parse(prose);
        Assert.IsType<TextContent>(Assert.Single(parsed));
        Assert.False(ClaudeCodeChatClient.LooksCutOff(prose));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task A_tool_call_cut_off_by_the_output_limit_is_text_marked_truncated()
    {
        var cut = "{\"tool_calls\":[{\"name\":\"write_file\",\"arguments\":{\"path\":\"a.ts\",\"content\":\"export const x = ";
        Assert.True(ClaudeCodeChatClient.LooksCutOff(cut));
        Assert.False(ClaudeCodeChatClient.LooksCutOff("{\"tool_calls\":[]}"));
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => Task.FromResult(Reply(cut)));

        var r = await client.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = [WriteFile] });

        Assert.Empty(r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.True(r.AdditionalProperties!.ContainsKey(ClaudeCodeChatClient.TruncatedKey));
    }

    [Fact]
    public async Task The_child_process_is_isolated_from_the_users_setup()
    {
        IReadOnlyList<string>? seen = null;
        var client = new ClaudeCodeChatClient("m", run: (a, _, _) => { seen = a; return Task.FromResult(Reply("hi")); });
        await client.GetResponseAsync([new(ChatRole.User, "go")]);

        Assert.Contains("--strict-mcp-config", seen!);
        Assert.Contains("--safe-mode", seen!);
        Assert.DoesNotContain("--bare", seen!);                       // --bare reads no subscription login
        Assert.Equal("", seen![seen!.ToList().IndexOf("--tools") + 1]);
    }

    [Fact]
    public async Task A_CLI_that_lacks_a_flag_is_reported_with_the_flag_and_the_fix()
    {
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) =>
            throw new InvalidOperationException("claude exited 1: error: unknown option '--safe-mode'"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync([new(ChatRole.User, "go")]));
        Assert.Contains("--safe-mode", e.Message);
        Assert.Contains("update Claude Code", e.Message);
    }

    [Fact]
    public async Task Usage_keeps_the_full_input_total_and_reports_cache_reads_and_writes()
    {
        var client = new ClaudeCodeChatClient("m", run: (_, _, _) => Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new
        {
            result = "ok",
            usage = new { input_tokens = 10, cache_creation_input_tokens = 200, cache_read_input_tokens = 3000, output_tokens = 7 },
        })));

        var u = (await client.GetResponseAsync([new(ChatRole.User, "go")])).Usage!;

        Assert.Equal(3210, u.InputTokenCount);
        Assert.Equal(3217, u.TotalTokenCount);
        Assert.Equal((3000L, 200L), TurnUsage.Cache(u));
        var payload = new System.Text.Json.Nodes.JsonObject();
        TurnUsage.AddCache(payload, u);
        Assert.Equal(3000, (long)payload["cache_read"]!);
        Assert.Equal(200, (long)payload["cache_write"]!);
    }

    /// The observed failure: a turn that writes a file, then replies in prose.
    private static ClaudeCodeChatClient Scripted(params string[] replies)
    {
        var next = 0;
        return new ClaudeCodeChatClient("m", run: (_, _, _) => Task.FromResult(Reply(replies[next++])));
    }

    [Fact]
    public async Task A_prose_reply_after_a_file_write_reaches_the_ledger_as_a_model_text_row()
    {
        var ledger = new MemoryLedger();
        var scope = new AgentScope("tags1", "implementer", "team-1", "T-001");
        var client = new ReplyTextLedgerChatClient(Scripted(
            "{\"tool_calls\":[{\"name\":\"write_file\",\"arguments\":{\"path\":\"src/a.ts\"}}]}",
            "I have written the file and the implementation is complete."), ledger, scope, ModelTier.Standard);
        var options = new ChatOptions { Tools = [WriteFile, Done] };

        var first = await client.GetResponseAsync([new(ChatRole.User, "go")], options);
        Assert.Single(first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Empty(ledger.Events);                                  // a turn that called a tool logs nothing

        var second = await client.GetResponseAsync([new(ChatRole.User, "go")], options);
        Assert.Empty(second.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());

        var row = Assert.Single(ledger.Events);
        Assert.Equal(LedgerKinds.ModelText, row.Kind);
        Assert.Equal("no_tool_calls", row.Outcome);
        Assert.Equal("T-001", row.TaskId);
        Assert.Contains("implementation is complete", row.Payload);
    }

    [Fact]
    public async Task Streaming_calls_are_logged_too_and_long_replies_are_cut_at_500_characters()
    {
        var ledger = new MemoryLedger();
        var client = new ReplyTextLedgerChatClient(Scripted(new string('x', 900)), ledger, new AgentScope("r", "implementer", null, "T-2"), ModelTier.Standard);

        await foreach (var _ in client.GetStreamingResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = [Done] })) { }

        var row = Assert.Single(ledger.Events);
        using var doc = System.Text.Json.JsonDocument.Parse(row.Payload!);
        Assert.Equal(900, doc.RootElement.GetProperty("chars").GetInt32());
        Assert.Equal(501, doc.RootElement.GetProperty("reply").GetString()!.Length);   // 500 characters and the ellipsis
    }

    [Fact]
    public async Task A_call_without_tools_logs_nothing_and_a_cut_off_reply_is_marked_truncated()
    {
        var ledger = new MemoryLedger();
        var scope = new AgentScope("r", "reviewer");
        var noTools = new ReplyTextLedgerChatClient(Scripted("verdict: fine"), ledger, scope, ModelTier.Standard);
        await noTools.GetResponseAsync([new(ChatRole.User, "go")]);
        Assert.Empty(ledger.Events);

        var cut = new ReplyTextLedgerChatClient(Scripted("{\"tool_calls\":[{\"name\":\"write_file\",\"arguments\":{\"path\":\"a"), ledger, scope, ModelTier.Standard);
        await cut.GetResponseAsync([new(ChatRole.User, "go")], new ChatOptions { Tools = [WriteFile] });
        Assert.Equal("truncated", Assert.Single(ledger.Events).Outcome);
    }

    [Fact]
    public void A_model_text_row_is_run_ledger_only_and_never_reaches_the_registry_streams()
    {
        Assert.Null(RegistryStreams.Of(LedgerKinds.ModelText));
    }
}

public class FactoryCommandsTests : SetupTestBase
{
    private string Repo(params string[] files)
    {
        var dir = Path.Combine(Root, "repo-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        foreach (var f in files) File.WriteAllText(Path.Combine(dir, f), "");
        return dir;
    }

    [Fact]
    public void The_suggestion_follows_what_the_repo_contains()
    {
        Assert.Equal(CommandList.NodeSuggestion, CommandList.Suggest(Repo("package.json")));
        Assert.Equal(CommandList.DotnetDefault, CommandList.Suggest(Repo("A.sln")));
        Assert.Equal(CommandList.DotnetDefault, CommandList.Suggest(Repo()));
        Assert.Equal(CommandList.DotnetDefault + ";" + CommandList.NodeSuggestion, CommandList.Suggest(Repo("package.json", "A.csproj")));
    }

    [Fact]
    public void Detection_skips_a_subfolder_it_cannot_read_and_still_uses_the_readable_ones()
    {
        if (OperatingSystem.IsWindows() || RunningAsRoot()) return;
        var dir = Repo("package.json");
        var locked = Path.Combine(dir, "locked");
        var open = Path.Combine(dir, "open");
        Directory.CreateDirectory(locked);
        Directory.CreateDirectory(open);
        File.WriteAllText(Path.Combine(open, "App.csproj"), "");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Equal((true, true), CommandList.Detect(dir));
            Assert.Equal(CommandList.DotnetDefault + ";" + CommandList.NodeSuggestion, CommandList.Suggest(dir));
        }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    private static bool RunningAsRoot() => File.Exists("/proc/self/status") && File.ReadAllLines("/proc/self/status").Any(l => l.StartsWith("Uid:\t0\t"));

    [Fact]
    public async Task Config_show_set_wizard_and_doctor_cover_the_setting()
    {
        Assert.Contains($"FACTORY_COMMANDS={CommandList.DotnetDefault}  (default)", (await Run("config", "", "show")).Out);
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_COMMANDS", "npm test")).Exit);
        Assert.Contains("FACTORY_COMMANDS=npm test  (file)", (await Run("config", "", "show")).Out);
        Assert.Contains("commands the agent may run: npm test (FACTORY_COMMANDS, from file)", (await Run("doctor", "")).Out);

        var node = Repo("package.json");
        Assert.Equal(0, (await Run("config", "", "unset", "FACTORY_COMMANDS")).Exit);
        var accepted = await Run("setup", "\ny\n", "--section", "commands", "--repo", node);   // Enter takes the suggestion
        Assert.Equal(0, accepted.Exit);
        Assert.Equal(CommandList.NodeSuggestion, Saved().Env["FACTORY_COMMANDS"]);

        Assert.Equal(0, (await Run("setup", "", "--section", "commands", "--commands", CommandList.DotnetDefault, "--yes")).Exit);
        Assert.False(Saved().Env.ContainsKey("FACTORY_COMMANDS"));      // the default is not written
    }

    [Fact]
    public async Task Doctor_warns_when_a_Node_only_repo_has_a_dotnet_only_list_and_stays_quiet_otherwise()
    {
        var node = Repo("package.json");
        var warned = (await RunDoctor(node)).Out;
        Assert.Contains("Node repo", warned);
        Assert.Contains("config set FACTORY_COMMANDS", warned);

        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_COMMANDS", "npm test;node --test")).Exit);
        Assert.DoesNotContain("Node repo", (await RunDoctor(node)).Out);
        Assert.Equal(0, (await Run("config", "", "unset", "FACTORY_COMMANDS")).Exit);
        Assert.DoesNotContain("Node repo", (await RunDoctor(Repo("package.json", "A.sln"))).Out);
    }

    private async Task<(int Exit, string Out)> RunDoctor(string repo)
    {
        var o = new StringWriter();
        var exit = await Doctor.RunAsync(Ctx() with { RepoDir = repo }, o, CancellationToken.None);
        return (exit, o.ToString());
    }

    [Fact]
    public async Task The_match_rule_is_unchanged_and_the_denial_lists_the_allowed_commands()
    {
        var ws = new ScopedWorkspace(Root, [PathPatternModule.createOrFail("**")], [], CommandList.Split("npm test;node --test"), new TurnSignals());
        const string stripTypes = "node --experimental-strip-types --test src/orders-grid/machine.test.ts";

        var denied = await ws.RunCommand(stripTypes);
        Assert.StartsWith("DENIED: only these commands are allowed: npm test, node --test", denied);

        // the same line is allowed once its own prefix is listed
        var wide = new ScopedWorkspace(Root, [PathPatternModule.createOrFail("**")], [], CommandList.Split("node --experimental-strip-types --test"), new TurnSignals());
        Assert.DoesNotContain("DENIED: only these commands", await wide.RunCommand(stripTypes));
    }
}
