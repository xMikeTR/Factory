using Factory.Harness;
using Factory.Integration.Tests.Support;
using Microsoft.Extensions.AI;
using Xunit;

namespace Factory.Integration.Tests.Workflow;

/// Starting the claude CLI through the real process path: a busy executable (still open for writing somewhere) is retried,
/// a missing one is reported as missing, and any other start failure keeps what the OS said.
public sealed class ClaudeStartTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("claude-start-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Reply = """{"type":"result","subtype":"success","is_error":false,"result":"ok","session_id":"s"}""";

    private string Fake()
    {
        var path = Path.Combine(_dir, "claude");
        File.WriteAllText(path, $"#!/bin/sh\ncat >/dev/null\necho '{Reply}'\n");
        Scripts.MakeExecutable(path);
        return path;
    }

    private static Task<ChatResponse> AskAsync(string command) =>
        new ClaudeCodeChatClient("m", command).GetResponseAsync([new(ChatRole.User, "x")]);

    [Fact]
    public async Task An_executable_busy_for_a_moment_is_started_once_it_is_free()
    {
        if (!OperatingSystem.IsLinux()) return; // "text file busy" is a Linux exec error (macOS runs a script open for writing)
        var path = Fake();
        var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var release = Task.Delay(120).ContinueWith(_ => writer.Dispose(), TaskScheduler.Default);
        var reply = await AskAsync(path);
        await release;
        Assert.Equal("ok", reply.Text);
    }

    [Fact]
    public async Task An_executable_that_stays_busy_is_not_reported_as_missing()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Fake();
        using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(path));
        Assert.StartsWith("the claude CLI could not be started:", e.Message);
        Assert.DoesNotContain("not found", e.Message);
    }

    [Fact]
    public async Task A_missing_executable_is_reported_as_a_missing_cli()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(Path.Combine(_dir, "no-such-claude")));
        Assert.StartsWith("the claude CLI was not found", e.Message);
    }
}
