namespace Factory.S2;

/// FACTORY_CODE_PRS: where a run's code PRs go. `host` (default): the PR host named by --github/--azdo. `local`: written under
/// .factory/runs/<id>/ as a dry run, whatever the flag; the flag then only chooses where registry approval is read from.
public static class CodePrs
{
    public const string Name = "FACTORY_CODE_PRS";
    public static readonly string[] Values = ["host", "local"];

    /// true for `local`; unset or empty is `host`. Anything else is refused with the accepted values.
    public static bool IsLocal(string? value) => value switch
    {
        null or "" or "host" => false,
        "local" => true,
        _ => throw new ArgumentException($"{Name} must be {string.Join("|", Values)}, not '{value}'"),
    };

    public static bool IsLocal() => IsLocal(Environment.GetEnvironmentVariable(Name));

    /// The PR host for code PRs: null (a dry run) when code PRs are local, else the host --github/--azdo names (null for neither).
    public static IMergedPullRequests? Host(Dictionary<string, string> opts, string repoPath, bool local) =>
        local ? null : CliOptions.PullRequestHost(opts, repoPath);

    /// The one line a run prints when code PRs are local though a host was named; null otherwise.
    public static string? StartLine(Dictionary<string, string> opts, bool local) =>
        local && (opts.ContainsKey("github") || opts.ContainsKey("azdo"))
            ? $"code PRs are local ({Name}=local): written under .factory/runs/<id>/, merges are dry-run; the PR host is used only for registry approval"
            : null;
}
