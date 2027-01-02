using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.Harness.Registry;
using YamlDotNet.Serialization;

namespace Factory.S2;

using Core = Factory.Core.Core;

/// One thing Factory would refuse a handover for. `Code` is stable, `Element` and `Decision` say what it is about when it is about one,
/// `Message` is what a run prints, `Fix` is what to do in designc (or on the command line when designc has no place for it).
public sealed record CheckIssue(string Code, string? Element, string? Decision, string Message, string Fix)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["code"] = Code };
        if (Element is not null) o["element"] = Element;
        if (Decision is not null) o["decision"] = Decision;
        o["message"] = Message;
        o["fix"] = Fix;
        return o;
    }
}

public sealed record CheckReport(IReadOnlyList<CheckIssue> Errors, IReadOnlyList<CheckIssue> Warnings)
{
    public bool Ok => Errors.Count == 0;

    public string ToJson() => new JsonObject
    {
        ["ok"] = Ok,
        ["errors"] = new JsonArray(Errors.Select(e => (JsonNode)e.ToJson()).ToArray()),
        ["warnings"] = new JsonArray(Warnings.Select(e => (JsonNode)e.ToJson()).ToArray()),
    }.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public string ToText()
    {
        var lines = new List<string>();
        foreach (var (kind, issues) in new[] { ("error", Errors), ("warning", Warnings) })
            foreach (var i in issues)
            {
                lines.Add($"{kind} {i.Code}{(i.Element is null ? "" : $" [{i.Element}]")}{(i.Decision is null ? "" : $" [{i.Decision}]")}: {i.Message}");
                lines.Add($"  fix: {i.Fix}");
            }
        lines.Add(Ok ? $"ok ({Warnings.Count} warning(s)): a run would not refuse this handover for any reason checked without a model" : $"{Errors.Count} error(s), {Warnings.Count} warning(s): a run would refuse this handover");
        return string.Join("\n", lines) + "\n";
    }
}

/// Everything `run` refuses a handover for before the planner starts, as functions returning issues. `run` throws when they return
/// errors (CliOptions.Require*, the planner's preflight); `check` collects them all. One rulebook: neither side holds a rule of its own.
public static class HandoverChecks
{
    public const string ReaderError = "READER_ERROR";
    public const string StaleCode = "STALE_HANDOVER";
    public const string NoAgentContract = "NO_AGENT_CONTRACT";
    public const string UiPreviewUntrusted = "UI_PREVIEW_UNTRUSTED";
    public const string RepoNpmrc = "REPO_NPMRC_UNUSED";
    public const string UnprovenCriteria = "ACCEPTANCE_WITHOUT_CHECKS";
    public const string AcceptanceChecksUnknown = "ACCEPTANCE_CHECKS_UNKNOWN";

    /// The docker sandbox refuses a restore when the repo has its own .npmrc and FACTORY_NPMRC is not set; saying so before a run costs nothing.
    public static async Task<CheckIssue?> RepoNpmrcAsync(string repo, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        if (env.GetValueOrDefault("FACTORY_NPMRC") is { Length: > 0 }) return null;
        if (!FallbackSandboxFactory.Parse(env.GetValueOrDefault("FACTORY_SANDBOX") is { Length: > 0 } s ? s : null).Contains("docker")) return null;
        var r = await ProcessRunner.RunAsync("git", ["ls-files", "--", ".npmrc", "*/.npmrc"], repo, TimeSpan.FromSeconds(30), ct: ct);
        var files = r.Succeeded ? r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => Path.GetFileName(l) == ".npmrc").ToList() : [];
        return files.Count == 0 ? null : new CheckIssue(RepoNpmrc, null, null,
            $"the repo has its own .npmrc ({string.Join(", ", files)}); the sandbox's restore does not use it and refuses it unless FACTORY_NPMRC is set",
            "factory-s2 config set FACTORY_NPMRC <path of your npmrc>   (see docs/sandbox.md, Private npm feed)");
    }
    public const string CodegenClash = "CODEGEN_CONTRACT_CLASH";
    public const string EventContractError = "EVENT_CONTRACT_CANNOT_BE_GENERATED";
    public const string UiContractMissing = "UI_CONTRACT_MISSING";
    public const string UiSkippedReason = "no_contract";

    /// A newer frozen handover of the same item exists in the registry (null when this is the newest, names no item or is not under one).
    public static CheckIssue? Stale(string handoverArg, string? registryPath)
    {
        if (!Directory.Exists(handoverArg)) return null;
        if (StaleHandover.NewerThan(handoverArg, registryPath) is not { } newer) return null;
        var item = StaleHandover.ItemOf(handoverArg) ?? "the same item";
        return new CheckIssue(StaleCode, null, null, StaleHandover.Message(newer, item),
            $"Build from the newer handover {newer}. If this one is the one you want, freeze the item again in designc (it becomes the newest), or run with --{StaleHandover.Flag}.");
    }

    /// The handover's references against the flags and `designc.json`; the paths and where each came from are for the log of a run.
    public static (List<CheckIssue> Errors, IReadOnlyDictionary<string, string> Paths, IReadOnlyDictionary<string, string> Sources) References(
        Handover handover, string[] args, string? repoPath, string? registryPath)
    {
        var flags = CliOptions.ReferenceFlags(args);
        var merged = ReferenceBindings.Merge(handover.References, flags.Bindings, registryPath);
        var checkedRefs = ReferenceBindings.Check(handover.References, merged.Bindings, repoPath);
        var errors = flags.Problems.Concat(checkedRefs.Problems).Select(p => new CheckIssue(p.Code, p.Key, null, p.Message, ReferenceFix(p))).ToList();
        return (errors, checkedRefs.Paths, merged.Sources);
    }

    private static string ReferenceFix(ReferenceBindings.Problem p) => p.Code switch
    {
        "REFERENCE_UNBOUND" => $"In designc: Settings → references, set the folder of '{p.Key}'. (On the command line: --reference {p.Key}=<folder>.)",
        "REFERENCE_PATH_MISSING" => $"In designc: Settings → references, point '{p.Key}' at an existing folder (a relative path is relative to the registry folder).",
        "REFERENCE_INSIDE_REPO" => $"In designc: Settings → references, point '{p.Key}' at a folder outside the repo being built.",
        "REFERENCE_UNKNOWN_KEY" => $"Drop the binding for '{p.Key}': the handover has no such reference. In designc: Settings → references.",
        _ => "Write the flag as --reference key=path.",
    };

    /// Why the handover cannot be planned (PlanPreflight, the same function the planner stage calls).
    public static List<CheckIssue> Preflight(Handover handover) =>
        Core.PlanPreflightIssues(handover).Select(i => new CheckIssue(i.Code, i.Element is { } e ? e.Value : null, i.Decision is { } d ? d.Value : null, i.Message, i.Fix)).ToList();

    /// A UI criterion in this run's scope with a case that has no check of its own (designc generated it as a skipped test, so it proves nothing). An error:
    /// `run` refuses it before any model call (exit 4). Null when none, or when the handover does not record its checks (that is `ChecksUnknown`).
    public static CheckIssue? Unproven(Handover handover) =>
        Core.UnprovenCriteriaRefusal(handover) is { } text
            ? new CheckIssue(UnprovenCriteria, null, null, text.Split('\n')[0..^1].Aggregate((a, b) => a + " " + b), "In designc: Send off pane, \"Draft the missing checks\", then freeze the handover again.")
            : null;

    /// The handover has acceptance specs but does not say which cases have checks (frozen before designc recorded it). A warning, never a block.
    public static CheckIssue? ChecksUnknown(Handover handover) =>
        Core.AcceptanceChecksNote(handover) is { } note ? new CheckIssue(AcceptanceChecksUnknown, null, null, note, "In designc: freeze the handover again with a version that records acceptance checks.") : null;

    /// FACTORY_CONTRACTS: `off`, `warn` (the default) or `require`. The issue is an error under `require`, else a warning; null when none.
    public static (CheckIssue? Issue, bool IsError) Contracts(Handover handover, string? mode)
    {
        mode = string.IsNullOrWhiteSpace(mode) ? "warn" : mode.Trim().ToLowerInvariant();
        if (mode is not ("off" or "warn" or "require")) throw new ArgumentException($"FACTORY_CONTRACTS must be off, warn or require, not '{mode}'");
        if (mode == "off" || handover.Uncovered.IsEmpty) return (null, false);
        var uncovered = handover.Uncovered.ToArray();
        const string fix = "In designc: compile contracts for these agents, then freeze again.";
        return mode == "require"
            ? (new CheckIssue(NoAgentContract, null, null, string.Join("; ", uncovered.Select(a => $"{a} has no compiled contract")), fix), true)
            : (new CheckIssue(NoAgentContract, null, null, $"no compiled contract for {string.Join(", ", uncovered)} (FACTORY_CONTRACTS=require refuses this)", fix), false);
    }

    /// In-scope UI elements the handover has no screen for (`ui_unchecked`), so no `ui:` check will run for them: a warning, or an error when the
    /// registry requires UI (`ui_required`). Judged by `ui_unchecked` itself: a handover with some screens can still leave other elements unchecked.
    /// `check` and `run` both call this, so they cannot disagree. Null when every UI element has a screen (or the handover names none).
    public static (CheckIssue Issue, bool IsError)? UiContract(Handover handover)
    {
        if (handover.UiUnchecked.IsEmpty) return null;
        var elements = string.Join(", ", handover.UiUnchecked);
        return handover.UiRequired
            ? (new CheckIssue(UiContractMissing, null, null, $"UI is required by the registry, but the handover has no UI contract for {elements}",
                "In designc: add the screen spec for these elements, then freeze again."), true)
            : (new CheckIssue(UiContractMissing, null, null, $"UI checks will not run: the handover has no UI contract for {elements}",
                "In designc: add the screen spec for these elements, then freeze again."), false);
    }

    /// The `ui_skipped` ledger payload (one row per run): the elements no page was checked for.
    public static string UiSkippedPayload(Handover handover) =>
        JsonSerializer.Serialize(new { elements = handover.UiUnchecked.ToArray(), reason = UiSkippedReason });

    /// The run report's section for the `ui_skipped` row, or null when the run has none.
    public static string? UiSkippedSection(IEnumerable<LedgerEvent> rows)
    {
        var row = rows.FirstOrDefault(r => r.Kind == LedgerKinds.UiSkipped && r.Payload is not null);
        if (row is null) return null;
        using var doc = JsonDocument.Parse(row.Payload!);
        var elements = doc.RootElement.TryGetProperty("elements", out var e) ? e.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToArray() : [];
        return $"### UI checks did not run\nNo UI contract for {string.Join(", ", elements)}: no page of these was checked.\n";
    }

    /// An event whose payload has no generated form (unknown type, a name that is not an identifier, a collision): the message names the field.
    public static List<CheckIssue> Events(Handover handover, Microsoft.FSharp.Collections.FSharpMap<string, string>? types) =>
        EventCodegen.Build(handover, null, new HashSet<string>(), new HashSet<string>(), types).Errors
            .Select(e => new CheckIssue(EventContractError, null, null, e, "In designc: fix the event's fields (the message names the field), then freeze again.")).ToList();

    /// Generated contract code that would clash (two OpenAPI files with one stem in a repo): `run` refuses it before the planner.
    public static List<CheckIssue> Codegen(Handover handover, IReadOnlyList<string>? csharpRepos)
    {
        var names = csharpRepos is null ? Microsoft.FSharp.Core.FSharpOption<Microsoft.FSharp.Collections.FSharpList<string>>.None
            : Microsoft.FSharp.Core.FSharpOption<Microsoft.FSharp.Collections.FSharpList<string>>.Some(Microsoft.FSharp.Collections.ListModule.OfSeq(csharpRepos));
        var targets = Factory.Core.Codegen.targets(handover, names);
        return targets.IsError
            ? targets.ErrorValue.Select(e => new CheckIssue(CodegenClash, null, null, e, "In designc: rename one of the contracts so their file stems differ, then freeze again.")).ToList()
            : [];
    }
}

/// `factory-s2 check`: the whole list of reasons a run would refuse a handover, with zero model calls.
public static class HandoverCheck
{
    public sealed record Input(string? Handover, string? Elements, string? HandoverYaml, string? Registry, string? Repo, string[] Args, string? StagingRoot = null);

    public static async Task<CheckReport> RunAsync(Input input, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var errors = new List<CheckIssue>();
        var warnings = new List<CheckIssue>();
        string? staged = null;
        try
        {
            var path = input.Handover;
            if (input.Elements is not null || input.HandoverYaml is not null)
            {
                if (path is not null) throw new ArgumentException("give a handover directory, or --elements with --handover-yaml, not both");
                if (input.Elements is null || input.HandoverYaml is null) throw new ArgumentException("--elements and --handover-yaml go together");
                path = staged = Stage(input.Elements, input.HandoverYaml, input.StagingRoot);
            }
            if (path is null) throw new ArgumentException("usage: factory-s2 check <handover dir | handover.json> [--registry r] [--repo .] [--reference key=path] [--json]  (or --elements e.json --handover-yaml h.yaml)");
            var isDir = Directory.Exists(path);
            if (!isDir && !File.Exists(path)) throw new ArgumentException($"{path} is neither a handover directory nor a handover file");

            // Stale first: it needs only the manifest, so it is reported even when the reader refuses.
            if (HandoverChecks.Stale(path, input.Registry) is { } stale) warnings.Add(stale);

            Handover handover;
            try
            {
                handover = isDir
                    ? await new Factory.Harness.Registry.DesigncHandoverReader().LoadAsync(path, S2Config.Default, ct)
                    : Core.ParseHandover(await File.ReadAllTextAsync(path, ct));
            }
            catch (FactoryRejectedException e)
            {
                errors.AddRange(e.Errors.Select(m => new CheckIssue(HandoverChecks.ReaderError, null, null, m,
                    "In designc: freeze the handover again (a file edited after the freeze is not accepted); fix the item if the message names its content.")));
                return new CheckReport(errors, warnings);
            }

            var (refErrors, _, _) = HandoverChecks.References(handover, input.Args, input.Repo, input.Registry);
            errors.AddRange(refErrors);
            errors.AddRange(HandoverChecks.Preflight(handover));
            if (HandoverChecks.Unproven(handover) is { } unproven) errors.Add(unproven);
            if (HandoverChecks.ChecksUnknown(handover) is { } unknown) warnings.Add(unknown);
            var (contract, contractIsError) = HandoverChecks.Contracts(handover, env.GetValueOrDefault("FACTORY_CONTRACTS"));
            if (contract is not null) (contractIsError ? errors : warnings).Add(contract);
            if (HandoverChecks.UiContract(handover) is var (uiIssue, uiIsError)) (uiIsError ? errors : warnings).Add(uiIssue);
            errors.AddRange(UiRouteCheck.Errors(handover));
            warnings.AddRange(UiRouteCheck.Advisories(handover));

            if (input.Repo is { } npmrcRepo && Directory.Exists(npmrcRepo) && await HandoverChecks.RepoNpmrcAsync(npmrcRepo, env, ct) is { } npmrcIssue) warnings.Add(npmrcIssue);

            if (isDir && !handover.Ui.IsEmpty)
            {
                var (problems, _) = await HandoverInput.UiPreviewProblemsAsync(handover, path, Path.Combine(Path.GetTempPath(), "unused"), ct);
                errors.AddRange(problems.Select(p => new CheckIssue(HandoverChecks.UiPreviewUntrusted, null, null, p,
                    "In designc: approve the screen's previews again, then freeze again.")));
            }

            if (!string.Equals(env.GetValueOrDefault("FACTORY_CODEGEN"), "off", StringComparison.OrdinalIgnoreCase))
            {
                var policy = input.Repo is { } repo && Directory.Exists(repo) ? CodegenPolicyFile.Load(Path.GetFullPath(repo)) : null;
                errors.AddRange(HandoverChecks.Codegen(handover, policy?.Csharp));
                errors.AddRange(HandoverChecks.Events(handover, policy?.EventTypes));
                warnings.AddRange(UiClientCheck.Advisories(handover));
            }

            return new CheckReport(errors, warnings);
        }
        finally
        {
            if (staged is not null) try { Directory.Delete(staged, recursive: true); } catch (IOException) { }
        }
    }

    /// `--elements e.json --handover-yaml h.yaml`: a temp handover directory, so the one reader reads it. The elements file is placed where the
    /// yaml's `elements:` names it (default elements.json); every other file the yaml lists is copied from beside the yaml when it exists.
    private static string Stage(string elements, string yaml, string? root)
    {
        if (!File.Exists(elements)) throw new ArgumentException($"--elements {elements} does not exist");
        if (!File.Exists(yaml)) throw new ArgumentException($"--handover-yaml {yaml} does not exist");
        var dir = Path.Combine(root ?? Path.GetTempPath(), "factory-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.Copy(yaml, Path.Combine(dir, "handover.yaml"));
        var manifest = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(File.ReadAllText(yaml)) ?? [];
        var target = manifest.GetValueOrDefault("elements") as string ?? "elements.json";
        Place(dir, target, elements);
        var beside = Path.GetDirectoryName(Path.GetFullPath(yaml))!;
        if (manifest.GetValueOrDefault("files") is IEnumerable<object?> files)
            foreach (var rel in files.OfType<Dictionary<object, object?>>().Select(f => f.GetValueOrDefault("path") as string).OfType<string>())
                if (rel != target && File.Exists(Path.Combine(beside, rel))) Place(dir, rel, Path.Combine(beside, rel));
        return dir;
    }

    private static void Place(string dir, string rel, string from)
    {
        var to = Path.GetFullPath(Path.Combine(dir, rel));
        if (!to.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new ArgumentException($"{rel} points outside the handover");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to, overwrite: true);
    }
}
