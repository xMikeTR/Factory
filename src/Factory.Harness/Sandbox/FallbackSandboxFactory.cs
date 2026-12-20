namespace Factory.Harness.Sandbox;

/// Tries each named sandbox in order and uses the first that starts. A failure is reported through `onSkipped`
/// (the run ledgers it) and the next is tried; a cancelled start is not a failure.
/// `local` runs agent code on the host, so it is only ever chosen by naming it alone (FACTORY_SANDBOX=local):
/// Parse refuses a list that has docker fall back to it, so a broken container engine stops the run instead.
public sealed class FallbackSandboxFactory(IReadOnlyList<(string Name, ISandboxFactory Factory)> candidates, Func<string, string, Task> onSkipped) : ISandboxFactory
{
    public static readonly IReadOnlyList<string> Known = ["docker", "local"];

    /// The ordered names from the variable; unset means docker only.
    public static IReadOnlyList<string> Parse(string? value)
    {
        var names = (value ?? "docker").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) throw new ArgumentException("FACTORY_SANDBOX: no sandbox named");
        foreach (var n in names)
            if (!Known.Contains(n)) throw new ArgumentException($"FACTORY_SANDBOX: '{n}' is not {string.Join('|', Known)}");
        if (names.Distinct().Count() != names.Length) throw new ArgumentException("FACTORY_SANDBOX: a sandbox is named twice");
        if (names.Length > 1)
            throw new ArgumentException($"FACTORY_SANDBOX: '{value}' would fall back to running agent code on the host with no isolation when docker fails. "
                + "Use docker (isolated), or name local alone to opt in to host execution: factory-s2 config set FACTORY_SANDBOX local");
        return names;
    }

    public async Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct)
    {
        var reasons = new List<string>();
        foreach (var (name, factory) in candidates)
        {
            try { return await factory.ForTeamAsync(teamId, worktree, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                reasons.Add($"{name}: {e.Message}");
                await onSkipped(name, e.Message);
            }
        }
        throw new InvalidOperationException("No sandbox could start. " + string.Join("; ", reasons)
            + (candidates.Any(c => c.Name == "local") ? "" : ". To run on the host instead (no isolation), opt in: factory-s2 config set FACTORY_SANDBOX local"));
    }
}

