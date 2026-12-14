namespace Factory.Harness;

/// The python that runs designc on this machine. `python3` on Linux and macOS; on Windows usually `python` or the `py -3` launcher, and a bare
/// `python.exe` under WindowsApps is the Microsoft Store stub that opens the Store instead of running anything, so it is skipped.
/// The PATH lookup is injected (like ExecutableLookup), so every branch is testable on any OS.
public sealed record PythonCommand(string File, IReadOnlyList<string> Prefix, string Name)
{
    public IReadOnlyList<string> With(IEnumerable<string> args) => [.. Prefix, .. args];
}

public static class PythonLookup
{
    public static bool IsStoreStub(string path) =>
        path.Replace('\\', '/').Contains("/WindowsApps/", StringComparison.OrdinalIgnoreCase);

    /// `find` maps a command name to its full path or null. Order: python3, python, py -3.
    public static PythonCommand? Find(Func<string, string?> find)
    {
        foreach (var name in new[] { "python3", "python" })
            if (find(name) is { } p && !IsStoreStub(p)) return new(name, [], name);
        if (find("py") is { } py && !IsStoreStub(py)) return new("py", ["-3"], "py -3");
        return null;
    }

    public static PythonCommand? FindOnProcessPath() => Find(ExecutableLookup.FindOnProcessPath);

    /// What to say when none is found: plain, with the fix.
    public const string Missing = "no python found (tried python3, python, py -3): designc needs Python 3 with PyYAML. Install Python 3 and run: python -m pip install pyyaml";
}
