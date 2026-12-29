namespace Factory.Harness.Sandbox;

/// Serialises heavy commands (builds, test runs, verify) across teams: CPU contention is what turns
/// a passing check into a timeout. `slots` run at once; `EnterExclusiveAsync` waits for all of them
/// to drain and keeps new ones out, for the isolated re-run of a command that timed out.
///
/// With a `MachineSlot`, full checks and isolated re-runs of separate Factory processes on one machine take turns, one at a time;
/// ordinary heavy commands only use this process's slots.
public sealed class HeavyGate(int slots, MachineSlot? machine = null) : IDisposable
{
    /// Releases the semaphores. Dispose once no command is running or waiting.
    public void Dispose() { _slots.Dispose(); _turnstile.Dispose(); }

    public static int DefaultSlots => Math.Max(1, Environment.ProcessorCount / 4);

    private readonly SemaphoreSlim _slots = new(slots, slots);
    private readonly SemaphoreSlim _turnstile = new(1, 1); // an exclusive entrant holds it, so newcomers queue behind it

    public async Task<IAsyncDisposable> EnterAsync(CancellationToken ct)
    {
        await _turnstile.WaitAsync(ct);
        _turnstile.Release();
        await _slots.WaitAsync(ct);
        return new Release(() => Free(_slots));
    }

    // Set while this async flow already holds the machine slot (a full check): its isolated re-runs must not wait on themselves.
    private static readonly AsyncLocal<bool> Holding = new();

    /// Runs `work` holding the machine-wide slot: one full check at a time across Factory processes. Per-unit commands inside it
    /// still go through the in-process slots, and its isolated re-runs do not take the machine slot a second time.
    public async Task<T> HoldMachineAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (machine is null || Holding.Value) return await work();
        using var held = await machine.AcquireAsync(ct);
        Holding.Value = true;
        try { return await work(); }
        finally { Holding.Value = false; }
    }

    private async Task<IAsyncDisposable> WithMachineAsync(Action release, CancellationToken ct)
    {
        if (machine is null || Holding.Value) return new Release(release);
        var held = await machine.AcquireAsync(ct);
        return new Release(() => { held.Dispose(); release(); });
    }

    public async Task<IAsyncDisposable> EnterExclusiveAsync(CancellationToken ct)
    {
        await _turnstile.WaitAsync(ct);
        var taken = 0;
        try
        {
            for (; taken < slots; taken++) await _slots.WaitAsync(ct);
        }
        catch
        {
            Free(_slots, taken);
            Free(_turnstile);
            throw;
        }
        try { return await WithMachineAsync(() => { Free(_slots, slots); Free(_turnstile); }, ct); }
        catch { Free(_slots, slots); Free(_turnstile); throw; }
    }

    // A command that outlives its run (a timed-out or cancelled check still unwinding) can release after the services, and so the gate, were disposed: that is not an error.
    private static void Free(SemaphoreSlim semaphore, int count = 1)
    {
        try { semaphore.Release(count); }
        catch (ObjectDisposedException) { }
    }

    private sealed class Release(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
    }
}

/// One heavy command at a time across every Factory process on this machine. It is an exclusively opened lock file,
/// so the OS drops the lock when a process dies (a crash never leaves the slot taken). Works on Linux and Windows.
public sealed class MachineSlot(string path, Func<string, Task>? onWait = null, TimeSpan? poll = null)
{
    public const string WaitMessage = "waiting for the test slot";

    public static string DefaultPath
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(string.IsNullOrEmpty(root) ? Path.GetTempPath() : root, "factory", "heavy-slot.lock");
        }
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var told = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException)
            {
                if (!told) { told = true; if (onWait is not null) await onWait(WaitMessage); }
                await Task.Delay(poll ?? TimeSpan.FromMilliseconds(200), ct);
            }
        }
    }
}

/// A sandbox that can run a command with the machine to itself (the isolated re-run of a failing test).
public interface IRunsAlone
{
    Task<ProcessResult> RunAloneAsync(string command, string workdir, TimeSpan timeout, IReadOnlyDictionary<string, string> env, CancellationToken ct);
}

/// Every command of every sandbox it hands out goes through the gate. A command that times out is
/// never taken as evidence: it is re-run once with the machine to itself, and only a second
/// timeout is reported (as one, exit 124). A command the repo's policy marks flaky (`quality.flaky`) gets the same single
/// isolated re-run after a plain failure; the second answer stands, and `onFlakyRetry` is told so the retry is never hidden.
public sealed class GatedSandboxFactory(ISandboxFactory inner, HeavyGate gate, Func<string, bool>? isFlaky = null, Func<string, Task>? onFlakyRetry = null) : ISandboxFactory, IDisposable
{
    public HeavyGate Gate => gate;

    /// The gate belongs to this factory (it is built for it and only used through it), so disposing the factory disposes the gate.
    public void Dispose() => gate.Dispose();

    public async Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) =>
        new GatedSandbox(await inner.ForTeamAsync(teamId, worktree, ct), gate, isFlaky, onFlakyRetry);

    private sealed class GatedSandbox(ICommandSandbox sandbox, HeavyGate gate, Func<string, bool>? isFlaky, Func<string, Task>? onFlakyRetry) : ICommandSandbox, IRunsAlone
    {
        public string Kind => sandbox.Kind;
        public IReadOnlyList<string>? RestoreRefusal => sandbox.RestoreRefusal;
        public string ToSandbox(string hostPath) => sandbox.ToSandbox(hostPath);
        public string ToHost(string sandboxPath) => sandbox.ToHost(sandboxPath);

        public async Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout,
            IReadOnlyDictionary<string, string> env, CancellationToken ct)
        {
            ProcessResult result;
            await using (await gate.EnterAsync(ct))
                result = await sandbox.RunAsync(command, workdir, timeout, env, ct);
            var retry = result.TimedOut || (result.ExitCode != 0 && isFlaky?.Invoke(command) == true);
            if (!retry) return result;
            if (!result.TimedOut && onFlakyRetry is not null) await onFlakyRetry(command);

            await using (await gate.EnterExclusiveAsync(ct))
                return await sandbox.RunAsync(command, workdir, timeout, env, ct);
        }

        public async Task<ProcessResult> RunAloneAsync(string command, string workdir, TimeSpan timeout,
            IReadOnlyDictionary<string, string> env, CancellationToken ct)
        {
            await using (await gate.EnterExclusiveAsync(ct))
                return await sandbox.RunAsync(command, workdir, timeout, env, ct);
        }

        public ValueTask DisposeAsync() => sandbox.DisposeAsync();
    }
}
