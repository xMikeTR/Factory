using Factory.Harness;
using Factory.Harness.Sandbox;
using Xunit;

namespace Factory.Integration.Tests.Sandbox;

/// The first sandbox that starts is used, the ones before it that could not are named.
public class FallbackSandboxFactoryTests
{
    private sealed class Stub(string kind) : ICommandSandbox
    {
        public string Kind => kind;
        public Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout, IReadOnlyDictionary<string, string> env, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Fails(string why) : ISandboxFactory
    {
        public Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) => throw new InvalidOperationException(why);
    }

    private sealed class Works(string kind) : ISandboxFactory
    {
        public Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) => Task.FromResult<ICommandSandbox>(new Stub(kind));
    }

    [Fact]
    public async Task The_first_sandbox_that_starts_is_used_and_each_failure_before_it_is_reported()
    {
        var skipped = new List<string>();
        var f = new FallbackSandboxFactory([("first", new Fails("no url")), ("docker", new Fails("docker not found")), ("local", new Works("local"))],
            (name, why) => { skipped.Add($"{name}: {why}"); return Task.CompletedTask; });

        await using var s = await f.ForTeamAsync("t", "/w", default);

        Assert.Equal("local", s.Kind);
        Assert.Equal(["first: no url", "docker: docker not found"], skipped);
    }

    [Fact]
    public async Task When_the_first_works_nothing_else_is_tried()
    {
        var skipped = new List<string>();
        var f = new FallbackSandboxFactory([("docker", new Works("docker")), ("local", new Fails("must not run"))], (n, w) => { skipped.Add(n); return Task.CompletedTask; });
        await using var s = await f.ForTeamAsync("t", "/w", default);
        Assert.Equal("docker", s.Kind);
        Assert.Empty(skipped);
    }

    [Fact]
    public async Task When_none_starts_the_error_lists_every_reason()
    {
        var f = new FallbackSandboxFactory([("first", new Fails("a")), ("docker", new Fails("b"))], (n, w) => Task.CompletedTask);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.ForTeamAsync("t", "/w", default));
        Assert.Contains("first: a", e.Message);
        Assert.Contains("docker: b", e.Message);
    }

    [Fact]
    public async Task A_cancelled_start_is_not_a_fallback()
    {
        var cts = new CancellationTokenSource(); cts.Cancel();
        var f = new FallbackSandboxFactory([("docker", new CancelsFactory()), ("local", new Works("local"))], (n, w) => Task.CompletedTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.ForTeamAsync("t", "/w", cts.Token));
    }

    private sealed class CancelsFactory : ISandboxFactory
    {
        public Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) { ct.ThrowIfCancellationRequested(); throw new InvalidOperationException(); }
    }

    [Fact]
    public void The_list_parses_in_order_and_refuses_unknown_names()
    {
        Assert.Equal(["local"], FallbackSandboxFactory.Parse(" local "));
        Assert.Equal(["docker"], FallbackSandboxFactory.Parse(null));
        Assert.Throws<ArgumentException>(() => FallbackSandboxFactory.Parse("docker,podman"));
        Assert.Throws<ArgumentException>(() => FallbackSandboxFactory.Parse("hub,docker"));
        Assert.Throws<ArgumentException>(() => FallbackSandboxFactory.Parse("docker,docker"));
    }

    // F3: the host is never chosen silently.
    [Fact]
    public void Docker_falling_back_to_local_is_refused_with_how_to_opt_in()
    {
        var e = Assert.Throws<ArgumentException>(() => FallbackSandboxFactory.Parse("docker,local"));
        Assert.Contains("no isolation", e.Message);
        Assert.Contains("factory-s2 config set FACTORY_SANDBOX local", e.Message);
        Assert.Throws<ArgumentException>(() => FallbackSandboxFactory.Parse("local,docker"));
    }

    [Fact]
    public void No_engine_and_no_opt_in_is_refused_and_says_how_to_opt_in()
    {
        var names = FallbackSandboxFactory.Parse(null);
        var p = SandboxPreflight.Problem(names, localFallbackOk: false, isWindows: false, onPath: _ => false, engine: "podman");
        Assert.NotNull(p);
        Assert.Contains("factory-s2 config set FACTORY_SANDBOX local", p!.ToString());
    }

    [Fact]
    public void The_explicit_opt_in_uses_local_and_an_engine_present_uses_the_container()
    {
        var optIn = FallbackSandboxFactory.Parse("local");
        Assert.Equal(["local"], optIn);
        Assert.Null(SandboxPreflight.Problem(optIn, false, false, _ => false, "podman")); // no engine needed
        Assert.Null(SandboxPreflight.Problem(FallbackSandboxFactory.Parse(null), false, false, n => n == "podman", "podman"));
    }

    [Fact]
    public async Task A_docker_that_cannot_start_stops_the_run_instead_of_reaching_for_the_host()
    {
        var f = new FallbackSandboxFactory([("docker", new Fails("no engine"))], (_, _) => Task.CompletedTask);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.ForTeamAsync("t", "/w", default));
        Assert.Contains("no engine", e.Message);
        Assert.Contains("FACTORY_SANDBOX local", e.Message);
    }
}
