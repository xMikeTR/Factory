namespace Factory.Harness;

/// The tool calls one acting turn may make. One instance per turn. Exempt tools (check_quality)
/// are never counted, so the budget does not discourage the feedback the agent should seek.
/// At the cap the turn ends: the harness stops asking the model and verify runs on the worktree.
/// Only calls that ran count: a call refused (by the policy or by the tool) spends nothing here. Refusals have a bound
/// of their own, so an agent cannot loop on refused calls that differ.
public sealed class TurnBudget(int maxToolCalls = 15, int warnAt = 12, IReadOnlySet<string>? exempt = null, string finishTool = "declare_done", TimeSpan? idleLimit = null, TimeProvider? time = null, int maxRefusals = 10, int maxExemptCalls = 30, int maxRepeats = 3)
{
    /// A planner reads more than an implementer writes, so it gets twice the calls; the warning names the tool that ends its turn.
    public static TurnBudget ForPlanning(string submitTool) => new(30, 24, finishTool: submitTool);

    /// Exempt calls one turn may make. A turn has 15 counted calls and a useful check follows an edit, so about one check
    /// per counted call; 30 leaves room for reading the answer, fixing, and checking again, and still ends a loop within minutes.
    public const int DefaultMaxExemptCalls = 30; // keep equal to the constructor default

    /// Checks in a row on unchanged code that end the turn: the first answer is fresh, the next two repeat it with the way out.
    public const int DefaultMaxRepeats = 3; // keep equal to the constructor default

    private readonly object _gate = new();
    private int _calls;
    private int _refusals;
    private int _exemptCalls;
    private int _repeats;

    public int Calls { get { lock (_gate) return _calls; } }
    public bool Exhausted { get; private set; }

    /// Refused calls so far this turn (policy or tool).
    public int Refusals { get { lock (_gate) return _refusals; } }

    /// The turn ended because it made `maxRefusals` refused calls, not because it spent the tool-call cap.
    public bool RefusalsExhausted { get; private set; }

    /// Exempt calls made so far this turn.
    public int ExemptCalls { get { lock (_gate) return _exemptCalls; } }

    /// The turn ended because exempt tools were called `maxExemptCalls` times: they are free of the tool-call cap, not of every bound.
    public bool ExemptExhausted { get; private set; }

    /// The turn ended because the same check was asked `maxRepeats` times in a row with nothing changed in between.
    public bool RepeatsExhausted { get; private set; }

    /// A check was asked again on unchanged code. True when that was the last repeat this turn allows.
    public bool Repeated()
    {
        lock (_gate)
        {
            if (++_repeats >= maxRepeats) RepeatsExhausted = true;
            return RepeatsExhausted;
        }
    }

    /// The code changed since the last check: the run of repeats starts again.
    public void Changed() { lock (_gate) _repeats = 0; }

    /// A tool call took longer than `idleLimit`, so the prompt cache has probably expired. The turn ends without being
    /// declared done; the next turn starts fresh from the brief and the worktree.
    public bool IdleHandoff { get; private set; }

    public TimeSpan? IdleLimit => idleLimit;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _admittedAt;

    /// False when the turn is already over (calls or refusals spent): the call must not run. Nothing is counted
    /// here; a call counts once it has run and was not refused (Completed).
    public bool TryAdmit(string tool)
    {
        Interlocked.Exchange(ref _admittedAt, _time.GetTimestamp());
        lock (_gate)
        {
            if (RefusalsExhausted || ExemptExhausted || RepeatsExhausted) return false;
            return exempt?.Contains(tool) == true || !Exhausted;
        }
    }

    /// A call was refused, by the policy or by the tool. True when that was the last refusal this turn allows.
    public bool Refused()
    {
        lock (_gate)
        {
            if (++_refusals >= maxRefusals) RefusalsExhausted = true;
            return RefusalsExhausted;
        }
    }

    /// After a call ran: counts it, gives a note for the model when the warning point is reached, and the turn
    /// is over once the cap is. Null for exempt tools and for every other call.
    public string? Completed(string tool)
    {
        if (idleLimit is { } limit && _time.GetElapsedTime(Interlocked.Read(ref _admittedAt)) >= limit) IdleHandoff = true;
        if (exempt?.Contains(tool) == true)
        {
            lock (_gate) if (++_exemptCalls >= maxExemptCalls) ExemptExhausted = true;
            return null;
        }
        lock (_gate)
        {
            _calls++;
            if (_calls >= maxToolCalls) Exhausted = true;
            return _calls == warnAt
                ? $"\n\n[{maxToolCalls - _calls} calls left in this turn: write what you have and call {finishTool}]"
                : null;
        }
    }
}
