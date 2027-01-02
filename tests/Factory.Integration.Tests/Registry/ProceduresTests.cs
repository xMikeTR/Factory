using System.Security.Cryptography;
using System.Text;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

public class ProceduresTests
{
    private static (string Base, string Repo) Layout()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2-procedures-" + Guid.NewGuid().ToString("N"));
        string bin = Path.Combine(root, "bin"), repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(Path.Combine(bin, "prompts"));
        Directory.CreateDirectory(Path.Combine(bin, "policies", "s2"));
        Directory.CreateDirectory(Path.Combine(repo, ".factory"));
        File.WriteAllText(Path.Combine(bin, "prompts", "implementer.md"), "You implement.");
        File.WriteAllText(Path.Combine(bin, "prompts", "plan.schema.json"), "{}"); // a schema, not a procedure
        File.WriteAllText(Path.Combine(bin, "policies", "s2", "jira-gate.yaml"), "# source: hand-authored\nname: jira-gate\nversion: \"3\"\nrules: []\n");
        File.WriteAllText(Path.Combine(repo, ".factory", "policy.yaml"), "budget: 1000\n");
        return (bin, repo);
    }

    private static string Sha(string text) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Prompts_tool_and_gate_policies_and_the_target_policy_are_fingerprinted_in_id_order()
    {
        var (bin, repo) = Layout();

        var refs = Procedures.Fingerprint(bin, repo);

        Assert.Equal(
        [
            new ProcedureRef("policy:jira-gate", "3", Sha("# source: hand-authored\nname: jira-gate\nversion: \"3\"\nrules: []\n")),
            new ProcedureRef("prompt:implementer", "none", Sha("You implement.")),
            new ProcedureRef("target:policy", "none", Sha("budget: 1000\n")),
        ], refs);
    }

    [Fact]
    public void A_changed_prompt_changes_its_hash_and_nothing_else()
    {
        var (bin, repo) = Layout();
        var before = Procedures.Fingerprint(bin, repo);

        File.WriteAllText(Path.Combine(bin, "prompts", "implementer.md"), "You implement, carefully.");
        var after = Procedures.Fingerprint(bin, repo);

        Assert.Equal(before.Where(r => r.Id != "prompt:implementer"), after.Where(r => r.Id != "prompt:implementer"));
        Assert.NotEqual(before.Single(r => r.Id == "prompt:implementer").Hash, after.Single(r => r.Id == "prompt:implementer").Hash);
    }

    [Fact]
    public void Missing_directories_and_no_target_policy_give_what_is_there()
    {
        var root = Path.Combine(Path.GetTempPath(), "s2-procedures-" + Guid.NewGuid().ToString("N"));

        Assert.Empty(Procedures.Fingerprint(Path.Combine(root, "bin"), Path.Combine(root, "repo")));
    }

    [Fact]
    public void Run_started_names_the_policies_that_were_loaded_not_the_ones_beside_the_binary()
    {
        var (bin, repo) = Layout();
        var other = Directory.CreateTempSubdirectory("acs-other-").FullName;
        File.WriteAllText(Path.Combine(other, "planner.yaml"), "# source: hand-authored\napiVersion: governance.toolkit/v1\nversion: \"1\"\nname: s2-planner\nscope: agent\ndefault_action: deny\nrules: []\n");
        var policy = Factory.Harness.Governance.AcsToolPolicy.Load(other);

        using var doc = System.Text.Json.JsonDocument.Parse(Procedures.RunStartedPayload(Procedures.Fingerprint(bin, repo), null, policy.Loaded));

        var listed = Assert.Single(doc.RootElement.GetProperty("policies").EnumerateArray());
        Assert.Equal(("s2-planner", "planner.yaml", "hand-authored", policy.Loaded[0].Hash),
            (listed.GetProperty("role").GetString(), listed.GetProperty("file").GetString(), listed.GetProperty("source").GetString(), listed.GetProperty("hash").GetString()));
        Assert.Equal("agt", doc.RootElement.GetProperty("engine").GetProperty("name").GetString());
        Assert.Equal(Factory.Harness.Governance.AcsToolPolicy.EngineVersion, doc.RootElement.GetProperty("engine").GetProperty("version").GetString());
        Assert.Contains(doc.RootElement.GetProperty("procedures").EnumerateArray(), p => p.GetProperty("id").GetString() == "policy:jira-gate"); // the shipped files stay under procedures
    }

    [Fact]
    public void Run_started_for_the_allow_list_has_in_code_policies_with_a_null_hash()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Procedures.RunStartedPayload([], null, new RoleAllowListPolicy().Loaded));

        Assert.All(doc.RootElement.GetProperty("policies").EnumerateArray(), p => { Assert.Equal("in-code", p.GetProperty("file").GetString()); Assert.Equal(System.Text.Json.JsonValueKind.Null, p.GetProperty("hash").ValueKind); });
        Assert.Equal("factory-allowlist", doc.RootElement.GetProperty("engine").GetProperty("name").GetString());
    }

    [Fact]
    public void The_run_started_payload_reads_back_as_the_traces_procedures()
    {
        var (bin, repo) = Layout();
        var refs = Procedures.Fingerprint(bin, repo);
        var run = new List<LedgerEvent>
        {
            new("run-1", "S2", "start", LedgerKinds.RunStarted, Payload: Procedures.RunStartedPayload(refs)),
            new("run-1", "S2", "task", LedgerKinds.TaskEvent, TaskId: "T-001", Outcome: "Failed",
                Payload: Factory.Core.Core.EncodeEvent(TaskEvent.NewAbandon("rejected"))),
        };

        var trace = Assert.Single(TraceReader.Read(run, new Limits(5, 3)));

        Assert.Equal(refs, trace.Procedures);
    }
}
