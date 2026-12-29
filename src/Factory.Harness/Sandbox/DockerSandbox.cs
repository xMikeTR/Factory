namespace Factory.Harness.Sandbox;

/// Image built from docker/runner. `Network` is an existing (internal) docker network to live on instead of none, e.g. the QA environment's. NuGetCache is a host directory (owned by the host user)
/// shared by every team container, so restores after the first are local. `NpmFeed` (FACTORY_NPMRC) is the person's npmrc for a private npm feed: it is mounted read-only into the npm
/// install's own restore container and nowhere else.
public sealed record DockerSandboxOptions(
    string Image = "factory-s2-runner:latest",
    string Memory = "4g",
    double Cpus = 2,
    int Pids = 1024,
    string? NuGetCache = null,
    bool RestoreOnStart = true,
    IReadOnlyList<string>? NpmRebuild = null,
    string? Network = null,
    NpmFeed? NpmFeed = null,
    PathMap? Paths = null,
    string? ContainerUser = null)
{
    /// Where the worktree is inside the container: its own host path on Linux, `/work` on Windows.
    public PathMap PathMap => Paths ?? PathMap.ForProcess();

    /// FACTORY_CONTAINER_USER unless given.
    public string? User => ContainerUser ?? Environment.GetEnvironmentVariable("FACTORY_CONTAINER_USER");

    public string NuGetCacheDir => NuGetCache ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "factory-s2", "nuget");
}

/// One container per team: the worktree bind-mounted at its own host path on Linux (so paths in
/// commands and output mean the same thing inside and out) or at /work on Windows (PathMap; ToSandbox and ToHost translate), the host uid/gid, resource limits,
/// and --network none for its whole life. The restore window is a separate short-lived container on the
/// bridge, started only when RestoreGate passes the worktree's restore inputs.
/// Nothing from the host environment crosses: docker exec gets the given env and a fixed few.
public sealed class DockerSandbox : IDevelopmentSandbox
{
    private static readonly TimeSpan DockerTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RestoreTimeout = TimeSpan.FromMinutes(10);
    private const string RestoreNetwork = "bridge";

    private readonly string _container;
    private readonly string _worktree;
    private readonly string _nuget;
    private readonly PathMap _paths;
    private bool _requireCleanup;

    private DockerSandbox(string container, string worktree, string nuget, PathMap paths)
    {
        _container = container;
        _worktree = worktree;
        _nuget = nuget;
        _paths = paths;
    }

    public string ToSandbox(string hostPath) => _paths.ToSandbox(_worktree, hostPath);
    public string ToHost(string sandboxPath) => _paths.ToHost(_worktree, sandboxPath);

    public string Kind => "docker";
    public string Container => _container;
    public bool RemovalFailed { get; private set; }

    /// The restore window's result; null when there was nothing to restore.
    public ProcessResult? Restore { get; private set; }

    /// The gate's reasons when it refused the window; the network was never attached.
    public IReadOnlyList<string>? RestoreRefusal { get; private set; }

    /// Whether the person's npmrc was mounted in a restore container (never its content).
    public bool UsedNpmLogin { get; private set; }

    /// Real logins written into a repo .npmrc (not `${NAME}` references): removed from the restore output too.
    private IReadOnlyList<string> HeadSecrets { get; set; } = [];

    /// The result of the offline npm rebuild of the policy's packages; null when none was due.
    public ProcessResult? Rebuild { get; private set; }

    /// "dir: package" for each install script the restore skipped and the policy did not allow.
    public IReadOnlyList<string> SkippedScripts { get; private set; } = [];

    /// The projects the window restored.
    public IReadOnlyList<string> Restored { get; private set; } = [];

    public static async Task<DockerSandbox> StartAsync(string teamId, string worktree, DockerSandboxOptions o, CancellationToken ct,
        bool requireCleanup = false)
    {
        using var _setup = SetupWatch.Current?.Enter(); // a fast check does not count getting ready against its budget
        worktree = Path.GetFullPath(worktree);
        // Before any container exists: the login's file is checked against the worktree too.
        if (o.NpmFeed?.Problems(("the worktree", worktree)) is { Count: > 0 } feedProblems) throw new ArgumentException(string.Join("\n", feedProblems));
        Directory.CreateDirectory(o.NuGetCacheDir);
        var team = Sanitize(teamId);
        var name = $"s2-{team[..Math.Min(24, team.Length)]}-{Guid.NewGuid():N}";
        var user = await ContainerUsers.ResolveAsync(o.User, OperatingSystem.IsWindows(), flag => IdAsync(flag, ct));
        var sandbox = new DockerSandbox(name, worktree, "/nuget", o.PathMap) { _requireCleanup = requireCleanup };
        try
        {
            await DockerAsync(ct, [.. TeamArgs(name, user, worktree, o)]);
            if (o.RestoreOnStart)
            {
                // Two sandboxes on one worktree must not restore at once (node_modules is rewritten in place); the second waits, then finds it current.
                using var _ = await WorktreeLocks.EnterAsync(worktree, ct);
                var plan = await RestoreGate.PlanAsync(worktree, ct, o.NpmFeed);
                if (plan.Refusals.Count > 0) sandbox.RestoreRefusal = plan.Refusals;
                else if ((plan.Projects.Count > 0 || plan.NpmDirs.Count > 0) && !(SetupWatch.Current?.ReuseRestore == true && RestoreStamp.IsCurrent(worktree, plan)))
                {
                    sandbox.Restored = plan.Projects;
                    // With a private feed, npm restores in a container of its own (the only one that sees the login); dotnet never does.
                    sandbox.Restore = o.NpmFeed is not null && plan.NpmDirs.Count > 0
                        ? await sandbox.RestoreWithLoginAsync(plan, user, o, ct)
                        : await sandbox.RestoreWindowAsync(RestoreGate.FullCommand(plan), user, o, withLogin: false, ct);
                    // Checked at the window boundary: nothing (stamp, rebuild) touches the worktree after an unconfirmed removal.
                    if (requireCleanup && sandbox.RemovalFailed)
                        throw new InvalidOperationException("Could not confirm removal of the restore container.");
                    sandbox.Restore = Finish(sandbox.Restore, o.NpmFeed, sandbox.HeadSecrets);
                    if (sandbox.Restore.Succeeded) RestoreStamp.Record(worktree, plan);
                    if (sandbox.Restore.Succeeded && plan.NpmDirs.Count > 0)
                    {
                        var allowed = o.NpmRebuild ?? [];
                        sandbox.SkippedScripts = await RestoreGate.SkippedInstallScriptsAsync(worktree, plan.NpmDirs, allowed, ct);
                        // Network is off again: the allow-listed install scripts run offline.
                        foreach (var cmd in RestoreGate.RebuildCommands(plan.NpmDirs, allowed))
                            if ((sandbox.Rebuild = await sandbox.RunAsync(cmd, worktree, RestoreTimeout, new Dictionary<string, string>(), ct)).Succeeded is false) break;
                    }
                }
            }
            // A restore container that could not be confirmed gone may still hold the worktree with a network.
            if (requireCleanup && sandbox.RemovalFailed)
                throw new InvalidOperationException("Could not confirm removal of the restore container.");
            if (sandbox.Restore is { } restored) Factory.Harness.Telemetry.FactoryTelemetry.RecordFinishedCheck("restore", "restore", restored);
            return sandbox;
        }
        catch (Exception e)
        {
            await sandbox.DisposeAsync();
            if (requireCleanup && sandbox.RemovalFailed)
                throw new InvalidOperationException("Could not confirm cleanup of the development container after startup failed.", e);
            throw;
        }
    }

    public Task<ProcessResult> RunForegroundAsync(string command, IReadOnlyDictionary<string, string> env,
        Action<string> onLine, Action onExited, CancellationToken ct)
    {
        if (env.Keys.Any(key => BaseEnv().Any(pair => pair.Key == key)))
            throw new ArgumentException("Development environment cannot override the sandbox environment.", nameof(env));
        var args = new List<string> { "exec", "-w", ToSandbox(_worktree) };
        foreach (var (k, v) in BaseEnv().Concat(env)) args.AddRange(["-e", $"{k}={v}"]);
        args.AddRange([_container, "bash", "-c", command]);
        // The owner disposes this dedicated container after the CLI child exits. Killing the exec CLI alone cannot stop the remote process.
        return ProcessRunner.RunAsync(ContainerEngine.Name, args, _worktree, Timeout.InfiniteTimeSpan,
            env: DockerCliEnv(), ct: ct, inheritEnvironment: false, onLine: onLine, captureOutput: false, onExited: onExited);
    }

    public async Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout,
        IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var dir = Path.GetFullPath(workdir);
        if (dir != _worktree && !dir.StartsWith(_worktree + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"workdir {dir} is outside the sandbox's worktree {_worktree}", nameof(workdir));

        var args = new List<string> { "exec", "-w", ToSandbox(dir) };
        foreach (var (k, v) in BaseEnv().Concat(env)) { args.Add("-e"); args.Add($"{k}={v}"); }
        // Kill inside the container: killing the docker CLI alone would leave the command running.
        var secs = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        args.AddRange([_container, "timeout", "-k", "5", secs.ToString(System.Globalization.CultureInfo.InvariantCulture), "bash", "-c", command]);

        var r = await ProcessRunner.RunAsync(ContainerEngine.Name, args, dir, timeout + TimeSpan.FromSeconds(15), ct: ct, inheritEnvironment: false,
            env: DockerCliEnv());
        var timedOut = r.TimedOut || ((r.ExitCode == 124 || r.ExitCode == 137) && r.Duration >= timeout);
        return timedOut ? r with { ExitCode = 124, TimedOut = true } : r;
    }

    /// The restore runs in its own short-lived container on the bridge, sharing the worktree and the NuGet cache; this container
    /// keeps its network (none) the whole time. Podman cannot swap a container off `none`, and this works the same on Docker.
    private async Task<ProcessResult> RestoreWindowAsync(string command, string user, DockerSandboxOptions o, bool withLogin, CancellationToken ct, IReadOnlyList<(string Host, string Container)>? overlays = null)
    {
        var name = $"{_container}-restore{(withLogin ? "-npm" : "")}";
        var args = RestoreWindowArgs(name, _worktree, user, o, command, withLogin, overlays);
        try
        {
            return await ProcessRunner.RunAsync(ContainerEngine.Name, args, _worktree, RestoreTimeout + TimeSpan.FromSeconds(15), ct: ct,
                inheritEnvironment: false, env: DockerCliEnv());
        }
        finally { await RemoveContainerAsync(name); }
    }

    /// Two containers: dotnet restore as today (no login), then, only when that succeeded, the npm install with the person's npmrc mounted read-only.
    /// The npm container runs `npm i --ignore-scripts` and nothing else; nothing an agent wrote is run in it.
    private async Task<ProcessResult> RestoreWithLoginAsync(RestorePlan plan, string user, DockerSandboxOptions o, CancellationToken ct)
    {
        ProcessResult? dotnet = null;
        if (plan.Projects.Count > 0)
        {
            dotnet = await RestoreWindowAsync(RestoreGate.Command(plan.Projects), user, o, withLogin: false, ct);
            if (!dotnet.Succeeded) return dotnet;
            // The credential-bearing npm container must not start while the dotnet one may still be running.
            if (_requireCleanup && RemovalFailed) return dotnet;
        }
        // The file may have changed since start-up: checked again right before it is mounted.
        if (o.NpmFeed!.Problems(("the worktree", _worktree)) is { Count: > 0 } problems) throw new ArgumentException(string.Join("\n", problems));
        UsedNpmLogin = true;
        // npm reads the project's .npmrc over the login's file, so a `_authToken=${NPM_TOKEN}` in it would be sent as that literal text. Over each .npmrc
        // HEAD has, the npm container gets a read-only copy without any login line; the worktree's own file is never written.
        var heads = await RestoreGate.HeadNpmrcsAsync(_worktree, plan.NpmDirs, ct);
        HeadSecrets = [.. heads.SelectMany(h => NpmFeed.LiteralSecrets(h.Text))];
        var temp = Directory.CreateTempSubdirectory("factory-npmrc-").FullName;
        ProcessResult npm;
        try
        {
            var overlays = new List<(string Host, string Container)>();
            foreach (var (rel, text) in heads)
            {
                var onHost = Path.Combine(_worktree, rel);
                if (!File.Exists(onHost) || new FileInfo(onHost).LinkTarget is not null) continue;
                var copy = Path.Combine(temp, overlays.Count + ".npmrc");
                await File.WriteAllTextAsync(copy, NpmFeed.StripLogin(text), ct);
                overlays.Add((copy, ToSandbox(onHost)));
            }
            npm = await RestoreWindowAsync(RestoreGate.NpmCommand(plan.NpmDirs, login: true), user, o, withLogin: true, ct, overlays);
        }
        finally { try { Directory.Delete(temp, true); } catch (IOException) { } }
        return dotnet is null ? npm : new ProcessResult(npm.ExitCode, dotnet.Output + npm.Output, dotnet.Duration + npm.Duration, npm.TimedOut);
    }

    /// What may be stored or shown of a restore: the feed's secrets (and their decoded forms) removed, and one line pointing at FACTORY_NPMRC
    /// when a scoped package got a 401, 403 or E404.
    private static ProcessResult Finish(ProcessResult r, NpmFeed? feed, IReadOnlyList<string> headSecrets)
    {
        var output = feed is null ? r.Output : NpmFeed.Redact(r.Output, NpmFeed.Secrets(feed.Text()).Concat(headSecrets));
        if (!r.Succeeded && NpmFeed.LoginHint(output, feed is not null) is { } hint) output = output.TrimEnd('\n') + "\n" + hint + "\n";
        return r with { Output = output };
    }

    /// `docker run` for the team container: no network (or the QA one), the worktree and the NuGet cache (read-only), never the login.
    public static IReadOnlyList<string> TeamArgs(string name, string user, string worktree, DockerSandboxOptions o) =>
        [.. new[] { "run", "-d", "--rm", "--name", name, "--network", o.Network ?? "none" }, .. LimitArgs(o, user, worktree, o.NuGetCacheDir, readOnlyCache: true), o.Image, "sleep", "infinity"];

    /// `docker run` for a restore container, on the bridge. Only with `withLogin` does it get the person's npmrc, read-only, at NpmFeed.MountPath
    /// (and then not the NuGet cache); the file's content is never an argument or an environment variable.
    public static IReadOnlyList<string> RestoreWindowArgs(string name, string worktree, string user, DockerSandboxOptions o, string command, bool withLogin, IReadOnlyList<(string Host, string Container)>? overlays = null)
    {
        var secs = Math.Max(1, (int)Math.Ceiling(RestoreTimeout.TotalSeconds));
        var args = new List<string> { "run", "--rm", "--name", name, "--network", RestoreNetwork };
        args.AddRange(LimitArgs(o, user, worktree, withLogin ? null : o.NuGetCacheDir));
        if (withLogin) args.AddRange(["-v", $"{Path.GetFullPath(o.NpmFeed!.Path)}:{NpmFeed.MountPath}:ro"]);
        // Login-free copies over the repo's own .npmrc files (see RestoreWithLoginAsync); only ever in the npm container.
        if (withLogin) foreach (var (host, container) in overlays ?? []) args.AddRange(["-v", $"{host}:{container}:ro"]);
        foreach (var (k, v) in BaseEnv("/nuget")) { args.Add("-e"); args.Add($"{k}={v}"); }
        args.AddRange([o.Image, "timeout", "-k", "5", secs.ToString(System.Globalization.CultureInfo.InvariantCulture), "bash", "-c", command]);
        return args;
    }

    /// The resource limits and privilege drops every sandbox container gets. SandboxPreflight runs a trivial container with exactly these,
    /// so a machine whose cgroups cannot apply them is found before a run, not inside it.
    public static string[] ResourceLimitArgs(DockerSandboxOptions o) =>
    [
        "--memory", o.Memory, "--cpus", o.Cpus.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--pids-limit", o.Pids.ToString(System.Globalization.CultureInfo.InvariantCulture), "--security-opt", "no-new-privileges", "--cap-drop", "ALL",
    ];

    /// Limits, user and mounts shared by the team container and the restore containers.
    /// The shared NuGet cache is read-write only in a restore container (packages come from nuget.org, hash-checked). The team
    /// container runs agent code, so it gets the cache read-only: nothing an agent does can plant a file a later run trusts.
    private static string[] LimitArgs(DockerSandboxOptions o, string user, string worktree, string? nugetDir, bool readOnlyCache = false) =>
    [
        .. ResourceLimitArgs(o),
        .. ContainerUsers.Args(user), "--tmpfs", "/tmp:exec,mode=1777",
        "-v", $"{worktree}:{o.PathMap.ToSandbox(worktree, worktree)}", .. (nugetDir is null ? [] : new[] { "-v", $"{nugetDir}:/nuget{(readOnlyCache ? ":ro" : "")}" }), "-w", o.PathMap.ToSandbox(worktree, worktree),
    ];

    private IEnumerable<KeyValuePair<string, string>> BaseEnv() => BaseEnv(_nuget);

    private static IEnumerable<KeyValuePair<string, string>> BaseEnv(string nuget) =>
    [
        new("HOME", "/tmp/home"), new("DOTNET_CLI_HOME", "/tmp/home"), new("NUGET_PACKAGES", nuget),
        new("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), new("DOTNET_NOLOGO", "1"),
    ];

    public ValueTask DisposeAsync() => new(RemoveContainerAsync(_container));

    private async Task RemoveContainerAsync(string name)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(ContainerEngine.Name, ["rm", "-f", name], Environment.CurrentDirectory, DockerTimeout,
                DockerCliEnv(), CancellationToken.None, inheritEnvironment: false);
            // A container that never existed (start failed or was cancelled before it was created) is already gone.
            if (!r.Succeeded && !IsNoSuchContainer(r.Output))
                throw new InvalidOperationException($"{ContainerEngine.Name} rm -f failed:\n{r.Tail()}");
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (_requireCleanup || name == _container) RemovalFailed = true;
            await Console.Error.WriteLineAsync(RemovalWarning(name, e.Message));
        }
    }

    internal static bool IsNoSuchContainer(string output) =>
        output.Contains("no such container", StringComparison.OrdinalIgnoreCase)
        || output.Contains("no container with name", StringComparison.OrdinalIgnoreCase);

    /// What a person sees when a container could not be removed: which one, the command that removes it, and docker's first line.
    public static string RemovalWarning(string container, string dockerError) =>
        $"warning: could not remove sandbox container {container}; remove it with `{ContainerEngine.Name} rm -f {container}`. {dockerError.Split('\n')[0]}";

    private static string Sanitize(string s) => new(s.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());

    private static async Task<string> IdAsync(string flag, CancellationToken ct) =>
        (await ProcessRunner.RunAsync("id", [flag], Environment.CurrentDirectory, DockerTimeout, ct: ct)).Output.Trim();

    /// What the container engine's CLI needs to find the engine; secrets stay out of its env too. On Windows podman.exe also needs the
    /// user profile folders (it reads its connections from there) and SystemRoot (Windows' own libraries refuse to load without it).
    public static Dictionary<string, string> DockerCliEnv() => DockerCliEnv(Environment.GetEnvironmentVariable);

    public static readonly IReadOnlyList<string> EngineEnvNames =
    [
        "PATH", "HOME", "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "CONTAINER_HOST", "CONTAINER_CONNECTION", "XDG_RUNTIME_DIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME",
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "SystemRoot", "SystemDrive", "windir", "ProgramData", "ProgramFiles", "ComSpec", "PATHEXT",
        "TEMP", "TMP", "HOMEDRIVE", "HOMEPATH", "USERNAME", "COMPUTERNAME",
    ];

    public static Dictionary<string, string> DockerCliEnv(Func<string, string?> get)
    {
        var env = new Dictionary<string, string>();
        foreach (var name in EngineEnvNames)
            if (get(name) is { } v) env[name] = v;
        return env;
    }

    internal static Task DockerAsync(CancellationToken ct, params string[] args) => DockerAsync(ct, check: true, args);

    internal static async Task DockerAsync(CancellationToken ct, bool check, params string[] args)
    {
        var r = await ProcessRunner.RunAsync(ContainerEngine.Name, args, Environment.CurrentDirectory, DockerTimeout, DockerCliEnv(), ct, inheritEnvironment: false);
        if (check && !r.Succeeded) throw new InvalidOperationException($"{ContainerEngine.Name} {string.Join(' ', args.Take(3))} failed:\n{r.Tail()}");
    }
}

/// With a ledger, each restore window is ledgered as a verify row at stage "restore": the one
/// time a team container had network. A refused window is ledgered too, with the gate's reasons.
public sealed class DockerSandboxFactory(DockerSandboxOptions options, ILedger? ledger = null, string? runId = null) : ISandboxFactory
{
    public async Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct)
    {
        var sandbox = await DockerSandbox.StartAsync(teamId, worktree, options, ct);
        if (ledger is not null && runId is not null && sandbox.RestoreRefusal is { } refusal)
            await ledger.AppendAsync(new LedgerEvent(runId, "S2", "restore", LedgerKinds.Verify, TeamId: teamId, Outcome: "refused",
                Payload: System.Text.Json.JsonSerializer.Serialize(new { command = "dotnet restore", sandbox = sandbox.Kind, network = "none", reasons = refusal })), ct);
        else if (ledger is not null && runId is not null && sandbox.Restore is { } r)
            await ledger.AppendAsync(new LedgerEvent(runId, "S2", "restore", LedgerKinds.Verify, TeamId: teamId,
                Outcome: r.Succeeded ? "passed" : "failed",
                Payload: System.Text.Json.JsonSerializer.Serialize(new
                {
                    command = "dotnet restore", projects = sandbox.Restored, ExitCode = r.ExitCode, ms = (long)r.Duration.TotalMilliseconds, sandbox = sandbox.Kind,
                    network = "bridge", tail = r.Tail(2000),
                    skipped_install_scripts = sandbox.SkippedScripts, npm_login = sandbox.UsedNpmLogin,
                    rebuild = sandbox.Rebuild is { } rb ? new { ExitCode = rb.ExitCode, tail = rb.Tail(1000) } : null,
                })), ct);
        return sandbox;
    }
}

/// The engine CLI is Podman unless FACTORY_CONTAINER_ENGINE names another (e.g. docker).
public static class ContainerEngine
{
    public const string DefaultImage = "factory-s2-runner:latest";
    public static string Image(Func<string, string?> get) => get("FACTORY_RUNNER_IMAGE") is { Length: > 0 } i ? i : DefaultImage;

    public static string Name => Environment.GetEnvironmentVariable("FACTORY_CONTAINER_ENGINE") is { Length: > 0 } e ? e : "podman";
}
