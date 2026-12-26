using System.Text.Json;
using Factory.Core;
using Factory.Harness;
using Factory.Integration.Tests.Support;
using Factory.S2;
using Microsoft.FSharp.Core;
using Xunit;

namespace Factory.Integration.Tests.Verify;

using Core = Factory.Core.Core;

/// The request check lists a request when the screen spec's data sources or the approved scenarios of THIS screen name it (method and path).
/// The scenarios are read from the handover, never from the checkout. No Docker: the request log is written by hand.
public sealed class UiRequestDeclaredTests : IDisposable
{
    private readonly string _state = Directory.CreateTempSubdirectory("ui-request-declared").FullName;

    private static ScenarioScreen Scenario(string screen, string method, string path) =>
        new(screen, "C", new UiText($"ui-contract/tests/{screen}.scenarios.page.test.tsx", "x", "// generated\n"),
            Core.ToList([new ScenarioRef("S-1", FSharpOption<Tuple<string, string, string>>.Some(Tuple.Create("op", method, path)), Core.ToList([Tuple.Create(1, "a")]))]));

    private async Task<(Handover H, UiScreen Page)> HandoverAsync(params ScenarioScreen[] scenarios)
    {
        var h = UiHandoverDir.Create();
        var json = await HandoverInput.ResolveAsync(h.Dir, _state, default);
        var handover = Core.ParseHandover(await File.ReadAllTextAsync(json)).WithScenarios(scenarios);
        return (handover, UiOverlay.pages(handover.Ui).Single());
    }

    /// Writes a page-test request log for the screen: one row per (method, path).
    private string Logs(string screen, params (string Method, string Path)[] rows)
    {
        var root = Path.Combine(_state, "integration");
        var dir = Path.Combine(root, ".factory", "requests", screen);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "ready.json"),
            JsonSerializer.Serialize(rows.Select(r => new { method = r.Method, path = r.Path, matched = true, body = (string?)null, status = 200 })));
        return root;
    }

    private static List<string> Unlisted(RequestFindings? f) => f!.Failures.Where(x => x.StartsWith("unlisted request")).ToList();

    [Fact]
    public async Task A_post_the_approved_scenarios_declare_for_the_screen_is_listed()
    {
        var (h, page) = await HandoverAsync(Scenario("bordereaux", "POST", "/orders/tags"));
        var declared = UiRequestCheck.Declared(h, page);
        Assert.Equal(["POST /orders/tags"], declared);
        var found = UiRequestCheck.Check(Logs("bordereaux", ("POST", "/orders/tags")), "bordereaux", page.Spec.Text, null, declared);
        Assert.Empty(Unlisted(found));
    }

    [Fact]
    public async Task A_scenario_that_only_checks_what_the_screen_shows_declares_no_request()
    {
        var shows = new ScenarioScreen("bordereaux", "C", new UiText("ui-contract/tests/bordereaux.scenarios.page.test.tsx", "x", "// generated\n"),
            Core.ToList([new ScenarioRef("S-2", FSharpOption<Tuple<string, string, string>>.None, Core.ToList([Tuple.Create(1, "a")]))]));
        var (h, page) = await HandoverAsync(shows);
        Assert.Empty(UiRequestCheck.Declared(h, page));
    }

    [Fact]
    public async Task A_post_nobody_declared_still_fails_and_the_message_names_both_places()
    {
        var (h, page) = await HandoverAsync(Scenario("bordereaux", "POST", "/orders/tags"));
        var found = UiRequestCheck.Check(Logs("bordereaux", ("POST", "/orders/elsewhere")), "bordereaux", page.Spec.Text, null, UiRequestCheck.Declared(h, page));
        Assert.Equal(["unlisted request: POST /orders/elsewhere is not in the spec's data sources or the approved scenarios for this screen"], Unlisted(found));
    }

    [Fact]
    public async Task The_same_path_with_a_different_method_fails()
    {
        var (h, page) = await HandoverAsync(Scenario("bordereaux", "POST", "/orders/tags"));
        var found = UiRequestCheck.Check(Logs("bordereaux", ("PUT", "/orders/tags")), "bordereaux", page.Spec.Text, null, UiRequestCheck.Declared(h, page));
        Assert.Single(Unlisted(found));
    }

    [Fact]
    public async Task An_operation_declared_only_for_another_screen_is_not_allowed_here()
    {
        var (h, page) = await HandoverAsync(Scenario("other-screen", "POST", "/orders/tags"));
        Assert.Empty(UiRequestCheck.Declared(h, page));
        var found = UiRequestCheck.Check(Logs("bordereaux", ("POST", "/orders/tags")), "bordereaux", page.Spec.Text, null, UiRequestCheck.Declared(h, page));
        Assert.Single(Unlisted(found));
    }

    [Fact]
    public async Task No_scenarios_declares_nothing_and_behaves_as_before()
    {
        var (h, page) = await HandoverAsync();
        Assert.Empty(UiRequestCheck.Declared(h, page));
        var found = UiRequestCheck.Check(Logs("bordereaux", ("POST", "/orders/tags")), "bordereaux", page.Spec.Text, null);
        Assert.Single(Unlisted(found));
    }

    [Fact]
    public async Task A_declared_operation_nobody_called_is_not_a_never_called_failure()
    {
        var (h, page) = await HandoverAsync(Scenario("bordereaux", "POST", "/orders/tags"));
        var found = UiRequestCheck.Check(Logs("bordereaux"), "bordereaux", page.Spec.Text, null, UiRequestCheck.Declared(h, page));
        Assert.DoesNotContain(found!.Failures, f => f.Contains("/orders/tags"));
    }

    [Fact]
    public async Task The_operations_and_data_sources_of_a_hosted_overlay_are_declared_for_its_host()
    {
        var (h0, page) = await HandoverAsync(Scenario("bordereaux-pop", "POST", "/orders/tags"));
        var pop = new UiScreen("bordereaux-pop", page.Component, page.File, new UiText("ui-contract/specs/bordereaux-pop.json", "x", "{\"data\":{\"tags\":{\"source\":\"GET /api/tags\"}}}"),
            page.Template, page.Components, page.Previews, page.Holdout, page.HoldoutCases, page.Planned, page.Machine, page.Paths, Core.ToList<string>([]), Core.ToList<UiText>([]), FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, FSharpOption<UiLayoutPlan>.None);
        var host = new UiScreen(page.Screen, page.Component, page.File, page.Spec, page.Template, page.Components, page.Previews, page.Holdout, page.HoldoutCases,
            page.Planned, page.Machine, page.Paths, Core.ToList(["bordereaux-pop"]), Core.ToList<UiText>([]), FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<Factory.Core.UiMachineInfo>.None, FSharpOption<UiLayoutPlan>.None);
        var h = h0.WithUi(Core.ToList([host, pop]));
        var declared = UiRequestCheck.Declared(h, host);
        Assert.Contains("POST /orders/tags", declared);
        Assert.Contains("GET /api/tags", declared);
        // the overlay's own screen is not a page, and a request of the host to a path outside both stays unlisted
        var found = UiRequestCheck.Check(Logs("bordereaux", ("GET", "/api/tags"), ("GET", "/api/else")), "bordereaux", page.Spec.Text, null, declared);
        Assert.Equal(["unlisted request: GET /api/else is not in the spec's data sources or the approved scenarios for this screen"], Unlisted(found));
    }

    public void Dispose() => Directory.Delete(_state, recursive: true);
}
