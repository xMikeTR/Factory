namespace Factory.Harness.Sandbox;

/// Where agent and verify commands run. The child sees only the env it is given plus a small
/// allow-list (PATH, HOME, toolchain dirs): never the gateway key, gh token or Langfuse keys.
public interface ICommandSandbox : IAsyncDisposable
{
    /// "docker" | "local"; ledgered with every verify run.
    string Kind { get; }

    /// Why the restore window was not opened (RestoreGate); null when it ran or was not needed.
    /// Checks cannot build without it, so the verify runner reports this instead of running them.
    IReadOnlyList<string>? RestoreRefusal => null;

    /// A host path as this sandbox sees it (the worktree is mounted at its own path on Linux, at `/work` on Windows). Identity unless a sandbox maps.
    /// Anything that puts a host path into a command, or compares one with a path a tool printed, goes through here.
    string ToSandbox(string hostPath) => hostPath;

    /// The reverse: a path printed inside the sandbox, as a host path.
    string ToHost(string sandboxPath) => sandboxPath;

    Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout,
        IReadOnlyDictionary<string, string> env, CancellationToken ct);
}

public interface ISandboxFactory
{
    Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct);
}

/// A dedicated sandbox can own one foreground process for its entire lifetime.
public interface IDevelopmentSandbox : ICommandSandbox
{
    /// `onExited` fires when the process itself exits; the returned task completes a little later, once its output has drained.
    Task<ProcessResult> RunForegroundAsync(string command,
        IReadOnlyDictionary<string, string> env, Action<string> onLine, Action onExited, CancellationToken ct);
}
