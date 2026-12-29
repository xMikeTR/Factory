namespace Factory.Harness.Sandbox;

/// Fallback sandbox: runs on the host with a scrubbed environment. No filesystem or network
/// isolation; use DockerSandbox where Docker Engine is available.
public sealed class LocalSandbox(string? developmentWorktree) : IDevelopmentSandbox
{
    public LocalSandbox() : this(null) { }

    /// Host variables the toolchain needs on every OS. Everything else, including every FACTORY_* and *_KEY / *_TOKEN variable, is dropped.
    /// The proxy and CA variables let a corporate proxy (Zscaler) certificate reach npm, pip and git. A proxy URL can carry credentials: it is
    /// passed to the child process and never written to a log or a message.
    public static readonly IReadOnlyList<string> PassThrough =
    [
        "PATH", "HOME", "USER", "LANG", "LC_ALL", "TERM", "TMPDIR", "SHELL",
        "DOTNET_ROOT", "DOTNET_CLI_HOME", "DOTNET_ROLL_FORWARD", "DOTNET_CLI_TELEMETRY_OPTOUT",
        "DOTNET_NOLOGO", "NUGET_PACKAGES", "JAVA_HOME",
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy",
        "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "PIP_CERT",
    ];

    /// Added on Windows, where node, npm, git and Git Bash need the system folders to start at all.
    public static readonly IReadOnlyList<string> WindowsPassThrough =
    [
        "SystemRoot", "windir", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "ComSpec", "PATHEXT",
    ];

    public string Kind => "local";

    public Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout,
        IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        ProcessRunner.ShellAsync(command, workdir, timeout, ScrubbedEnv(env), ct, inheritEnvironment: false);

    public static Task<ProcessResult> RunQuietAsync(string command, string workdir, TimeSpan timeout,
        IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        ProcessRunner.RunAsync(ProcessRunner.Shell, ["-c", "exec >/dev/null 2>&1\n" + command], workdir, timeout, ScrubbedEnv(env), ct,
            inheritEnvironment: false, captureOutput: false);

    // The foreground command runs in a process group of its own (via setsid) so DisposeAsync can signal the whole group: a server the command
    // backgrounded and left behind is reparented away from the shell and would otherwise keep serving after the session ends.
    // Gap: on Windows (a Job Object with KILL_ON_JOB_CLOSE is not implemented) and where setsid is absent (macOS), only the direct
    // process tree is killed, so a daemonised background server can outlive the session.
    private int _group;

    public Task<ProcessResult> RunForegroundAsync(string command, IReadOnlyDictionary<string, string> env,
        Action<string> onLine, Action onExited, CancellationToken ct)
    {
        var shell = ProcessRunner.Shell;
        var setsid = OperatingSystem.IsWindows() ? null : ExecutableLookup.FindOnProcessPath("setsid");
        var shellFound = shell.Contains('/') ? File.Exists(shell) : ExecutableLookup.FindOnProcessPath(shell) is not null;
        var grouped = setsid is not null && shellFound; // a missing shell is left to fail at launch, where the runner reports it
        return ProcessRunner.RunAsync(grouped ? setsid! : shell, grouped ? [shell, "-c", command] : ["-c", command],
            developmentWorktree ?? throw new InvalidOperationException("The local development sandbox requires its own worktree."),
            Timeout.InfiniteTimeSpan, ScrubbedEnv(env), ct, inheritEnvironment: false, onLine: onLine, captureOutput: false, onExited: onExited,
            onStarted: pid => { if (grouped) Interlocked.Exchange(ref _group, pid); });
    }

    private static Dictionary<string, string> ScrubbedEnv(IReadOnlyDictionary<string, string> env) =>
        ScrubbedEnv(env, Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());

    /// The host variables a command may see (the lists above, minus anything secret by name), then the caller's own `env` on top.
    public static Dictionary<string, string> ScrubbedEnv(IReadOnlyDictionary<string, string> env, Func<string, string?> host, bool windows)
    {
        var scrubbed = new Dictionary<string, string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in windows ? PassThrough.Concat(WindowsPassThrough) : PassThrough)
            if (!IsSecretName(name) && host(name) is { } v) scrubbed[name] = v;
        foreach (var (k, v) in env) scrubbed[k] = v;
        return scrubbed;
    }

    private static bool IsSecretName(string name) =>
        name.StartsWith("FACTORY_", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("_KEY", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase);

    public ValueTask DisposeAsync()
    {
        // The group id is the leader's pid. Signalling after the leader is gone is still right while any member lives; once all are gone
        // the pid could in theory be reused, a risk accepted for a session-scoped cleanup.
        if (!OperatingSystem.IsWindows() && Interlocked.Exchange(ref _group, 0) is var group and > 0)
            try { _ = kill(-group, 9); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return ValueTask.CompletedTask;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}

public sealed class LocalSandboxFactory : ISandboxFactory
{
    public Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) =>
        Task.FromResult<ICommandSandbox>(new LocalSandbox());
}
