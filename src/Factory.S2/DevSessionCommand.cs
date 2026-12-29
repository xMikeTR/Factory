using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.S2.Git;

namespace Factory.S2;

public static class DevSessionCommand
{
    private sealed record Snapshot(int SchemaVersion, string SessionId, string Status, string Sandbox,
        string Repo, string? Worktree, string? Commit, string? Url, string? Message, DateTimeOffset UpdatedAt,
        DevSessionValidation? Validation)
    {
        [JsonIgnore]
        public bool Active => Status is "starting" or "ready";
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, string> EmptyEnvironment = new Dictionary<string, string>();

    public static async Task<int> StartAsync(string repo, string command, string portArgument, string path,
        string readinessSeconds, string revision, TextWriter output, TextWriter error, string? checkProfile = null)
    {
        repo = NormalizeRepo(repo);
        if (!Directory.Exists(repo)) throw new ArgumentException("--repo must name an existing Git repository.");
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("--command must name a foreground command.");
        if (!int.TryParse(portArgument, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1024 or > 65535)
            throw new ArgumentException("--port must be an unprivileged TCP port from 1024 through 65535.");
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Any(c => !(char.IsAsciiLetterOrDigit(c) || "/-._~".Contains(c))))
            throw new ArgumentException("--ready-path must be a plain absolute URL path, such as /health.");
        if (!int.TryParse(readinessSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 600)
            throw new ArgumentException("--ready-timeout must be from 1 through 600 seconds.");

        var mode = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")).Single();
        if (checkProfile is not null && (mode != "local" ||
            Environment.GetEnvironmentVariable("FACTORY_SANDBOX")?.Trim() != "local"))
            throw new ArgumentException("--check-profile requires explicit FACTORY_SANDBOX=local trusted mode.");
        var profile = checkProfile is null ? null : await DevSessionCheckProfile.LoadAsync(checkProfile);
        var state = StateRoot(repo);
        var id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(state, "sessions", id);
        using var owner = RunLiveness.Hold(dir) ?? throw new ArgumentException("Could not lock the development session.");
        using var cancellation = new CancellationTokenSource();
        using var control = RunControlHost.Start(dir, id, cancellation, say: error.WriteLine);
        var current = new Snapshot(1, id, "starting", mode, repo, null, null, null, null,
            DateTimeOffset.UtcNow, profile?.Initial);
        var publishLock = new object();

        void WriteSnapshot()
        {
            current = current with { UpdatedAt = DateTimeOffset.UtcNow };
            var json = Serialize(current);
            var file = Path.Combine(dir, "status.json");
            var temporary = file + ".tmp";
            File.WriteAllText(temporary, json + "\n");
            File.Move(temporary, file, overwrite: true);
            output.WriteLine(json);
            output.Flush();
        }

        void Publish(string status, string? message = null, string? url = null)
        {
            lock (publishLock)
            {
                current = current with { Status = status, Message = message, Url = url };
                if (!current.Active) current = current with { Validation = current.Validation?.AsStale() };
                WriteSnapshot();
            }
        }

        async Task RecordMonitorFailureAsync(Exception cause, CancellationToken stop)
        {
            await error.WriteLineAsync($"Live validation stopped: {cause.Message}");
            lock (publishLock)
            {
                var last = current.Validation ?? profile!.Initial;
                current = current with { Validation = last with { Status = "could_not_run", Revision = last.Revision + 1,
                    DurationMs = null, ExitCode = null, Message = "Live validation stopped unexpectedly; restart the session." } };
            }
            // The failure may be the snapshot write itself: retry briefly, and fail the session rather than leave an old result in place.
            for (var attempt = 1; ; attempt++)
            {
                try { lock (publishLock) WriteSnapshot(); return; }
                catch (Exception e) when (attempt < 25 && e is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stop);
                }
            }
        }

        Publish("starting");
        var token = cancellation.Token;
        var removalFailed = false;
        try
        {
            using var portLock = mode == "local" ? HoldLocalPort(port) : null;
            using var git = new GitWorkspace(repo, state);
            var checkout = await git.CreateDevelopmentCheckoutAsync(id, revision, token);
            current = current with { Worktree = checkout.Path, Commit = checkout.Commit };
            Publish("starting");
            var sandbox = await OpenSandboxAsync(mode, repo, state, id, checkout.Path, error, token);
            try
            {
                using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                var monitor = profile?.MonitorAsync(checkout.Path, validation =>
                {
                    lock (publishLock)
                    {
                        if (monitorCancellation.IsCancellationRequested || StopRequest.Read(dir) == StopRequest.Cancel) return;
                        current = current with { Validation = validation };
                        WriteSnapshot();
                    }
                }, monitorCancellation.Token);
                try
                {
                    using var applicationStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var application = RunApplicationAsync(sandbox, checkout.Path, command, port, path, TimeSpan.FromSeconds(seconds),
                        Publish, error, applicationStop.Token);
                    // A monitor that faults would otherwise go unseen until the app exits, leaving the last "passed" looking current.
                    if (monitor is not null && await Task.WhenAny(application, monitor) == monitor && MonitorFailure(monitor, token) is { } monitorCause)
                    {
                        try { await RecordMonitorFailureAsync(monitorCause, token); }
                        catch
                        {
                            await applicationStop.CancelAsync(); // the session is failing: do not leave the app running
                            try { await application; } catch (Exception) { }
                            throw;
                        }
                    }
                    await application;
                }
                finally
                {
                    await monitorCancellation.CancelAsync();
                    await SettleMonitorAsync(monitor);
                }
            }
            finally
            {
                await sandbox.DisposeAsync();
                removalFailed = sandbox is DockerSandbox { RemovalFailed: true };
                // Said here, never thrown from a finally (that would replace the session's own outcome); a session that otherwise ended cleanly fails below.
                if (removalFailed) await error.WriteLineAsync("The development container could not be removed.");
            }
            if (removalFailed)
            {
                Publish("failed", "The development session failed. See the Factory terminal for details.");
                return 1;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A leaked container is a failure even when the user stopped the session; the message was already printed.
            if (removalFailed)
            {
                Publish("failed", "The development session failed. See the Factory terminal for details.");
                return 1;
            }
            Publish("stopped", "Development session stopped.");
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            await error.WriteLineAsync(e.Message);
            Publish("failed", "The development session failed. See the Factory terminal for details.");
            return 1;
        }

        Publish("stopped", "The development command exited.");
        return 0;
    }

    /// Teardown wait for the monitor. Every outcome (a fault or a cancellation, including one already handled by MonitorFailure) is already
    /// reported or the session is ending, so none may escape and mask the application's own result.
    public static async Task SettleMonitorAsync(Task? monitor)
    {
        if (monitor is null) return;
        // VSTHRD003 is about a JoinableTaskFactory (UI thread) deadlock; this CLI has none, and the task is the caller's own, already running, so waiting on it here is the point.
#pragma warning disable VSTHRD003
        try { await monitor; }
#pragma warning restore VSTHRD003
        catch (Exception) { }
    }

    /// Why a finished monitor counts as failed: it faulted, or ended (cancelled by something other than the session, or returned) while the session still runs.
    public static Exception? MonitorFailure(Task monitor, CancellationToken session)
    {
        if (!monitor.IsCompleted || session.IsCancellationRequested) return null;
        return monitor.Exception?.GetBaseException() ?? new InvalidOperationException("The live validation monitor ended while the session was running.");
    }

    private static async Task RunApplicationAsync(IDevelopmentSandbox sandbox, string worktree, string command, int port,
        string path, TimeSpan readyTimeout, Action<string, string?, string?> publish, TextWriter error, CancellationToken token)
    {
        if (sandbox is DockerSandbox docker &&
            (docker.RestoreRefusal is not null || docker.Restore is { Succeeded: false } || docker.Rebuild is { Succeeded: false }))
            throw new InvalidOperationException("The runner image could not restore the development worktree.");

        var address = new Uri($"http://127.0.0.1:{port}/");
        var readyAddress = new Uri(address, path);
        var environment = new Dictionary<string, string> { ["HOST"] = "127.0.0.1", ["PORT"] = port.ToString(CultureInfo.InvariantCulture) };
        using var application = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Liveness is the process itself, not the run task: that stays incomplete while output drains after exit.
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (sandbox.Kind == "local") EnsurePortFree(port);
        var process = sandbox.RunForegroundAsync(command, environment, error.WriteLine, () => exited.TrySetResult(), application.Token);
        try
        {
            if (!await WaitForReadyAsync(sandbox, worktree, readyAddress, exited.Task, process, readyTimeout, token) || exited.Task.IsCompleted)
            {
                if (process.IsFaulted) await process; // a launch failure (a bad shell) is the answer, not a readiness timeout
                if (exited.Task.IsCompleted)
                    throw new InvalidOperationException($"The development command exited before readiness (exit {(await process).ExitCode}).");
                throw new InvalidOperationException($"The loopback readiness check did not succeed within {readyTimeout.TotalSeconds} seconds.");
            }

            token.ThrowIfCancellationRequested();
            publish("ready", sandbox.Kind == "docker" ? "The app is reachable only inside the offline runner." : null,
                sandbox.Kind == "local" ? address.AbsoluteUri : null);
            var result = await process;
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"The development command exited with code {result.ExitCode}.");
        }
        finally
        {
            if (!process.IsCompleted)
            {
                await application.CancelAsync();
                try { await process; } catch (OperationCanceledException) when (application.IsCancellationRequested) { }
            }
        }
    }

    public static int Status(string repo, string session, TextWriter output)
    {
        var (snapshot, directory) = ReadSnapshot(repo, session);
        if (snapshot.Active && RunProcessRecord.Check(directory) != RunPresence.Alive)
            snapshot = snapshot with { Status = "interrupted", Url = null, Message = "The Factory owner is no longer reachable." };
        if (snapshot.Validation is { } validation && (!snapshot.Active || StopRequest.Read(directory) == StopRequest.Cancel))
            snapshot = snapshot with { Validation = validation.AsStale() };
        output.WriteLine(Serialize(snapshot));
        return 0;
    }

    public static int Stop(string repo, string session, TextWriter output)
    {
        var (snapshot, directory) = ReadSnapshot(repo, session);
        if (!snapshot.Active || RunProcessRecord.Check(directory) != RunPresence.Alive)
        {
            output.WriteLine("The development session has no running Factory owner.");
            return 0;
        }
        try
        {
            if (StopRequest.Read(directory) != StopRequest.Cancel) StopRequest.Write(directory, StopRequest.Cancel);
        }
        catch (IOException) when (StopRequest.Read(directory) == StopRequest.Cancel) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException("Could not write the development session's stop request.", e);
        }
        output.WriteLine("Stop requested. The Factory owner will clean up its app process.");
        return 0;
    }

    private static (Snapshot Snapshot, string Directory) ReadSnapshot(string repo, string session)
    {
        repo = NormalizeRepo(repo);
        if (session.Length != 32 || session.Any(c => !(char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')))
            throw new ArgumentException("--session must be the 32-character ID printed by dev-session.");
        var directory = Path.Combine(StateRoot(repo), "sessions", session);
        try
        {
            using var file = new FileStream(Path.Combine(directory, "status.json"), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var value = JsonSerializer.Deserialize<Snapshot>(file, Json);
            if (value is not null && value.SchemaVersion == 1 && value.SessionId == session &&
                string.Equals(value.Repo, repo, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return (value, directory);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        throw new ArgumentException("No readable development session was found for this repo and ID.");
    }

    private static string Serialize(Snapshot value) => JsonSerializer.Serialize(value, Json);
    private static string NormalizeRepo(string repo) => Path.TrimEndingDirectorySeparator(ScopedWorkspace.RealPath(repo));
    private static string StateRoot(string repo)
    {
        var state = Environment.GetEnvironmentVariable("FACTORY_STATE_DIR");
        if (string.IsNullOrWhiteSpace(state)) state = Path.Combine(repo, ".factory");
        else if (!Path.IsPathFullyQualified(state)) throw new ArgumentException("Development sessions require an absolute FACTORY_STATE_DIR.");
        return Path.Combine(Path.GetFullPath(state), "development");
    }

    /// Checked right before the app command launches, after checkout and install have run with the port released. A small window
    /// remains between this check and the app's own bind; readiness also needs the launched process to be alive, but the listener's
    /// owner is not verified.
    public static void EnsurePortFree(int port)
    {
        try { BindProbe(port); }
        catch (SocketException e) { throw new InvalidOperationException($"Local port {port} is in use by another process.", e); }
    }

    private static void BindProbe(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
        else socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }

    private static IDisposable HoldLocalPort(int port)
    {
        var lockPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "factory", "dev-ports",
            port.ToString(CultureInfo.InvariantCulture));
        var portLock = RunLiveness.Hold(lockPath) ?? throw new InvalidOperationException($"A Factory session already owns local port {port}.");
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
            else socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            return portLock;
        }
        catch (SocketException e)
        {
            portLock.Dispose();
            throw new InvalidOperationException($"Local port {port} is already in use or unavailable.", e);
        }
    }

    private static async Task<IDevelopmentSandbox> OpenSandboxAsync(string mode, string repo, string state, string id,
        string worktree, TextWriter error, CancellationToken token)
    {
        if (mode == "local")
        {
            await error.WriteLineAsync("Local development runs trusted code on the host without filesystem or network isolation. Bind the app to 127.0.0.1.");
            return new LocalSandbox(worktree);
        }

        var image = ContainerEngine.Image(Environment.GetEnvironmentVariable);
        if (await SandboxPreflight.ProblemAsync([mode], localFallbackOk: false, OperatingSystem.IsWindows(),
            name => ExecutableLookup.FindOnProcessPath(name) is not null, ContainerEngine.Name,
            SandboxPreflight.RealEngine(ContainerEngine.Name), image, token) is { } problem)
            throw new InvalidOperationException(problem.ToString());

        var feed = ServiceWiring.NpmFeedFromEnvironment(("the repo", repo), ("the Factory development state folder", state));
        return await DockerSandbox.StartAsync("dev-" + id, worktree, new DockerSandboxOptions(Image: image, NpmFeed: feed), token,
            requireCleanup: true);
    }

    private static async Task<bool> WaitForReadyAsync(IDevelopmentSandbox sandbox, string worktree, Uri address,
        Task exited, Task<ProcessResult> process, TimeSpan readyTimeout, CancellationToken token)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(1) };
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(readyTimeout);
        try
        {
            while (!exited.IsCompleted && !process.IsFaulted)
            {
                if (await ProbeAsync(sandbox, worktree, address, http, startup.Token)) return true;
                // VSTHRD003 is about a JoinableTaskFactory (UI thread) deadlock; this CLI has none, and the task is the caller's own, already running, so waiting on it here is the point.
#pragma warning disable VSTHRD003
                await Task.WhenAny(exited, process, Task.Delay(250, startup.Token));
#pragma warning restore VSTHRD003
                startup.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && startup.IsCancellationRequested) { }
        return false;
    }

    private static async Task<bool> ProbeAsync(IDevelopmentSandbox sandbox, string worktree, Uri address, HttpClient http,
        CancellationToken token)
    {
        if (sandbox.Kind == "docker")
        {
            // The Node runtime is part of the runner image. The probe stays inside the same network-none sandbox.
            const string script = "const r=require(\"http\").get(process.argv[1],res=>{res.destroy();process.exit(res.statusCode>=200&&res.statusCode<300?0:1)});r.on(\"error\",()=>process.exit(1));r.setTimeout(750,()=>r.destroy());";
            return (await sandbox.RunAsync($"node -e '{script}' '{address.AbsoluteUri}'", worktree,
                TimeSpan.FromSeconds(2), EmptyEnvironment, token)).Succeeded;
        }

        try
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }
}
