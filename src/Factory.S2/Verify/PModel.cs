using System.Text.RegularExpressions;

namespace Factory.S2.Verify;

/// A registry holds P sources (behaviour/**), but `p check` runs a compiled model. This copies the sources into a scratch
/// directory, keeping their paths under behaviour/, so the registry itself stays clean; the factory then runs `p compile`
/// in each project's folder in the sandbox and the decision checks run there too.
///
/// Same rule as designc (renderer/pmodel.js, renderer/prun.js): every `.pproj` is its own project, a folder `<PFile>` means every
/// `.p` under it, and the commands run in the project's own folder. With no `.pproj` anywhere, one generated Model.pproj covers every `.p`.
public static class PModel
{
    public const string ProjectFile = "Model.pproj";

    /// Folders P writes or tools leave behind; never copied (designc skips the same).
    static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { "PGenerated", "POutput", "PCheckerOutput", ".git", "node_modules" };

    /// One P project in the scratch directory. `Folder` is relative to the scratch root ("" for the root); `Files` are the
    /// scratch-relative `.p` files it compiles.
    public sealed record Project(string Folder, string File, IReadOnlyList<string> Files)
    {
        public string Name => Folder.Length == 0 ? File : Folder + "/" + File;
    }

    /// One command to run: a name for the outcome, the command, and the folder it runs in.
    public sealed record Step(string Name, string Command, string WorkDir);

    /// The prepared directory, or null when the registry has no P sources.
    public static string? Prepare(string registryPath, string scratch)
    {
        var sources = Path.Combine(registryPath, "behaviour");
        if (!Directory.Exists(sources)) return null;
        var files = Walk(sources, "").Where(f => f.EndsWith(".p", StringComparison.Ordinal) || f.EndsWith(".pproj", StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (!files.Any(f => f.EndsWith(".p", StringComparison.Ordinal))) return null;

        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        Directory.CreateDirectory(scratch);
        foreach (var f in files)
        {
            var to = Path.Combine(scratch, f);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Path.Combine(sources, f), to);
        }
        if (!files.Any(f => f.EndsWith(".pproj", StringComparison.Ordinal)))
            File.WriteAllText(Path.Combine(scratch, ProjectFile),
                "<Project>\n  <InputFiles>\n"
                + string.Concat(files.Select(f => $"    <PFile>{f}</PFile>\n"))
                + "  </InputFiles>\n  <ProjectName>Model</ProjectName>\n  <OutputDir>./PGenerated</OutputDir>\n</Project>\n");
        return scratch;
    }

    static IEnumerable<string> Walk(string dir, string rel)
    {
        foreach (var f in Directory.GetFiles(dir)) yield return rel + Path.GetFileName(f);
        foreach (var d in Directory.GetDirectories(dir))
            if (!Skipped.Contains(Path.GetFileName(d)))
                foreach (var f in Walk(d, rel + Path.GetFileName(d) + "/")) yield return f;
    }

    /// The projects in a prepared directory, by path.
    public static IReadOnlyList<Project> Projects(string scratch)
    {
        var all = Directory.GetFiles(scratch, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(scratch, f).Replace('\\', '/')).ToList();
        var pFiles = all.Where(f => f.EndsWith(".p", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        return all.Where(f => f.EndsWith(".pproj", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).Select(f =>
        {
            var folder = DirOf(f);
            var listed = Regex.Matches(File.ReadAllText(Path.Combine(scratch, f)), @"<PFile>\s*([^<]*?)\s*</PFile>").Select(m => m.Groups[1].Value);
            var resolved = new List<string>();
            foreach (var entry in listed)
            {
                var n = Norm(folder + "/" + entry);
                if (n.EndsWith(".p", StringComparison.Ordinal) && !entry.EndsWith('/') && !entry.EndsWith('\\')) { if (!resolved.Contains(n)) resolved.Add(n); continue; }
                var pre = n.Length == 0 ? "" : n + "/";
                foreach (var p in pFiles) if (p.StartsWith(pre, StringComparison.Ordinal) && !resolved.Contains(p)) resolved.Add(p);
            }
            return new Project(folder, f.Substring(folder.Length == 0 ? 0 : folder.Length + 1), resolved);
        }).ToList();
    }

    /// `p compile` for every project, each in its own folder. Two project files in one folder each name theirs (`--pproj`).
    public static IReadOnlyList<Step> CompileSteps(string scratch, IReadOnlyList<Project> projects) =>
        projects.Select(p => new Step(projects.Count == 1 ? "P compile" : $"P compile [{p.Name}]",
            projects.Count(q => q.Folder == p.Folder) > 1 ? $"p compile --pproj \"{p.File}\"" : "p compile", Dir(scratch, p))).ToList();

    /// Where a P decision check runs: the compiled projects whose files declare the test case it names (`-tc <name>`), in that
    /// project's folder. A check naming no test case, or one no project declares, runs in every compiled project, so it cannot pass by
    /// being missed. The caller rolls the outcomes up: any failure fails the check.
    public static IReadOnlyList<Step> CheckSteps(string scratch, IReadOnlyList<Project> projects, string command, string label)
    {
        var tc = Regex.Match(command, @"(?:^|\s)-tc\s+(\w+)");
        var own = tc.Success ? projects.Where(p => p.Files.Any(f => Declares(Path.Combine(scratch, f), tc.Groups[1].Value))).ToList() : [];
        var targets = own.Count > 0 ? own : projects;
        return targets.Select(p => new Step(projects.Count == 1 ? label : $"{label} [{p.Name}]", command, Dir(scratch, p))).ToList();
    }

    static bool Declares(string file, string test) => Regex.IsMatch(File.ReadAllText(file), $@"(^|[^\w.])test\s+{Regex.Escape(test)}\b");
    static string Dir(string scratch, Project p) => p.Folder.Length == 0 ? scratch : Path.Combine(scratch, p.Folder);
    static string DirOf(string p) => p.Contains('/') ? p[..p.LastIndexOf('/')] : "";

    /// a/./b/../c -> a/c; backslashes (a .pproj written on Windows) count as slashes.
    static string Norm(string p)
    {
        var o = new List<string>();
        foreach (var s in p.Replace('\\', '/').Split('/')) { if (s.Length == 0 || s == ".") continue; if (s == "..") { if (o.Count > 0) o.RemoveAt(o.Count - 1); } else o.Add(s); }
        return string.Join("/", o);
    }
}
