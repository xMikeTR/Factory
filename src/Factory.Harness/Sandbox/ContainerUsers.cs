using System.Text.RegularExpressions;

namespace Factory.Harness.Sandbox;

/// Who the container's process is. Files it writes into the mounted worktree must be removable from the host afterwards.
/// FACTORY_CONTAINER_USER (`uid:gid`, or `keep-id`, podman's mapping of the host user) wins; else the host's own ids on Linux;
/// else `0:0` on Windows (the podman machine maps container root onto the Windows user; `factory-s2 setup --section sandbox` tests that and stores a working value).
public static partial class ContainerUsers
{
    public const string KeepId = "keep-id";

    /// null for a usable value, else why not (and what is accepted). The value ends up in a command line, so nothing else passes.
    public static string? Problem(string value) =>
        value == KeepId || Numeric().IsMatch(value) ? null : $"FACTORY_CONTAINER_USER must be uid:gid (for example 1000:1000) or {KeepId}, not '{value}'";

    public static async Task<string> ResolveAsync(string? configured, bool isWindows, Func<string, Task<string>> id)
    {
        if (configured is { Length: > 0 })
            return Problem(configured) is { } why ? throw new ArgumentException(why) : configured;
        return isWindows ? "0:0" : $"{await id("-u")}:{await id("-g")}";
    }

    /// The docker run flags for a resolved user.
    public static string[] Args(string user) => user == KeepId ? ["--userns", "keep-id"] : ["--user", user];

    [GeneratedRegex(@"^\d+:\d+$")]
    private static partial Regex Numeric();
}
