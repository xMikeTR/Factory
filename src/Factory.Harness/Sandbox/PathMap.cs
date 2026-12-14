namespace Factory.Harness.Sandbox;

/// Where the worktree lives inside the container. Identity (ContainerRoot null): the container sees the worktree at its own host path, so
/// paths in commands and output mean the same thing on both sides (Linux). Otherwise the worktree is mounted at ContainerRoot (`/work` on
/// Windows, where `C:\x` is not a path in a Linux container) and paths are translated both ways here. Pure functions: a `C:\` worktree
/// is testable on any OS, which is what `windowsHost` is for (it decides the separator and the case rule of the host side).
public sealed record PathMap(string? ContainerRoot, bool WindowsHost = false)
{
    public const string WindowsRoot = "/work";

    /// Test-only: forces the mapped layout on any OS so the real containers prove it on Linux (`/work`).
    public const string ForceEnv = "FACTORY_TEST_SANDBOX_WORKDIR";

    public static PathMap Identity { get; } = new((string?)null);

    public bool IsIdentity => ContainerRoot is null;

    public static PathMap ForHost(bool isWindows, string? forced) =>
        forced is { Length: > 0 } f ? new(f.TrimEnd('/'), isWindows)
        : isWindows ? new(WindowsRoot, true)
        : Identity;

    public static PathMap ForProcess() => ForHost(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable(ForceEnv));

    private StringComparison Compare => WindowsHost ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Slashes(string p) => p.Replace('\\', '/');

    /// A host path inside `worktree` as the container sees it; a path outside the worktree is returned unchanged (it is not mounted).
    public string ToSandbox(string worktree, string hostPath)
    {
        if (ContainerRoot is null) return hostPath;
        var w = Slashes(worktree).TrimEnd('/');
        var h = Slashes(hostPath).TrimEnd('/');
        if (h.Equals(w, Compare)) return ContainerRoot;
        return h.StartsWith(w + "/", Compare) ? ContainerRoot + h[w.Length..] : hostPath;
    }

    /// A path a tool printed inside the container, as a host path; anything not under the container root (or climbing out of it) is returned unchanged.
    public string ToHost(string worktree, string sandboxPath)
    {
        if (ContainerRoot is null) return sandboxPath;
        var s = Slashes(sandboxPath).TrimEnd('/');
        if (s == ContainerRoot) return worktree;
        if (!s.StartsWith(ContainerRoot + "/", StringComparison.Ordinal)) return sandboxPath;
        var rest = s[ContainerRoot.Length..];
        if (rest.Split('/').Contains("..")) return sandboxPath;
        return worktree.TrimEnd('\\', '/') + (WindowsHost ? rest.Replace('/', '\\') : rest);
    }
}
