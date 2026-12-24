using System.Text.Json;
using Factory.Core;
using Factory.Harness.Registry;

namespace Factory.S2;

/// Seeds the handover's frozen acceptance specs (and the fixtures they import) into the integration branch of the repo that holds the UI,
/// once, by the Factory: the same way UiContractSeed seeds the ui-contract files. The run's own copy (`{runDir}/acceptance-specs`, hash-checked
/// at freeze) is the source. A file the repo already holds with identical bytes is left alone. One that differs is replaced when the repo shows
/// the Factory seeded exactly those bytes earlier (GitWorkspace.SeededCopyAsync: the seed record committed beside it, else git history), and
/// is otherwise a refusal, because the repo would then be judged against a spec the design never approved. Each seeded file gets a record,
/// `<spec path>.seed.json`, committed in the same commit: the Factory's PRs are squash-merged, which drops the seed commit, and the record
/// is what a later run (on any machine) reads. One record per spec, so two change branches seeding different specs never touch the same file.
/// A person can edit a record as easily as a spec; it is evidence against accident, not against a determined forger. The drift check (FrozenSpecsChangedAsync) keeps judging them afterwards,
/// and `tests/acceptance/**` is a protected path, so agents cannot touch them.
public static class AcceptanceSeed
{
    /// Returns the paths of earlier Factory-seeded copies it replaced (the caller logs them).
    public static async Task<IReadOnlyList<string>> SeedAsync(Git.GitWorkspace git, string runId, string integration, Handover handover, string runDir, CancellationToken ct)
    {
        var source = HandoverInput.RunSpecsFolder(runDir);
        var written = new List<string>();
        var replaced = new List<string>();
        var refused = new List<string>();
        var identical = new List<AcceptanceSpec>();
        foreach (var spec in handover.AcceptanceSpecs)
        {
            var from = Path.Combine(source, spec.Path);
            if (!File.Exists(from))
                throw new FactoryRejectedException("a frozen acceptance spec is missing from the run", [$"{spec.Path} (expected at {from}); freeze the handover directory again with 'run --handover <dir>'"]);
            var to = Path.Combine(integration, spec.Path);
            if (!File.Exists(to)) { written.Add(spec.Path); continue; }
            if (DesigncHandoverReader.Hash16(await File.ReadAllTextAsync(to, ct)) == spec.Hash) { identical.Add(spec); continue; }
            var (unchanged, whyNot) = await git.SeededCopyAsync(integration, spec.Path, spec.Hash, ct);
            if (unchanged) { identical.Add(spec); continue; } // git's copy is the frozen one; only this folder's line endings differ
            if (whyNot is null) { written.Add(spec.Path); replaced.Add(spec.Path); }
            else refused.Add($"{spec.Path}: {whyNot}");
        }
        if (refused.Count > 0)
            throw new FactoryRejectedException("the repository already holds acceptance specs that differ from the frozen ones",
                [.. refused, "nothing was started and nothing was overwritten: rename or delete those files on the base branch and commit that (the run seeds its own frozen copies), then start again with a new run id"]);
        foreach (var path in written)
        {
            var to = Path.Combine(integration, path);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            await File.WriteAllTextAsync(to, await File.ReadAllTextAsync(Path.Combine(source, path), ct), ct);
        }
        // A file already committed with exactly the frozen bytes gets a record too when it has none, so a later run can replace it after a squash
        // merge: nothing is lost by it (the bytes are the Factory's), and it is not written for a file git does not hold clean.
        var records = new List<string>(written);
        foreach (var spec in identical)
            if (!await HasRecordAsync(integration, spec, ct) && await git.IsCommittedCleanAsync(integration, spec.Path, ct)) records.Add(spec.Path);
        foreach (var path in records)
        {
            var hash = handover.AcceptanceSpecs.First(a => a.Path == path).Hash;
            await File.WriteAllTextAsync(Path.Combine(integration, RecordPath(path)), RecordText(path, hash), ct);
        }
        if (records.Count > 0) await git.CommitPathsAsync(integration, [.. records, .. records.Select(RecordPath)], $"{Git.GitWorkspace.AcceptanceSeedSubject}{runId}", ct);
        return replaced;
    }

    /// Where a spec's seed record lives: beside it, under tests/acceptance/ (a protected path, so agents cannot write it).
    public static string RecordPath(string specPath) => specPath + Factory.Harness.Registry.AcceptanceFiles.RecordSuffix;

    /// The record's text, the same for the same spec and hash on every machine and run.
    public static string RecordText(string specPath, string hash) =>
        JsonSerializer.Serialize(new { version = 1, path = specPath, hash }) + "\n";

    /// The hash a record says the Factory wrote, or null when the text is not a version 1 record for this path.
    public static string? ParseRecord(string text, string specPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            return r.ValueKind == JsonValueKind.Object
                && r.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n == 1
                && r.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == specPath
                && r.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } hash
                ? hash : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task<bool> HasRecordAsync(string integration, AcceptanceSpec spec, CancellationToken ct)
    {
        var file = Path.Combine(integration, RecordPath(spec.Path));
        return File.Exists(file) && ParseRecord(await File.ReadAllTextAsync(file, ct), spec.Path) == spec.Hash;
    }

    /// The frozen paths whose bytes in the integration worktree still equal the frozen hash: the Factory's own files, not a change to judge.
    /// A record counts as the Factory's own only when it says exactly the frozen hash for that spec; any other record stays a change to judge.
    public static HashSet<string> UnchangedSeeded(string integration, Handover handover)
    {
        var seeded = handover.AcceptanceSpecs.Where(a => File.Exists(Path.Combine(integration, a.Path))
            && DesigncHandoverReader.Hash16(File.ReadAllText(Path.Combine(integration, a.Path))) == a.Hash).ToList();
        var own = seeded.Select(a => a.Path).ToHashSet();
        foreach (var a in seeded)
        {
            var record = Path.Combine(integration, RecordPath(a.Path));
            if (File.Exists(record) && ParseRecord(File.ReadAllText(record), a.Path) == a.Hash) own.Add(RecordPath(a.Path));
        }
        return own;
    }
}
