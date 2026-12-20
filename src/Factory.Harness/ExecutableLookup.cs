namespace Factory.Harness;

/// Finding a command on the PATH the way the OS does, as pure functions (PATH, PATHEXT, OS and file test injected) so both platforms are testable anywhere.
public static class ExecutableLookup
{
    public const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD";

    /// The full path of `name`, or null. Windows: the name as given, then with each PATHEXT extension (default .COM;.EXE;.BAT;.CMD). Elsewhere: the name as given.
    public static string? Find(string name, string? path, string? pathExt, bool isWindows, Func<string, bool> exists, char? separator = null)
    {
        var sep = separator ?? (isWindows ? ';' : ':');
        var exts = !isWindows ? [""] : new[] { "" }.Concat(
            (string.IsNullOrWhiteSpace(pathExt) ? DefaultPathExt : pathExt).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
        foreach (var dir in (path ?? "").Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var ext in exts)
            {
                var candidate = dir.TrimEnd('\\', '/') + (isWindows ? "\\" : "/") + name + ext;
                if (exists(candidate)) return candidate;
            }
        return null;
    }

    public static string? FindOnProcessPath(string name) => Find(name,
        Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"), OperatingSystem.IsWindows(), File.Exists, Path.PathSeparator);

    /// What to actually start: a Windows .cmd/.bat cannot be started directly, so it goes through `cmd.exe /c`. Anything else is unchanged.
    public static (string File, IReadOnlyList<string> Args) Launch(string resolved, IEnumerable<string> args, bool isWindows) =>
        isWindows && (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            ? ("cmd.exe", ["/c", resolved, .. args])
            : (resolved, [.. args]);

    /// Resolve `file` on the PATH (Windows only; a no-op elsewhere or for a path) and wrap .cmd/.bat launchers.
    public static (string File, IReadOnlyList<string> Args) ForProcess(string file, IEnumerable<string> args)
    {
        if (OperatingSystem.IsWindows() && file == "az") return AzCliLauncher.ForProcess(args);
        if (!OperatingSystem.IsWindows() || file.IndexOfAny(['/', '\\']) >= 0) return (file, [.. args]);
        return Launch(FindOnProcessPath(file) ?? file, args, true);
    }
}
