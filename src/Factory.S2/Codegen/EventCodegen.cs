using Factory.Core;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2;

/// The event contracts of a handover as files (slice 4a): C# records plus a round-trip test for the repos that get C#, TypeScript
/// types for the repos that already get TS contracts. Pure: a function of the handover, the policy and the repo sets.
public static class EventCodegen
{
    public sealed record Generated(IReadOnlyList<(string Repo, string Path, string Text)> Files, IReadOnlyList<(string Repo, string Pack, string Name, string Lang)> Events, IReadOnlyList<string> Errors);

    public static readonly Generated None = new([], [], []);

    /// `csharpRepos` is the policy's `codegen.csharp` (null: every repo with a publisher or consumer that is not a Node repo);
    /// `tsRepos` are the repos that get TypeScript contracts; `types` is the policy's `codegen.events.types`.
    public static Generated Build(Handover handover, IReadOnlyList<string>? csharpRepos, IReadOnlySet<string> tsRepos, IReadOnlySet<string> nodeRepos, FSharpMap<string, string>? types)
    {
        if (handover.EventContracts.IsEmpty) return None;
        var map = types ?? MapModule.Empty<string, string>();
        var repoOf = handover.Elements.ToDictionary(e => e.Id.Value, e => e.Repo is { } r ? r.Value : ".", StringComparer.Ordinal);
        var files = new List<(string, string, string)>();
        var events = new List<(string, string, string, string)>();
        var errors = new List<string>();
        foreach (var c in handover.EventContracts.OrderBy(c => c.Pack, StringComparer.Ordinal).ThenBy(c => c.EventName, StringComparer.Ordinal))
        {
            var repos = c.Publishers.Concat(c.Consumers).Where(repoOf.ContainsKey).Select(id => repoOf[id]).Distinct().Order(StringComparer.Ordinal).ToList();
            var cs = repos.Where(r => WantsCsharp(r, csharpRepos, nodeRepos)).ToList();
            var ts = repos.Where(tsRepos.Contains).ToList();
            if (cs.Count > 0) AddCsharp(c, cs, map, files, events, errors);
            if (ts.Count > 0) AddTypescript(c, ts, map, files, events, errors);
        }
        return new Generated(files.Distinct().ToList(), events.Distinct().ToList(), errors);
    }

    private static bool WantsCsharp(string repo, IReadOnlyList<string>? csharpRepos, IReadOnlySet<string> nodeRepos) =>
        csharpRepos is null ? !nodeRepos.Contains(repo) : csharpRepos.Contains(repo);

    private static void AddCsharp(EventContract c, List<string> repos, FSharpMap<string, string> types, List<(string, string, string)> files, List<(string, string, string, string)> events, List<string> errors)
    {
        var r = EventContracts.csharp(types, c);
        if (r.IsError) { errors.AddRange(r.ErrorValue); return; }
        foreach (var repo in repos)
        {
            foreach (var f in r.ResultValue) files.Add((repo, f.Path, f.Text));
            events.Add((repo, c.Pack, c.EventName, "cs"));
        }
    }

    private static void AddTypescript(EventContract c, List<string> repos, FSharpMap<string, string> types, List<(string, string, string)> files, List<(string, string, string, string)> events, List<string> errors)
    {
        var r = EventContracts.typescript(types, c);
        if (r.IsError) { errors.AddRange(r.ErrorValue); return; }
        foreach (var repo in repos)
        {
            files.Add((repo, r.ResultValue.Path, r.ResultValue.Text));
            events.Add((repo, c.Pack, c.EventName, "ts"));
        }
    }
}
