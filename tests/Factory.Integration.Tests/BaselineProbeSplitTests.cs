using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Git;
using Factory.S2.Verify;
using Xunit;

namespace Factory.Integration.Tests;

using Core = Factory.Core.Core;

/// The baseline probe on a split run: one base-branch checkout per repo, each check routed to its element's repo.
public class BaselineProbeSplitTests
{
    private const string Run = "run-probe-split";

    private static async Task Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", args, dir, TimeSpan.FromSeconds(30));
        Assert.True(r.Succeeded, r.Output);
    }

    private static async Task<string> RepoAsync(string root, string name, bool withMarker)
    {
        var repo = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await File.WriteAllTextAsync(Path.Combine(repo, "src", "keep.txt"), name);
        if (withMarker) await File.WriteAllTextAsync(Path.Combine(repo, "src", "marker.txt"), name);
        await Git(repo, "init", "-q", "-b", "main");
        await Git(repo, "config", "user.name", "factory-test");
        await Git(repo, "config", "user.email", "factory-test@localhost");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "base");
        return repo;
    }

    private static string El(string id, string? repo) => repo is null ? $$"""{"id":"{{id}}","name":"{{id}}","codeAreas":[],"risk":"low"}"""
        : $$"""{"id":"{{id}}","name":"{{id}}","codeAreas":[],"risk":"low","repo":"{{repo}}"}""";

    private static string Tm(string id, string? repo, string path) =>
        $$"""{"element":"{{id}}"{{(repo is null ? "" : $",\"repo\":\"{repo}\"")}},"failToPass":[{"kind":"acceptance","path":"{{path}}","command":"test -f src/marker.txt"}],"passToPass":[]}""";

    [Fact]
    public async Task Each_check_runs_on_its_own_repos_base_branch_and_probe_json_names_both_commits()
    {
        using var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3));
        var root = Directory.CreateTempSubdirectory("probe-split").FullName;
        var api = await RepoAsync(root, "api", withMarker: true);
        var ui = await RepoAsync(root, "ui", withMarker: false);
        var state = Path.Combine(root, "state");

        // Api's element has its test-map repo (Api) against a handover repo (Ui): the test map wins.
        // Portal names its repo only in the handover. Ghost names a repo this run does not have.
        var json = JsonNode.Parse(Core.HandoverJson(h.Handover))!.AsObject();
        json["elements"] = JsonNode.Parse($"[{El("Api", "Ui")},{El("Portal", "Ui")},{El("Ghost", "Nope")}]");
        json["tests"] = JsonNode.Parse($$"""{"elements":[{{Tm("Api", "Api", "a.spec")}},{{Tm("Portal", null, "p.spec")}},{{Tm("Ghost", null, "g.spec")}}],"unmapped":[]}""");
        var handover = Core.ParseHandover(json.ToJsonString());

        var settings = new FactorySettings(new WorkspaceSettings(api, Path.Combine(root, "registry"), "main", state), new TaskSettings(new Limits(8, 3), ["ls"]), new VerifySettings(IntegrationTestCommand: "true"), new UiSettings(), new CodegenSettings(), new MergeSettings());
        var sandboxes = new LocalSandboxFactory();
        var apiGit = new GitWorkspace(api, state, "Api");
        var uiGit = new GitWorkspace(ui, state, "Ui");
        var svc = new FactoryServices(settings, h.Ledger, h.Services.Agents, new HeuristicConfigurator(), apiGit,
            new VerifyRunner(h.Ledger, sandboxes, apiGit), sandboxes, h.Services.PullRequests, h.Reviewer,
            repoGits: new Dictionary<string, GitWorkspace> { ["Api"] = apiGit, ["Ui"] = uiGit });
        Directory.CreateDirectory(settings.Workspace.RunDir(Run));

        var before = Environment.GetEnvironmentVariable("FACTORY_PROBE");
        Environment.SetEnvironmentVariable("FACTORY_PROBE", "1");
        try
        {
            var text = await BaselineProbe.RunAsync(svc, Run, handover, Path.Combine(root, "no-handover-folder"), default);

            var probe = JsonNode.Parse(text!)!.AsObject();
            Assert.Equal("factory.probe/2", probe["schema"]!.GetValue<string>());
            var commits = probe["commits"]!.AsObject();
            Assert.Equal(["Api", "Ui"], commits.Select(c => c.Key).Order());
            Assert.Equal((await ProcessRunner.RunAsync("git", ["rev-parse", "main"], api, TimeSpan.FromSeconds(30))).Output.Trim(), commits["Api"]!.GetValue<string>());
            Assert.Equal((await ProcessRunner.RunAsync("git", ["rev-parse", "main"], ui, TimeSpan.FromSeconds(30))).Output.Trim(), commits["Ui"]!.GetValue<string>());

            string Verdict(string el) => probe["elements"]!.AsArray().Single(e => e!["element"]!.GetValue<string>() == el)!["verdict"]!.GetValue<string>();
            Assert.Equal("satisfied", Verdict("Api"));       // marker.txt exists on Api's base
            Assert.Equal("not_satisfied", Verdict("Portal")); // routed to Ui by the handover, whose base lacks it
            Assert.NotEqual("satisfied", Verdict("Ghost"));   // unknown repo: never run
            Assert.Equal(File.ReadAllText(BaselineProbe.PathOf(settings, Run)), text);

            Assert.Contains(h.Rows(LedgerKinds.Probe), r => r.Outcome == "unrouted" && r.Payload!.Contains("Nope"));
            Assert.DoesNotContain(h.Rows(LedgerKinds.Verify), r => r.Payload!.Contains("probe Ghost"));
            // Every checkout was disposed.
            Assert.Empty(Directory.GetDirectories(Path.Combine(state, "worktrees", Run), "baseline-*", SearchOption.AllDirectories));
        }
        finally { Environment.SetEnvironmentVariable("FACTORY_PROBE", before); }
    }
}
