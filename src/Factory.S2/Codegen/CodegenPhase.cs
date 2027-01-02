using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Registry;
using Factory.S2.Git;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// The deterministic codegen phase (R5a). Before the planner: the pinned OpenAPI texts become C# DTOs, server interfaces and clients
/// in `{runDir}/codegen/out/<repo>/` (X3: and TypeScript types plus a thin client). After the integration branch exists they are seeded into `generated/contracts/`, where
/// they are read-only to agents (protected path) and drift-checked in integration verify.
public sealed class CodegenPhase(
    CodegenSettings codegen,
    WorkspaceSettings workspace,
    ICodeGenerator generator,
    GitWorkspace git,
    IReadOnlyDictionary<string, GitWorkspace> repoGits,
    ILedger ledger)
{
    public const string ManifestFile = "manifest.json";
    private const string BaselineFile = "codegen-baseline.json";

    public static string WorkDir(string runDir) => Path.Combine(runDir, "codegen");

    /// Null when the run goes on; a `codegen_failed` finish when generation was needed and did not happen.
    public async Task<RunFinished?> GenerateAsync(string runId, Handover handover, CancellationToken ct)
    {
        const string Stage = "codegen";
        var work = WorkDir(workspace.RunDir(runId));
        var manifestPath = Path.Combine(work, ManifestFile);

        if (!codegen.CodegenOn)
        {
            await ledger.LogAsync(runId, Stage, LedgerKinds.Codegen, outcome: "off", ct: ct);
            if (handover.ApiScenarios.Any(Codegen.hasGeneratedExamples))
                await ledger.LogAsync(runId, Stage, LedgerKinds.ApiScenariosSkipped, outcome: "skipped",
                    payload: JsonSerializer.Serialize(new { reason = "codegen off", scenarios = handover.ApiScenarios.Where(Codegen.hasGeneratedExamples).Select(a => a.Id).ToList() }), ct: ct);
            return null;
        }
        if (File.Exists(manifestPath)) // resume: what was generated stays
        {
            await ledger.LogAsync(runId, Stage, LedgerKinds.Codegen, outcome: "reused", payload: await File.ReadAllTextAsync(manifestPath, ct), ct: ct);
            return null;
        }

        var names = codegen.CodegenCsharp;
        var tsNames = codegen.CodegenTypescript;
        var bad = new List<string>();
        if (names is not null) bad.AddRange(CodegenPolicyFile.Unknown(names, workspace.RepoNames));
        if (tsNames is not null) bad.AddRange(CodegenPolicyFile.Unknown(tsNames, workspace.RepoNames, "codegen.typescript"));
        if (bad.Count > 0) throw new FactoryRejectedException(".factory/policy.yaml codegen is invalid", [.. bad]);
        FSharpOption<FSharpList<string>> Opt(IReadOnlyList<string>? l) => l is null ? FSharpOption<FSharpList<string>>.None : FSharpOption<FSharpList<string>>.Some(ListModule.OfSeq(l));
        var targets = Codegen.targets(handover, Opt(names));
        if (targets.IsError) throw new FactoryRejectedException("contracts cannot be generated", [.. targets.ErrorValue]);
        var nodeRepos = new List<string>();
        foreach (var repo in handover.Elements.Select(e => e.Repo is { } r ? r.Value : ".").Distinct().Order(StringComparer.Ordinal))
            // The base branch decides, not the working tree: an uncommitted package.json must not change what is generated.
            if (await GitFor(git, repoGits, repo).BaseHasFileAsync(workspace.BaseBranch, "package.json", ct)) nodeRepos.Add(repo);
        var tsTargets = Codegen.tsTargets(handover, Opt(tsNames), SetModule.OfSeq(nodeRepos));
        if (tsTargets.IsError) throw new FactoryRejectedException("contracts cannot be generated", [.. tsTargets.ErrorValue]);
        var list = targets.ResultValue.Concat(tsTargets.ResultValue).ToList();
        var (events, eventsFailed) = await BuildEventsAsync(runId, handover, names, tsTargets.ResultValue, nodeRepos, ct);
        if (eventsFailed is not null) return eventsFailed;
        if (NothingToGenerate(list, events))
        {
            await ledger.LogAsync(runId, Stage, LedgerKinds.Codegen, outcome: "none", ct: ct);
            return null;
        }

        // Fresh inputs and outputs every time: nothing a half-finished earlier attempt left can leak into the result.
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        var errors = new List<string>();
        foreach (var t in handover.ApiContractTexts)
        {
            if (DesigncHandoverReader.Sha256(t.Text) != t.Sha256) { errors.Add($"{t.Path} does not match its sha256 (changed after the handover was frozen)"); continue; }
            var full = Path.Combine(work, "in", t.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, t.Text, ct);
        }
        foreach (var t in list.Where(t => !File.Exists(Path.Combine(work, "in", t.Source))))
            errors.Add($"contracts_api '{t.Source}' has no frozen text in the handover");
        if (errors.Count > 0) throw new FactoryRejectedException("contracts cannot be generated", [.. errors]);

        var run = await RunGeneratorAsync(list, work, ct);
        if (run.Outcome == "generated")
        {
            // The Factory's own thin client: a pure function of the pinned operations, written next to the tool's schema.
            foreach (var t in list.Where(t => t.Language.IsTypeScript && !t.Operations.IsEmpty))
            {
                var path = Path.Combine(work, Codegen.outPath(t.Repo, t.Files.First(f => f.EndsWith(".client.ts", StringComparison.Ordinal))));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, Codegen.tsClient(t, handover.ApiContractTexts.First(x => x.Path == t.Source).Sha256), ct);
            }
        }
        var apiFiles = new List<(string Repo, string Path, string Text)>();
        if (run.Outcome == "generated")
        {
            // X4: the API behaviour tests are the Factory's own text, a pure function of the handover; no tool runs for them.
            var api = ApiScenarios.files(handover);
            if (api.IsError)
            {
                var detail = string.Join("; ", api.ErrorValue);
                await ledger.LogAsync(runId, Stage, LedgerKinds.Codegen, outcome: "failed", payload: JsonSerializer.Serialize(new { detail, commands = run.Commands }), ct: ct);
                return new RunFinished(runId, "codegen_failed", detail);
            }
            var generatedRepos = list.Select(t => t.Repo).ToHashSet(StringComparer.Ordinal);
            // E2: the property tests (idempotent) are rendered the same way, from the handover's `property_tests` and the scenario rows.
            var generated = api.ResultValue.Select(f => (f.Item1, f.Item2, f.Item3)).Concat(PropertyTests.files(handover).Concat(UpstreamProofs.files(handover)).Select(f => (f.Item1, f.Item2, f.Item3)))
                .DistinctBy(f => (f.Item1, f.Item2));
            await WriteFilesAsync(work, generated.Where(f => generatedRepos.Contains(f.Item1)), apiFiles, ct);
            await WriteFilesAsync(work, events.Files, apiFiles, ct);
        }
        if (run.Outcome == "generated")
            foreach (var f in list.SelectMany(t => t.Files.Select(f => (t, f))).Where(x => !File.Exists(Path.Combine(work, Codegen.outPath(x.t.Repo, x.f)))))
                run = new CodegenRun("failed", $"the generator reported success but did not write {Codegen.outPath(f.t.Repo, f.f)}", run.Commands);
        if (run.Outcome != "generated")
        {
            await ledger.LogAsync(runId, Stage, LedgerKinds.Codegen, outcome: run.Outcome,
                payload: JsonSerializer.Serialize(new { detail = run.Detail, commands = run.Commands }), ct: ct);
            return new RunFinished(runId, "codegen_failed", run.Detail);
        }

        var manifest = Manifest(list, work, handover, apiFiles, events.Events);
        await File.WriteAllTextAsync(manifestPath, manifest, ct);
        await ledger.LogAsync(runId, Stage, LedgerKinds.Codegen, outcome: "generated", payload: manifest, ct: ct);
        return null;
    }

    /// The event contracts (designc events.json) as files, or the RunFinished that says one cannot be generated.
    private async Task<(EventCodegen.Generated Events, RunFinished? Failed)> BuildEventsAsync(string runId, Handover handover, IReadOnlyList<string>? names, IEnumerable<Codegen.Target> tsTargets, List<string> nodeRepos, CancellationToken ct)
    {
        var events = EventCodegen.Build(handover, names, tsTargets.Select(t => t.Repo).ToHashSet(StringComparer.Ordinal), nodeRepos.ToHashSet(StringComparer.Ordinal), codegen.CodegenEventTypes);
        if (events.Errors.Count == 0) return (events, null);
        var detail = string.Join("; ", events.Errors);
        await ledger.LogAsync(runId, "codegen", LedgerKinds.Codegen, outcome: "failed", payload: JsonSerializer.Serialize(new { detail }), ct: ct);
        return (events, new RunFinished(runId, "codegen_failed", detail));
    }

    private static bool NothingToGenerate(List<Codegen.Target> list, EventCodegen.Generated events) => list.Count == 0 && events.Files.Count == 0;

    /// The external generator, or nothing when only the Factory's own files (event contracts) are wanted.
    private Task<CodegenRun> RunGeneratorAsync(List<Codegen.Target> list, string work, CancellationToken ct) =>
        list.Count == 0 ? Task.FromResult(new CodegenRun("generated", "", [])) : generator.GenerateAsync(list, work, ct);

    private static async Task WriteFilesAsync(string work, IEnumerable<(string Repo, string Path, string Text)> files, List<(string Repo, string Path, string Text)> apiFiles, CancellationToken ct)
    {
        foreach (var (repo, rel, text) in files)
        {
            var path = Path.Combine(work, Codegen.outPath(repo, rel));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text, ct);
            apiFiles.Add((repo, rel, text));
        }
    }

    /// Manifest v2: `{tools:[{name,version}], files:[{repo,path,sha256,source,source_sha256}], sources:[{path,sha256,operations,schemas}]}`,
    /// sorted: the same inputs give the same bytes.
    private static string Manifest(List<Codegen.Target> targets, string work, Handover handover, List<(string Repo, string Path, string Text)> apiFiles, IReadOnlyList<(string Repo, string Pack, string Name, string Lang)> events)
    {
        var texts = handover.ApiContractTexts.ToDictionary(t => t.Path, t => t, StringComparer.Ordinal);
        var tools = new[] { (name: "nswag", version: Codegen.nswagVersion, on: targets.Any(t => t.Language.IsCSharp)),
                            (name: "openapi-typescript", version: Codegen.openapiTypescriptVersion, on: targets.Any(t => t.Language.IsTypeScript)) }
            .Where(t => t.on).Select(t => new { t.name, t.version }).OrderBy(t => t.name, StringComparer.Ordinal).ToList();
        var files = targets
            .SelectMany(t => t.Files.Select(f => new
            {
                repo = t.Repo,
                path = f,
                sha256 = UiPreview.Sha256Hex(File.ReadAllBytes(Path.Combine(work, Codegen.outPath(t.Repo, f)))),
                source = t.Source,
                source_sha256 = texts[t.Source].Sha256,
            }))
            .Select(f => (repo: f.repo, path: f.path, row: (object)f))
            .Concat(apiFiles.Select(f =>
            {
                var scenario = handover.ApiScenarios.FirstOrDefault(a => f.Path.EndsWith("/" + ApiScenarios.idPascal(a.Id) + ".ApiScenario.g.cs", StringComparison.Ordinal));
                var row = new Dictionary<string, object?> { ["repo"] = f.Repo, ["path"] = f.Path, ["sha256"] = UiPreview.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(f.Text)) };
                if (scenario is not null) { row["source"] = scenario.Path; row["source_sha256"] = scenario.Sha256; }
                row["tool"] = "factory";
                return (repo: f.Repo, path: f.Path, row: (object)row);
            }))
            .OrderBy(f => f.repo, StringComparer.Ordinal).ThenBy(f => f.path, StringComparer.Ordinal).Select(f => f.row).ToList();
        var sources = targets.Select(t => t.Source).Distinct().Order(StringComparer.Ordinal)
            .Select(p =>
            {
                var index = OpenApiIndex.Read(texts[p].Text);
                return new
                {
                    path = p,
                    sha256 = texts[p].Sha256,
                    operations = index.Operations.Select(o => new { id = o.Id, method = o.Method, path = o.Path }).ToList(),
                    schemas = index.Schemas,
                };
            }).ToList();
        var eventRows = events.OrderBy(e => e.Repo, StringComparer.Ordinal).ThenBy(e => e.Pack, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.Ordinal)
            .Select(e => new { repo = e.Repo, pack = e.Pack, name = e.Name, lang = e.Lang }).ToList();
        return eventRows.Count == 0 ? JsonSerializer.Serialize(new { tools, files, sources }) : JsonSerializer.Serialize(new { tools, files, sources, events = eventRows });
    }

    private sealed record ManifestFileRow(string repo, string path, string? source = null);
    private sealed record ManifestOp(string? id, string method, string path);
    private sealed record ManifestSource(string path, List<ManifestOp>? operations = null, List<string>? schemas = null);
    private sealed record ManifestEvent(string repo, string pack, string name, string? lang = null);
    private sealed record ManifestDoc(List<ManifestFileRow> files, List<ManifestSource>? sources = null, List<ManifestEvent>? events = null);

    /// The generated events of `repo` as (pack, event name, language cs or ts): what the hand-written boundary check compares added types with.
    public static IReadOnlyList<(string Pack, string Name, string Lang)> BoundaryEvents(string runDir, string repo)
    {
        var path = Path.Combine(WorkDir(runDir), ManifestFile);
        if (!File.Exists(path)) return [];
        var doc = JsonSerializer.Deserialize<ManifestDoc>(File.ReadAllText(path));
        return doc?.events?.Where(e => e.repo == repo).Select(e => (e.pack, e.name, e.lang ?? "")).ToList() ?? [];
    }

    /// What the hand-written boundary check compares added code with, for one repo: the operations of the contracts the repo has generated code for,
    /// and the schema names of those whose generated code here has no server side (a server's own domain types are legitimate). Empty when the
    /// manifest lists no files for the repo.
    public static (IReadOnlyList<GeneratedBoundary.Op> Ops, IReadOnlyList<(string Source, string Name)> Dtos) BoundaryInputs(string runDir, string repo)
    {
        var path = Path.Combine(WorkDir(runDir), ManifestFile);
        if (!File.Exists(path)) return ([], []);
        var doc = JsonSerializer.Deserialize<ManifestDoc>(File.ReadAllText(path));
        var mine = doc?.files.Where(f => f.repo == repo && f.source is not null).ToList() ?? [];
        var ops = new List<GeneratedBoundary.Op>();
        var dtos = new List<(string, string)>();
        foreach (var src in doc?.sources ?? [])
        {
            var files = mine.Where(f => f.source == src.path).ToList();
            if (files.Count == 0) continue;
            ops.AddRange((src.operations ?? []).Select(o => new GeneratedBoundary.Op(src.path, o.id is null ? FSharpOption<string>.None : FSharpOption<string>.Some(o.id), o.method, o.path)));
            if (!files.Any(f => f.path.EndsWith(".Server.g.cs", StringComparison.Ordinal)))
                dtos.AddRange((src.schemas ?? []).Select(n => (src.path, n)));
        }
        return (ops, dtos);
    }

    /// What the manifest lists as generated: (repo, path, source). Empty when nothing was generated.
    public static IReadOnlyList<(string Repo, string Path, string Source)> GeneratedFiles(string runDir)
    {
        var path = Path.Combine(WorkDir(runDir), ManifestFile);
        if (!File.Exists(path)) return [];
        var doc = JsonSerializer.Deserialize<ManifestDoc>(File.ReadAllText(path));
        return doc?.files.Select(f => (f.repo, f.path, f.source ?? "")).ToList() ?? [];
    }

    /// The brief section naming the generated code for these elements (null: all), or null when there is none.
    public static string? BriefSection(Handover handover, IReadOnlyList<(string Repo, string Path, string Source)> files, IEnumerable<string>? elements = null)
    {
        if (files.Count == 0) return null;
        var lines = Codegen.briefLines(handover, ListModule.OfSeq(files.Select(f => Tuple.Create(f.Repo, f.Path, f.Source))),
            elements is null ? FSharpOption<FSharpList<string>>.None : FSharpOption<FSharpList<string>>.Some(ListModule.OfSeq(elements)));
        var section = Codegen.briefSection(lines);
        return FSharpOption<string>.get_IsSome(section) ? section.Value : null;
    }

    /// The repo's workspace; the primary one for a single-repo run and for ".".
    internal static GitWorkspace GitFor(GitWorkspace git, IReadOnlyDictionary<string, GitWorkspace> repoGits, string repo) =>
        repo != "." && repoGits.TryGetValue(repo, out var g) ? g : git;

    /// Once per run, after the integration branches exist: replace `generated/contracts/` with the generated files and commit
    /// them as the Factory's own. A resume finds the baseline and does nothing.
    public async Task SeedAsync(string runId, CancellationToken ct)
    {
        var runDir = workspace.RunDir(runId);
        var manifestPath = Path.Combine(WorkDir(runDir), ManifestFile);
        var baselinePath = Path.Combine(runDir, BaselineFile);
        if (File.Exists(baselinePath) || !File.Exists(manifestPath)) return;
        var manifest = JsonSerializer.Deserialize<ManifestDoc>(await File.ReadAllTextAsync(manifestPath, ct))!;

        var baseline = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var repo in manifest.files.Select(f => f.repo).Distinct().Order(StringComparer.Ordinal))
        {
            var repoGit = GitFor(git, repoGits, repo);
            var integration = repoGit.IntegrationPath(runId);
            var target = Path.Combine(integration, Codegen.area);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true); // a removed contract's old files go
            var source = Path.Combine(WorkDir(runDir), Codegen.outPath(repo, Codegen.area));
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var dest = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
            await repoGit.CommitPathsAsync(integration, [Codegen.area], $"factory: seed generated contracts for {runId}", ct);
            baseline[repo] = Hashes(integration);
        }
        await File.WriteAllTextAsync(baselinePath, JsonSerializer.Serialize(baseline), ct);
    }

    /// Add files the Factory wrote under `generated/contracts/` after seeding (the handler registration) to the baseline, so they are not drift.
    public static async Task AddToBaselineAsync(string runDir, string repo, string integration, CancellationToken ct)
    {
        if (Baseline(runDir) is not { } baseline) return;
        baseline[repo] = Hashes(integration).ToDictionary(kv => kv.Key, kv => kv.Value);
        await File.WriteAllTextAsync(Path.Combine(runDir, BaselineFile), JsonSerializer.Serialize(baseline), ct);
    }

    /// Repo-relative path to sha256 of every file under `generated/contracts/`.
    public static SortedDictionary<string, string> Hashes(string integration)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var dir = Path.Combine(integration, Codegen.area);
        if (Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                map[Path.GetRelativePath(integration, f).Replace('\\', '/')] = UiPreview.Sha256Hex(File.ReadAllBytes(f));
        return map;
    }

    private static Dictionary<string, Dictionary<string, string>>? Baseline(string runDir) =>
        File.Exists(Path.Combine(runDir, BaselineFile))
            ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(Path.Combine(runDir, BaselineFile)))
            : null;

    /// Per repo, the lines naming each generated file that is missing, modified or added since seeding; empty when nothing moved or nothing was seeded.
    public static IReadOnlyList<(string Repo, IReadOnlyList<string> Drift)> Drift(WorkspaceSettings workspace, GitWorkspace git, IReadOnlyDictionary<string, GitWorkspace> repoGits, string runId)
    {
        if (Baseline(workspace.RunDir(runId)) is not { } baseline) return [];
        var found = new List<(string, IReadOnlyList<string>)>();
        foreach (var (repo, hashes) in baseline.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var current = Hashes(GitFor(git, repoGits, repo).IntegrationPath(runId));
            var drift = Codegen.drift(ToMap(hashes), ToMap(current));
            if (!drift.IsEmpty) found.Add((repo, [.. drift]));
        }
        return found;
    }

    /// Seeded files of `repo` whose bytes still equal the baseline: the Factory's own, so not a change the merge judges.
    public static HashSet<string> UnchangedSeeded(string integration, string runDir, string repo)
    {
        if (Baseline(runDir) is not { } baseline || !baseline.TryGetValue(repo, out var hashes)) return [];
        var now = Hashes(integration);
        return [.. hashes.Where(kv => now.TryGetValue(kv.Key, out var h) && h == kv.Value).Select(kv => kv.Key)];
    }

    private static FSharpMap<string, string> ToMap(IEnumerable<KeyValuePair<string, string>> kvs) =>
        MapModule.OfSeq(kvs.Select(kv => Tuple.Create(kv.Key, kv.Value)));
}
