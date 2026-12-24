using Factory.Core;

namespace Factory.S2.Verify;

public sealed partial class VerifyRunner
{
    /// The two stashed runs only ask "does it fail", so each check stops at its first failing test. Never the green verify, the p2p check
    /// or the integration run, which need every failure. Recognised runners only (`FailFast`); any other command is returned as written.
    private static string FailFastCommand(string stage, string name, string command, List<string> bailed)
    {
        if (stage is not ("red_run" or "stash_check") || FailFast.apply(command) is not { } fast) return command;
        bailed.Add(name);
        return fast.Value;
    }
}
