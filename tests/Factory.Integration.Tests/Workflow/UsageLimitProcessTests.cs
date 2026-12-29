using Factory.Harness;
using Microsoft.Extensions.AI;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

/// The usage limit through the real process path of the claude client (a fake `claude` executable), not the injected `run` delegate:
/// the CLI exits non-zero when it reports the limit, and the limit must still be read as the limit.
public class UsageLimitProcessTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fake-claude-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Limit = """{"type":"result","subtype":"success","is_error":true,"result":"You've hit your 5-hour limit · resets 6:30pm (Europe/Lisbon)","session_id":"s"}""";

    /// A `claude` that reads its prompt, prints `stdout`, writes `stderr`, and exits with `exit`.
    private string Fake(string stdout, string stderr, int exit)
    {
        File.WriteAllText(Path.Combine(_dir, "out.txt"), stdout);
        File.WriteAllText(Path.Combine(_dir, "err.txt"), stderr);
        var path = Path.Combine(_dir, "claude");
        File.WriteAllText(path, $"#!/bin/sh\ncat >/dev/null\ncat '{_dir}/out.txt'\ncat '{_dir}/err.txt' >&2\nexit {exit}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static Task<ChatResponse> Ask(string command) =>
        new ClaudeCodeChatClient("m", command).GetResponseAsync([new(ChatRole.User, "x")]);

    [Fact]
    public async Task A_non_zero_exit_with_the_limit_as_a_json_result_on_stdout_is_the_usage_limit()
    {
        var e = await Assert.ThrowsAsync<ModelUsageLimitException>(() => Ask(Fake(Limit, "", 1)));
        Assert.Equal("resets 6:30pm (Europe/Lisbon)", e.Resets);
    }

    [Fact]
    public async Task A_non_zero_exit_with_the_limit_sentence_only_on_stderr_is_the_usage_limit()
    {
        var e = await Assert.ThrowsAsync<ModelUsageLimitException>(() => Ask(Fake("", "You've hit your 5-hour limit · resets 6:30pm (Europe/Lisbon)\n", 1)));
        Assert.Equal("resets 6:30pm (Europe/Lisbon)", e.Resets);
        Assert.StartsWith("claude exited 1:", e.Message);
    }

    [Fact]
    public async Task A_non_zero_exit_with_any_other_stderr_stays_an_ordinary_failure()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Ask(Fake("", "error: the file size limit was exceeded\n", 1)));
        Assert.IsNotType<ModelUsageLimitException>(e);
        Assert.Contains("file size limit", e.Message);
    }
}
