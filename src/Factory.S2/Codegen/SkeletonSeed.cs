using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// One gap file the Factory made: the handler, the generated interface it implements, and each gap with the requirements and criteria it serves.
public sealed record SkeletonRow(string repo, string path, string element, string iface, List<SkeletonGap> gaps, string? note);
public sealed record SkeletonGap(string id, string refs);
public sealed record SkeletonReport(string subject, string reason);
public sealed record SkeletonsFile(List<SkeletonRow> rows, List<SkeletonReport> reported);

/// Skeletons with marked gaps (policy `codegen: { skeletons: on }`): once per run, after the codegen seed, a gap file for each handler the
/// design fixes, written to the integration branch and committed as the Factory's own. The rules live in Skeletons.fs; this is the I/O.
/// Off (the default), or a run without generated contracts, writes nothing and changes nothing.
public static class SkeletonSeed
{
    public const string File = "skeletons.json";

    public static string PathOf(string runDir) => Path.Combine(runDir, File);

    /// The run's gap files, or null when none were made (policy off, nothing to implement, or not seeded yet).
    public static SkeletonsFile? Load(string runDir) =>
        System.IO.File.Exists(PathOf(runDir)) ? JsonSerializer.Deserialize<SkeletonsFile>(System.IO.File.ReadAllText(PathOf(runDir))) : null;

    public static async Task SeedAsync(CodegenSettings codegen, WorkspaceSettings workspace, GitWorkspace primaryGit, IReadOnlyDictionary<string, GitWorkspace> repoGits, ILedger ledger, string runId, Handover handover, CancellationToken ct)
    {
        var runDir = workspace.RunDir(runId);
        if (!codegen.CodegenSkeletons || !codegen.CodegenOn || System.IO.File.Exists(PathOf(runDir))) return;
        if (!System.IO.File.Exists(Path.Combine(CodegenPhase.WorkDir(runDir), "manifest.json"))) return; // nothing was generated, so there is no interface to implement
        var repos = handover.Elements.Select(e => e.Repo is { } r ? r.Value : ".").Distinct().Order(StringComparer.Ordinal).ToList();

        var planned = new List<(string Repo, string Integration, GitWorkspace Git, Skeletons.Plan Plan)>();
        foreach (var repo in repos)
        {
            var git = CodegenPhase.GitFor(primaryGit, repoGits, repo);
            var integration = git.IntegrationPath(runId);
            var files = await git.RepoFilesAsync(integration, ct);
            var tree = new Skeletons.Tree(ListModule.OfSeq(files), FuncConvert.FromFunc<string, FSharpOption<string>>(p => Read(integration, p)), Read(integration, Skeletons.templatePath));
            planned.Add((repo, integration, git, Skeletons.plan(handover, repo, tree)));
        }

        var problems = planned.SelectMany(p => p.Plan.Problems.Select(x => $"{p.Repo}: {x}")).ToArray();
        if (problems.Length > 0)
        {
            await ledger.LogAsync(runId, "skeletons", LedgerKinds.Codegen, "blocked", JsonSerializer.Serialize(new { problems }), ct: ct);
            throw new FactoryRejectedException("skeleton handlers cannot be set up (codegen.skeletons is on)", problems);
        }

        var rows = new List<SkeletonRow>();
        foreach (var (repo, integration, git, plan) in planned.Where(p => !p.Plan.Items.IsEmpty || !p.Plan.Generated.IsEmpty))
        {
            var written = new List<string>();
            foreach (var item in plan.Items) { if (Write(integration, item.Path, item.Text)) { written.Add(item.Path); rows.Add(Row(repo, item)); } }
            foreach (var (path, text) in plan.Generated) if (Write(integration, path, text)) written.Add(path);
            await git.CommitPathsAsync(integration, written, $"factory: skeleton handlers for {runId}", ct);
            await CodegenPhase.AddToBaselineAsync(runDir, repo, integration, ct);
        }
        var reported = planned.SelectMany(p => p.Plan.Reported.Select(r => new SkeletonReport($"{p.Repo}: {r.Subject}", r.Reason))).ToList();
        await System.IO.File.WriteAllTextAsync(PathOf(runDir), JsonSerializer.Serialize(new SkeletonsFile(rows, reported)), ct);
        await ledger.LogAsync(runId, "skeletons", LedgerKinds.Codegen, rows.Count > 0 ? "seeded" : "none",
            JsonSerializer.Serialize(new { files = rows.Select(r => r.path), reported }), ct: ct);
    }

    private static SkeletonRow Row(string repo, Skeletons.Item item) =>
        new(repo, item.Path, item.Element, item.Interface, item.Gaps.Select(g => new SkeletonGap(g.Id, g.Refs)).ToList(),
            FSharpOption<string>.get_IsSome(item.NewProject) ? item.NewProject.Value : null);

    private static FSharpOption<string> Read(string root, string path)
    {
        var full = Path.Combine(root, path);
        return System.IO.File.Exists(full) ? FSharpOption<string>.Some(System.IO.File.ReadAllText(full)) : FSharpOption<string>.None;
    }

    /// Never overwrites: a file that is already there is left as it is.
    private static bool Write(string root, string path, string text)
    {
        var full = Path.Combine(root, path);
        if (System.IO.File.Exists(full)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, text);
        return true;
    }
}
