using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core;
using Factory.Harness.Policy;

namespace Factory.Harness.Registry;

/// The versioned procedures a run used: its prompts, the S2 tool and gate policies, and the target repo's
/// .factory/policy.yaml. The hash is the identity (a changed file is a new procedure); version is the file's own
/// top-level `version:` where it declares one, else "none". Written on run_started so every trace names what ran it.
public static partial class Procedures
{
    public static IReadOnlyList<ProcedureRef> Fingerprint(string baseDirectory, string repoPath)
    {
        var refs = new List<ProcedureRef>();
        foreach (var f in Files(Path.Combine(baseDirectory, "prompts"), "*.md")) refs.Add(Ref("prompt:" + Path.GetFileNameWithoutExtension(f), f));
        foreach (var f in Files(Path.Combine(baseDirectory, "policies", "s2"), "*.yaml")) refs.Add(Ref("policy:" + Path.GetFileNameWithoutExtension(f), f));
        var target = Path.Combine(repoPath, MergePolicyFile.RelativePath);
        if (File.Exists(target)) refs.Add(Ref("target:policy", target));
        return refs.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
    }

    /// run_started payload: {"procedures":[{id, version, hash}], "policies":[{role, file, source, hash}], "engine":{name, version}}, what TraceReader reads back.
    /// `procedures`' policy:* entries are the files shipped beside the binary; `policies` and `engine` are what the tool policy in use
    /// loaded and decides with (which may be another directory, or the in-code allow-list, which has no file and a null hash).
    /// With `resumeArgs` (the `run` command line, see ResumeCommand) it also carries {"resume":{"args":[...]}}, which designc shows as the resume command.
    public static string RunStartedPayload(IReadOnlyList<ProcedureRef> refs, IReadOnlyList<string>? resumeArgs = null, IReadOnlyList<PolicyRef>? loaded = null)
    {
        var procedures = refs.Select(r => new { id = r.Id, version = r.Version, hash = r.Hash });
        var policies = (loaded ?? []).OrderBy(p => p.Role, StringComparer.Ordinal).Select(p => new { role = p.Role, file = p.File, source = p.Source, hash = p.Hash }).ToList();
        var engine = EngineOf(loaded ?? []);
        return resumeArgs is null
            ? JsonSerializer.Serialize(new { procedures, policies, engine })
            : JsonSerializer.Serialize(new { procedures, policies, engine, resume = new { args = resumeArgs } });
    }

    /// {name, version} from the refs' Engine ("agt@5.0.0"); an engine with no version (the allow-list) takes the Factory.Harness version; none loaded: "none".
    private static object EngineOf(IReadOnlyList<PolicyRef> loaded)
    {
        if (loaded.Count == 0) return new { name = "none", version = "none" };
        var parts = loaded[0].Engine.Split('@', 2);
        return new { name = parts[0], version = parts.Length > 1 ? parts[1] : PolicyRef.VersionOf(typeof(PolicyRef).Assembly) };
    }

    private static IEnumerable<string> Files(string dir, string pattern) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern) : [];

    private static ProcedureRef Ref(string id, string path)
    {
        var bytes = File.ReadAllBytes(path);
        var version = VersionLine().Match(System.Text.Encoding.UTF8.GetString(bytes));
        return new ProcedureRef(id, version.Success ? version.Groups[1].Value : "none", "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    [GeneratedRegex("""^version:\s*["']?([^"'\s#]+)""", RegexOptions.Multiline)]
    private static partial Regex VersionLine();
}
