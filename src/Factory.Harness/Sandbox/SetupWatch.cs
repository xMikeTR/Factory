using System.Diagnostics;

namespace Factory.Harness.Sandbox;

/// Time a sandbox spends getting ready (container start, restore window) while a fast check is running. The check's budget is for
/// the check, not for installing packages, so FastCheck does not count this time against it; it has a limit of its own instead.
/// Flows with the async call, so a sandbox started anywhere under a check reports to that check and to no other.
public sealed class SetupWatch
{
    private static readonly AsyncLocal<SetupWatch?> Slot = new();
    private readonly object _gate = new();
    private int _open;
    private long _openedAt;
    private TimeSpan _closed;

    public static SetupWatch? Current => Slot.Value;

    /// Makes `watch` the current one for the calls started from here on, until the returned scope is disposed.
    public static IDisposable Use(SetupWatch watch)
    {
        var before = Slot.Value;
        Slot.Value = watch;
        return new Scope(() => Slot.Value = before);
    }

    /// When true, a restore whose inputs are unchanged since a restore that succeeded in this process is not run again.
    public bool ReuseRestore { get; init; }

    /// Setup time so far: finished setups plus any that is still going.
    public TimeSpan Total { get { lock (_gate) return _closed + (_open > 0 ? Stopwatch.GetElapsedTime(_openedAt) : TimeSpan.Zero); } }

    public bool InSetup { get { lock (_gate) return _open > 0; } }

    public IDisposable Enter()
    {
        lock (_gate)
        {
            if (_open++ == 0) _openedAt = Stopwatch.GetTimestamp();
        }
        return new Scope(() =>
        {
            lock (_gate)
            {
                if (--_open == 0) _closed += Stopwatch.GetElapsedTime(_openedAt);
            }
        });
    }

    private sealed class Scope(Action end) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) end(); }
    }
}
