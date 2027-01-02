using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Harness.Registry;
using Factory.Harness.Sandbox;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Factory.S2.Verify;
using Microsoft.FSharp.Collections;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// One `pobserve-check` per spec the handover lists, and its result as designc's `pobserve/<Spec>` check. No Docker, no P:
/// a sandbox that answers `pobserve-check` stands in for the runner image (that part is PObserveTests, opt-in).
public sealed class PObserveRunTests : IDisposable
{
    private const string Id = "20261219-ab12cd34";
    private readonly List<TeamHarness> _harnesses = [];
    public void Dispose() { foreach (var h in _harnesses) h.Dispose(); }

    private sealed class FakePObserve(ISandboxFactory inner, Dictionary<string, int> exits) : ISandboxFactory
    {
        private Dictionary<string, int> Exits => exits;
        public List<string> Commands { get; } = [];
        public async Task<ICommandSandbox> ForTeamAsync(string teamId, string worktree, CancellationToken ct) => new Box(this, await inner.ForTeamAsync(teamId, worktree, ct));

        private sealed class Box(FakePObserve owner, ICommandSandbox real) : ICommandSandbox
        {
            public string Kind => real.Kind;
            public ValueTask DisposeAsync() => real.DisposeAsync();
            public async Task<ProcessResult> RunAsync(string command, string workdir, TimeSpan timeout, IReadOnlyDictionary<string, string> env, CancellationToken ct)
            {
                if (!command.StartsWith("pobserve-check")) return await real.RunAsync(command, workdir, timeout, env, ct);
                owner.Commands.Add(command);
                var spec = command.Split(' ')[2];
                // the specs directory must exist while the command runs: it is what the real tool reads
                var dir = command.Split('"')[1];
                var present = Directory.Exists(Path.Combine(workdir, dir)) && Directory.GetFiles(Path.Combine(workdir, dir), "*.p").Length > 0;
                return new(present ? owner.Exits.GetValueOrDefault(spec) : 1, present ? "ok" : "no .p files", TimeSpan.FromMilliseconds(5), false);
            }
        }
    }

    private async Task<(TeamHarness H, FakePObserve Box)> HarnessAsync(Dictionary<string, int> exits, Func<FactorySettings, FactorySettings>? settings = null)
    {
        FakePObserve? box = null;
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), wrapSandboxes: inner => box = new FakePObserve(inner, exits), shapeSettings: settings);
        _harnesses.Add(h);
        // the handover's frozen behaviour/: one spec at the top, one in a nested P project
        var behaviour = Path.Combine(h.Services.Settings.Workspace.RegistryPath, "handovers", Id, "behaviour");
        Directory.CreateDirectory(Path.Combine(behaviour, "generated", "audit"));
        File.WriteAllText(Path.Combine(behaviour, "bookings.p"), "event eCommitted: int;\nspec NoLostUpdate observes eCommitted { start state S { } }\n");
        File.WriteAllText(Path.Combine(behaviour, "generated", "audit", "audit.p"), "event eAudited: int;\nspec AuditOrder observes eAudited { start state S { } }\n");
        File.WriteAllText(Path.Combine(behaviour, "generated", "audit", "Audit.pproj"), "<Project><InputFiles><PFile>./audit.p</PFile></InputFiles></Project>\n");
        return (h, box!);
    }

    /// The harness handover as the list-bearing one: its id and `pobserve` set through the handover JSON, as a stored copy would carry them.
    private static Handover With(Handover b, params string[] specs)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(Core.Core.HandoverJson(b))!.AsObject();
        json["id"] = Id;
        if (specs.Length > 0)
            json["pobserve"] = new System.Text.Json.Nodes.JsonArray(specs.Select(sp => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                { ["spec"] = sp, ["events"] = new System.Text.Json.Nodes.JsonArray("eCommitted"), ["elements"] = new System.Text.Json.Nodes.JsonArray() }).ToArray());
        return Core.Core.ParseHandover(json.ToJsonString());
    }

    [Fact]
    public async Task One_pobserve_check_runs_per_listed_spec_each_in_the_folder_of_its_project()
    {
        var (h, box) = await HarnessAsync(new() { ["NoLostUpdate"] = 0, ["AuditOrder"] = 2 });

        var outcomes = await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover, "NoLostUpdate", "AuditOrder"), h.Repo, TimeSpan.FromMinutes(1), default);

        Assert.Equal([("PObserve AuditOrder", 2), ("PObserve NoLostUpdate", 0)], outcomes.Select(o => (o.Name, o.ExitCode)));
        Assert.Equal(["pobserve-check \".factory-results/pobserve/specs/generated/audit\" AuditOrder \"artifacts/test-logs\"",
                      "pobserve-check \".factory-results/pobserve/specs\" NoLostUpdate \"artifacts/test-logs\""], box.Commands);
        Assert.Equal(["AuditOrder", "NoLostUpdate"], h.Ledger.Events.Where(e => e.Kind == LedgerKinds.Verify).Select(e => JsonDocument.Parse(e.Payload!).RootElement.GetProperty("spec").GetString()).Order());
        Assert.False(Directory.Exists(Path.Combine(h.Repo, ".factory-results", "pobserve")), "the specs copy is removed after the run");
    }

    /// The real `pobserve-check` from the runner image, driven by PObserveRun the way integration verify drives it: a log that honours the
    /// spec passes (exit 0, verdict "pass"), a lost update is exit 2 and the projector's verdict "violation". Opt-in (FACTORY_TEST_DOCKER=1,
    /// FACTORY_CONTAINER_ENGINE=docker, runner image built).
    [Trait("needs", "docker")]
    [Theory]
    [InlineData(new[] { "INFO pobserve eCommitted 1", "INFO pobserve eCommitted 2" }, 0, "pass")]
    [InlineData(new[] { "INFO pobserve eCommitted 1", "INFO pobserve eCommitted 1" }, 2, "violation")]
    public async Task The_real_pobserve_check_in_the_runner_image_runs_end_to_end_and_the_verdict_is_projected(string[] log, int exit, string verdict)
    {
        if (Environment.GetEnvironmentVariable("FACTORY_TEST_DOCKER") != "1") return; // opt-in
        var h = await TeamHarness.CreateAsync(new ScriptedChatClient(), new Limits(8, 3), wrapSandboxes: _ => new DockerSandboxFactory(new DockerSandboxOptions(RestoreOnStart: false)));
        _harnesses.Add(h);
        var behaviour = Directory.CreateDirectory(Path.Combine(h.Services.Settings.Workspace.RegistryPath, "handovers", Id, "behaviour")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures/handover/behaviour/bookings-writes.p"), Path.Combine(behaviour, "bookings-writes.p"));
        var logs = Directory.CreateDirectory(Path.Combine(h.Repo, "artifacts", "test-logs")).FullName;
        await File.WriteAllLinesAsync(Path.Combine(logs, "test.log"), log);

        var outcomes = await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover, "NoLostUpdate"), h.Repo, TimeSpan.FromMinutes(5), default);

        var o = Assert.Single(outcomes);
        Assert.True(o.ExitCode == exit, o.OutputTail);
        var rows = RegistryLedgerProjector.Project(h.Ledger.Events.ToList(), new HandoverRef(Id, []), new(5, 3)).Where(r => r.Stream == "checks.jsonl").ToList();
        var row = JsonDocument.Parse(Assert.Single(rows).Line).RootElement;
        Assert.Equal("pobserve/NoLostUpdate", row.GetProperty("criterion").GetString());
        Assert.Equal(exit, row.GetProperty("exit_code").GetInt32());
        Assert.Equal(verdict, row.GetProperty("payload").GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task FACTORY_POBSERVE_CMD_still_wins_and_runs_once_with_no_spec()
    {
        var (h, box) = await HarnessAsync([], s => s with { Verify = s.Verify with { PObserveCommand = "pobserve-check \"somewhere\" NoLostUpdate logs" } });

        var outcomes = await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover, "NoLostUpdate", "AuditOrder"), h.Repo, TimeSpan.FromMinutes(1), default);

        Assert.Equal(["PObserve"], outcomes.Select(o => o.Name));
        Assert.Single(box.Commands);
        Assert.DoesNotContain("\"spec\"", h.Ledger.Events.Single(e => e.Kind == LedgerKinds.Verify).Payload!);
    }

    [Fact]
    public async Task A_handover_without_a_list_runs_nothing_and_the_logs_folder_is_configurable()
    {
        var (h, box) = await HarnessAsync([], s => s with { Verify = s.Verify with { PObserveLogs = "build/logs" } });

        Assert.Empty(await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover), h.Repo, TimeSpan.FromMinutes(1), default));
        Assert.Empty(box.Commands);
        Assert.DoesNotContain(h.Ledger.Events, e => e.Kind == LedgerKinds.Verify);

        await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover, "NoLostUpdate"), h.Repo, TimeSpan.FromMinutes(1), default);
        Assert.EndsWith("\"build/logs\"", box.Commands.Single());
    }

    [Fact]
    public async Task A_handover_whose_behaviour_is_not_frozen_fails_each_spec_instead_of_passing()
    {
        var (h, _) = await HarnessAsync([]);
        Directory.Delete(Path.Combine(h.Services.Settings.Workspace.RegistryPath, "handovers", Id), recursive: true);

        var outcomes = await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover, "NoLostUpdate"), h.Repo, TimeSpan.FromMinutes(1), default);

        Assert.Equal(1, outcomes.Single().ExitCode);
    }

    [Theory]
    [InlineData(0, "pass", "pass", null)]
    [InlineData(2, "fail", "violation", "violation: the logs break the spec")]
    [InlineData(4, "fail", "malformed", "malformed: an event line in the logs is malformed")]
    [InlineData(3, "fail", "error", "error: pobserve-check could not run")]
    public async Task The_projector_writes_one_check_per_spec_with_designcs_fields(int exit, string outcome, string verdict, string? reason)
    {
        var (h, _) = await HarnessAsync(new() { ["NoLostUpdate"] = exit });
        await PObserveRun.RunAsync(h.Services, "run-7", With(h.Handover, "NoLostUpdate"), h.Repo, TimeSpan.FromMinutes(1), default);

        var rows = RegistryLedgerProjector.Project(h.Ledger.Events.ToList(), new HandoverRef(Id, []), new(5, 3)).Where(r => r.Stream == "checks.jsonl").ToList();

        var row = JsonDocument.Parse(Assert.Single(rows).Line).RootElement;
        Assert.Equal("check", row.GetProperty("kind").GetString());
        Assert.Equal("pobserve/NoLostUpdate", row.GetProperty("criterion").GetString());
        Assert.Equal("pobserve-check \".factory-results/pobserve/specs\" NoLostUpdate \"artifacts/test-logs\"", row.GetProperty("check").GetString());
        Assert.Equal(outcome, row.GetProperty("outcome").GetString());
        Assert.Equal("pipeline", row.GetProperty("source").GetString());
        Assert.Equal(exit, row.GetProperty("exit_code").GetInt32());
        Assert.True(row.GetProperty("ms").GetInt64() >= 0);
        Assert.Equal(reason, row.TryGetProperty("reason", out var r) ? r.GetString() : null);
        Assert.False(row.TryGetProperty("decision", out _));
        var payload = row.GetProperty("payload");
        Assert.Equal("run-7", payload.GetProperty("run_id").GetString());
        Assert.Equal("NoLostUpdate", payload.GetProperty("spec").GetString());
        Assert.Equal(Id, payload.GetProperty("handover").GetString());
        Assert.Equal(verdict, payload.GetProperty("verdict").GetString());
        Assert.Equal("artifacts/test-logs", payload.GetProperty("logs").GetString());
    }

    [Fact]
    public void A_verify_row_with_no_spec_and_no_decision_is_still_not_projected()
    {
        var plain = new LedgerEvent("run-7", "S2", "integration_verify", LedgerKinds.Verify, Outcome: "passed",
            Payload: """{"name":"integration tests","command":"dotnet test","ExitCode":0}""");

        Assert.DoesNotContain(RegistryLedgerProjector.Project([plain], new HandoverRef(Id, []), new(5, 3)), r => r.Stream == "checks.jsonl");
    }
}
