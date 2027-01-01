using static Factory.S2.CliOptions;

namespace Factory.S2;

using Core = Factory.Core.Core; // "Core" alone binds to the namespace Factory.Core from inside Factory.*

/// validate, dispatch and check: look at a plan or a handover before any run. No agents, no git, no model call.
public static class PlanCommands
{
    /// factory-s2 validate --handover h.json --plan plan.json: 0 valid, 1 invalid (each reason on its own line).
    public static async Task<int> ValidateAsync(CommandInput i)
    {
        var validation = Validate(i.Opts);
        if (validation.IsValid) { await i.Out.WriteLineAsync("plan is valid"); return 0; }
        await i.Out.WriteLineAsync("plan rejected:");
        foreach (var e in validation.Errors) await i.Out.WriteLineAsync($"  - {e}");
        return 1;
    }

    /// factory-s2 dispatch: the valid plan's dispatch order as JSON, or its errors on stderr and exit 1.
    public static async Task<int> DispatchAsync(CommandInput i)
    {
        var validation = Validate(i.Opts);
        if (!validation.IsValid)
        {
            foreach (var e in validation.Errors) await i.Error.WriteLineAsync($"  - {e}");
            return 1;
        }
        await i.Out.WriteLineAsync(Core.DispatchJson(Core.Dispatch(validation.Plan)));
        return 0;
    }

    /// factory-s2 check: everything `run` would refuse the handover for, as text or (--json) as JSON. 0 ok, 1 errors.
    public static async Task<int> CheckAsync(CommandInput i)
    {
        var report = await HandoverCheck.RunAsync(CheckInput(i.Args),
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? ""),
            i.Ct);
        await i.Out.WriteAsync(i.Args.Contains("--json") ? report.ToJson() + "\n" : report.ToText());
        return report.Ok ? 0 : 1;
    }
}
