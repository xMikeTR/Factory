namespace Factory.S2;

/// FACTORY_COMMANDS: the commands an agent may run (`;`-separated prefixes). A command is allowed when it equals a prefix or
/// starts with the prefix and a space (ScopedWorkspace.RunCommand), so `node --test` does not allow `node --experimental-strip-types --test x`.
public static class CommandList
{
    public const string Name = "FACTORY_COMMANDS";
    public const string DotnetDefault = "dotnet build;dotnet test;dotnet format";
    public const string NodeSuggestion = "npm test;npx vitest;node --test";

    public static string[] Split(string? value) =>
        (string.IsNullOrWhiteSpace(value) ? DotnetDefault : value).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// package.json means Node; a .sln, .slnx or .csproj (at the top, or one folder down) means dotnet.
    public static (bool Node, bool Dotnet) Detect(string repoDir)
    {
        if (!Directory.Exists(repoDir)) return (false, false);
        // A folder this user cannot read (seen when run in /tmp) counts as having no match; detection goes on with the readable ones.
        static bool Any(Func<IEnumerable<string>> list)
        {
            try { return list().Any(); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return false; }
        }
        IEnumerable<string> Subfolders()
        {
            try { return [.. Directory.EnumerateDirectories(repoDir).Where(d => !Path.GetFileName(d).StartsWith('.') && Path.GetFileName(d) != "node_modules")]; }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return []; }
        }
        bool Has(string pattern) =>
            Any(() => Directory.EnumerateFiles(repoDir, pattern))
            || Subfolders().Any(d => Any(() => Directory.EnumerateFiles(d, pattern)));
        return (File.Exists(Path.Combine(repoDir, "package.json")),
                Has("*.sln") || Has("*.slnx") || Has("*.csproj"));
    }

    /// What the wizard offers: dotnet default, the Node suggestion, or both; the person confirms or edits it.
    public static string Suggest(string repoDir) => Detect(repoDir) switch
    {
        (true, true) => DotnetDefault + ";" + NodeSuggestion,
        (true, false) => NodeSuggestion,
        _ => DotnetDefault,
    };

    /// True when the repo is Node-only but none of the listed commands is a node tool (so the agent could not run its tests).
    public static bool NodeOnlyButDotnetList(string repoDir, string? value)
    {
        var (node, dotnet) = Detect(repoDir);
        if (!node || dotnet) return false;
        return !Split(value).Any(c => c.Split(' ')[0] is "npm" or "npx" or "node" or "pnpm" or "yarn" or "tsc" or "vitest");
    }
}
