using System.Text.RegularExpressions;
using Factory.Core;

namespace Factory.Harness.Sandbox;

/// What a restore window restores, and the changes that stop it before the network opens.
/// Projects: every project file on disk (live5: a project outside the sln was never restored).
/// Refusals: changes since HEAD to the files `dotnet restore` reads that are off the
/// ProjectFileChange allow-list, and project paths the restore command cannot carry safely.
public sealed record RestorePlan(IReadOnlyList<string> Projects, IReadOnlyList<string> Refusals, IReadOnlyList<string>? NpmDirectories = null, string? Stamp = null)
{
    /// Directories whose package.json and lockfile `npm i` restores.
    public IReadOnlyList<string> NpmDirs => NpmDirectories ?? [];
}

public static partial class RestoreGate
{
    public const string ConfigFile = "/etc/factory/nuget.config";
    public const string NpmConfigFile = "/etc/factory/npmrc";
    public const string NuGetOrg = "https://api.nuget.org/v3/index.json";
    private static readonly string[] Skipped = ["bin", "obj", "node_modules"];

    /// HEAD is trusted: every commit the factory makes in a worktree follows a gated restore of
    /// exactly that content, and the base is what the repo's owners merged.
    /// With a private npm `feed`: a lockfile may also resolve from the registries HEAD's .npmrc and the person's file name, and a .npmrc is
    /// accepted only exactly as HEAD has it. A .npmrc HEAD has and the worktree lost is refused too: the restore uses HEAD's, never a task's.
    public static async Task<RestorePlan> PlanAsync(string worktree, CancellationToken ct, NpmFeed? feed = null)
    {
        var projects = new List<string>();
        var refusals = new List<string>();
        var npm = new List<string>();
        var person = feed is null ? [] : NpmFeed.Registries(feed.Text());
        if (feed is not null)
            foreach (var tracked in await TrackedNpmrcsAsync(worktree, ct))
                if (!File.Exists(Path.Combine(worktree, tracked)))
                    refusals.Add($"{tracked}: this task deleted it; the npm restore uses HEAD's .npmrc, because it outranks the login's own settings");
        var outside = new List<string>();
        var inputs = Inputs(worktree, worktree, outside).ToList();
        var stamp = new System.Text.StringBuilder();
        refusals.AddRange(outside.Select(d => $"{d}: a link to a folder outside the worktree; the restore does not read through it"));
        foreach (var path in inputs)
        {
            if (await LinkProblemAsync(worktree, path, ct) is { } linked)
            {
                refusals.Add(linked);
                continue;
            }
            var before = await HeadAsync(worktree, path, ct);
            var after = await File.ReadAllTextAsync(Path.Combine(worktree, path), ct);
            stamp.Append(path).Append('\0').Append(after).Append('\0');
            var errors = feed is null
                ? Factory.Core.Core.ReviewRestoreInput(path, before, after)
                : Factory.Core.Core.ReviewRestoreInput(path, before, after, (await HeadRegistriesAsync(worktree, path, ct)).Concat(person).Select(r => Tuple.Create(r.Scope, r.Url)));
            if (errors is { IsEmpty: false })
            {
                refusals.AddRange(errors);
                continue;
            }
            if (Path.GetFileName(path) == "package.json")
            {
                var dir = Path.GetDirectoryName(path)!.Replace('\\', '/');
                var lockPath = (dir.Length == 0 ? "" : dir + "/") + "package-lock.json";
                if (File.Exists(Path.Combine(worktree, lockPath)) && await LinkProblemAsync(worktree, lockPath, ct) is not null)
                    continue; // refused under its own name, above
                if (!File.Exists(Path.Combine(worktree, dir, "package-lock.json")))
                    refusals.Add($"{path}: no package-lock.json next to it; npm ci installs only with a lockfile beside it (nothing else pins what would install)");
                else if (dir.Length > 0 && !SafePath().IsMatch(dir))
                    refusals.Add($"{path}: the directory has characters the restore command does not carry (letters, digits, . _ - + / only)");
                else npm.Add(dir.Length == 0 ? "." : dir);
                continue;
            }
            if (!ProjectFileChange.isProject(Path.GetFileName(path))) continue;
            if (SafePath().IsMatch(path)) projects.Add(path);
            else refusals.Add($"{path}: the project path has characters the restore command does not carry (letters, digits, . _ - + / only)");
        }
        // A repo .npmrc outranks the login; its registry lines must be usable in the container (the login lines in it are cut out there).
        if (feed is not null)
            foreach (var (file, text) in await HeadNpmrcsAsync(worktree, npm, ct))
                refusals.AddRange(NpmFeed.RegistryProblems(file, text));
        return new RestorePlan(projects, refusals, npm, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stamp.ToString()))));
    }

    /// One restore per project, sources pinned: the image's config lists nuget.org only, and the
    /// properties override any source a project could name. Project extension imports are off:
    /// a package restored earlier must not run its targets in a restore that has network.
    public static string Command(IReadOnlyList<string> projects) =>
        $"rc=0; for p in {string.Join(' ', projects.Select(p => $"'{p}'"))}; do "
        + $"dotnet restore \"$p\" --configfile {ConfigFile} -p:RestoreSources={NuGetOrg} -p:RestoreAdditionalProjectSources= "
        + "-p:ImportProjectExtensionProps=false -p:ImportProjectExtensionTargets=false || rc=1; done; exit $rc";

    /// One `npm i` per directory: no install scripts, the registry from the image's config. `npm i` may rewrite the
    /// lockfile, so the lockfile as the worktree has it is saved first; if the install changes it, it is put back and the
    /// restore fails (drift is a decision for the repo's owners, never left behind silently).
    /// With a private feed (`login`) the person's npmrc is mounted at NpmFeed.MountPath as the user config, over the image's as the global one.
    public static string NpmCommand(IReadOnlyList<string> directories, bool login = false) =>
        $"rc=0; for d in {string.Join(' ', directories.Select(d => $"'{d}'"))}; do "
        + "(cd \"$d\" && L=$(mktemp) && cp package-lock.json \"$L\" && "
        + $"npm i --ignore-scripts --no-audit --no-fund {(login ? $"--globalconfig {NpmConfigFile} --userconfig {NpmFeed.MountPath}" : $"--userconfig {NpmConfigFile}")} && "
        + "{ cmp -s package-lock.json \"$L\" || { cp \"$L\" package-lock.json; echo \"$d: npm i changed package-lock.json: package-lock.json drifted from package.json; restored it. Fix the lockfile and commit it.\" >&2; false; }; }) || rc=1; done; exit $rc";

    /// After the restore, offline: only the allow-listed packages run their install script. Names are validated by NpmPolicyFile.
    public static string RebuildCommand(string directory, IReadOnlyList<string> packages) =>
        $"cd '{directory}' && npm rebuild {string.Join(' ', packages.Select(p => $"'{p}'"))} --offline --userconfig {NpmConfigFile}";

    /// Packages the lockfile says have an install script that `--ignore-scripts` skipped and the policy did not allow:
    /// reported, so a build that needs one is a decision for the repo's owners, not a silent gap.
    public static IReadOnlyList<string> SkippedInstallScripts(string lockfileJson, IReadOnlyList<string> allowed)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(lockfileJson);
        if (!doc.RootElement.TryGetProperty("packages", out var packages)) return [];
        return packages.EnumerateObject()
            .Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.Object
                && p.Value.TryGetProperty("hasInstallScript", out var h) && h.ValueKind == System.Text.Json.JsonValueKind.True)
            // A workspace package has no node_modules/ in its key: it is named by its path.
            .Select(p => p.Name.LastIndexOf("node_modules/", StringComparison.Ordinal) is var at and >= 0 ? p.Name[(at + "node_modules/".Length)..] : p.Name)
            .Where(n => !allowed.Contains(n)).ToList();
    }

    /// One offline rebuild per npm directory; none unless the policy names packages.
    public static IReadOnlyList<string> RebuildCommands(IReadOnlyList<string> directories, IReadOnlyList<string> packages) =>
        packages.Count == 0 ? [] : directories.Select(d => RebuildCommand(d, packages)).ToList();

    /// "dir: package" for each install script the restore skipped and the policy did not allow, read from the directories' lockfiles.
    public static async Task<IReadOnlyList<string>> SkippedInstallScriptsAsync(
        string worktree, IReadOnlyList<string> directories, IReadOnlyList<string> allowed, CancellationToken ct)
    {
        var skipped = new List<string>();
        foreach (var dir in directories)
        {
            var lockPath = (dir is "" or "." ? "" : dir + "/") + "package-lock.json";
            if (await LinkProblemAsync(worktree, lockPath, ct) is not null) continue;
            skipped.AddRange(SkippedInstallScripts(await File.ReadAllTextAsync(Path.Combine(worktree, dir, "package-lock.json"), ct), allowed)
                .Select(p => $"{dir}: {p}"));
        }
        return skipped;
    }

    /// Every restore the plan needs, as one command for the restore window.
    public static string FullCommand(RestorePlan plan) =>
        string.Join(" && ", new[] { plan.Projects.Count > 0 ? "(" + Command(plan.Projects) + ")" : null, plan.NpmDirs.Count > 0 ? "(" + NpmCommand(plan.NpmDirs) + ")" : null }.OfType<string>());

    private static IEnumerable<string> Inputs(string root, string dir, List<string> outside)
    {
        foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (ProjectFileChange.affectsRestore(rel) || PackageJsonChange.affects(rel)) yield return rel;
        }
        foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(sub);
            if (name.StartsWith('.') || Skipped.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (new DirectoryInfo(sub).LinkTarget is not null && !Inside(root, RealPath(sub)))
            {
                outside.Add(Path.GetRelativePath(root, sub).Replace('\\', '/'));
                continue;
            }
            foreach (var rel in Inputs(root, sub, outside)) yield return rel;
        }
    }

    /// Why this restore input must not be read, or null. The plan reads these files in the Factory process, so a link that leaves the worktree is
    /// refused before any read, and the message never holds content. A file that is a link is refused too, unless HEAD tracks the same link and it stays inside.
    private static async Task<string?> LinkProblemAsync(string worktree, string path, CancellationToken ct)
    {
        var full = Path.Combine(worktree, path);
        var real = RealPath(full);
        if (!Inside(worktree, real)) return $"{path}: a link to a file outside the worktree; the restore does not read through it";
        var target = new FileInfo(full).LinkTarget;
        if (target is null) return null;
        var tree = await ProcessRunner.RunAsync("git", ["ls-tree", "HEAD", "--", path], worktree, TimeSpan.FromSeconds(30), ct: ct);
        if (tree.Succeeded && tree.Output.StartsWith("120000 ", StringComparison.Ordinal) && await HeadAsync(worktree, path, ct) is { } head && head.TrimEnd('\n') == target)
            return null;
        return $"{path}: a symbolic link the base does not have; the restore reads only real files";
    }

    private static bool Inside(string root, string real)
    {
        var r = RealPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return (real.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).StartsWith(r, StringComparison.Ordinal);
    }

    /// The path with every link in it followed, one component at a time (a missing tail stays as written).
    private static string RealPath(string path, int depth = 0)
    {
        var full = Path.GetFullPath(path);
        var cur = Path.GetPathRoot(full)!;
        foreach (var part in full[cur.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            FileSystemInfo info = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (info.LinkTarget is null) continue;
            if (depth > 20) return Path.Combine(cur, "?loop");
            var t = info.LinkTarget;
            cur = RealPath(Path.IsPathRooted(t) ? t : Path.Combine(Path.GetDirectoryName(cur)!, t), depth + 1);
        }
        return cur;
    }

    /// The registries named by the .npmrc files HEAD has in the folder of `path` and above it (the nearest first): the ones npm reads for a package there.
    private static async Task<IEnumerable<(string Scope, string Url)>> HeadRegistriesAsync(string worktree, string path, CancellationToken ct)
    {
        var found = new List<(string, string)>();
        for (var dir = Path.GetDirectoryName(path)!.Replace('\\', '/'); ; dir = dir.Contains('/') ? dir[..dir.LastIndexOf('/')] : "")
        {
            if (await HeadAsync(worktree, dir.Length == 0 ? ".npmrc" : dir + "/.npmrc", ct) is { } text) found.AddRange(NpmFeed.Registries(text));
            if (dir.Length == 0) return found;
        }
    }

    /// The .npmrc files HEAD has in each of these npm directories and their parents (the ones npm could read there), as HEAD has them.
    public static async Task<IReadOnlyList<(string Path, string Text)>> HeadNpmrcsAsync(string worktree, IEnumerable<string> npmDirs, CancellationToken ct)
    {
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in npmDirs)
        {
            var dir = d == "." ? "" : d;
            while (true)
            {
                var file = dir.Length == 0 ? ".npmrc" : dir + "/.npmrc";
                if (!found.ContainsKey(file) && await HeadAsync(worktree, file, ct) is { } text) found[file] = text;
                if (dir.Length == 0) break;
                dir = dir.Contains('/') ? dir[..dir.LastIndexOf('/')] : "";
            }
        }
        return [.. found.Select(f => (f.Key, f.Value))];
    }

    /// Every .npmrc HEAD tracks.
    private static async Task<IEnumerable<string>> TrackedNpmrcsAsync(string worktree, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("git", ["ls-tree", "-r", "--name-only", "HEAD"], worktree, TimeSpan.FromSeconds(30), ct: ct);
        return r.Succeeded ? r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => Path.GetFileName(l) == ".npmrc") : [];
    }

    /// The file as HEAD has it; null when it is new, or the worktree is not a git checkout.
    private static async Task<string?> HeadAsync(string worktree, string path, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("git", ["show", $"HEAD:{path}"], worktree, TimeSpan.FromSeconds(30), ct: ct);
        return r.Succeeded ? r.Output : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_+][A-Za-z0-9._+/-]*$")]
    private static partial Regex SafePath();
}
