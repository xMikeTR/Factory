namespace Factory.Harness.Sandbox;

/// What is wrong with the docker sandbox on this machine, before anything starts: a plain line and the fixes, instead of a crash.
/// The OS and the PATH lookup are injected (as ExecutableLookup does), so both are testable anywhere.
public sealed record SandboxProblem(string What, IReadOnlyList<string> Fixes)
{
    public override string ToString() => What + string.Concat(Fixes.Select(f => "\n  fix: " + f));
}

public static class SandboxPreflight
{
    private const string UseLocal = "or run without containers: factory-s2 config set FACTORY_SANDBOX local   (see README, Sandbox)";

    /// null when the named sandboxes can start. Only the docker sandbox has preconditions: native Windows (it mounts the worktree at its own
    /// path and runs as your Linux user id, so it needs WSL) and a container engine on the PATH. `localFallbackOk`: a `local` entry follows, so
    /// a docker that cannot start is skipped (and ledgered) instead of stopping the command.
    public static SandboxProblem? Problem(IReadOnlyList<string> sandboxes, bool localFallbackOk, bool isWindows, Func<string, bool> onPath, string engine)
    {
        if (!sandboxes.Contains("docker") || localFallbackOk) return null;
        if (isWindows)
            return new("the docker sandbox needs WSL: it mounts the worktree at its own path and runs as your Linux user id, which native Windows cannot do",
                ["run factory-s2 from inside WSL", UseLocal]);
        if (onPath(engine)) return null;
        return new($"the sandbox needs a container engine and {engine} is not on the PATH",
            [engine == "podman" ? "factory-s2 config set FACTORY_CONTAINER_ENGINE docker   (if you use docker), or install podman" : $"install {engine}", UseLocal]);
    }
}
