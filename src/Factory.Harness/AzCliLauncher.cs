namespace Factory.Harness;

/// How to start the Azure CLI without a shell. On Windows `az` is `az.cmd`, which Process.Start cannot run by bare name, and
/// az.cmd only contains `"%~dp0\..\python.exe" -IBm azure.cli %*`, so run that python directly. Elsewhere `az` runs unchanged.
/// PATH, PATHEXT, OS and file test are injected so every branch is testable on any OS.
public static class AzCliLauncher
{
    public static (string File, IReadOnlyList<string> Args) Resolve(
        IEnumerable<string> args, string? path, string? pathExt, bool isWindows, Func<string, bool> exists)
    {
        if (!isWindows) return ("az", [.. args]);
        var cmd = ExecutableLookup.Find("az.cmd", path, pathExt, true, exists)
            ?? throw new InvalidOperationException("az.cmd was not found on PATH. Install the Azure CLI and make sure it is on PATH.");
        var python = cmd[..cmd.LastIndexOfAny(['\\', '/'])] + "\\..\\python.exe";
        if (!exists(python))
            throw new InvalidOperationException($"Found {cmd} but not {python}, so the Azure CLI cannot be started without a shell. Reinstall the Azure CLI.");
        return (python, ["-IBm", "azure.cli", .. args]);
    }

    public static (string File, IReadOnlyList<string> Args) ForProcess(IEnumerable<string> args) => Resolve(
        args, Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"), OperatingSystem.IsWindows(), File.Exists);

    /// True when az can be started here (on Windows: az.cmd and its python.exe both exist).
    public static bool IsAvailable()
    {
        if (!OperatingSystem.IsWindows()) return ExecutableLookup.FindOnProcessPath("az") is not null;
        try { ForProcess([]); return true; } catch (InvalidOperationException) { return false; }
    }
}
