using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// A control that stages a write and supplies nothing to write (UiRoutes): the check refuses when no route has data and the declared body needs some,
/// says so plainly when another route works, and leaves a handover with no scenarios alone.
public sealed class UiRouteCheckTests
{
    private const string Spec = """{"screen":"tickets","component":"TicketList","states":{"loading":{"pending":["tickets"],"initial":true},"ready":{},"form":{},"staging":{"unsaved":true},"saving":{"pending":["tickets"]},"failed":{"failed":["tickets"],"unsaved":true,"error":"Save failed."}},"data":{"tickets":{"source":"GET /api/tickets","sample":[]}}}""";

    private static JsonObject Step(string from, string ev, JsonNode on, string to) => new() { ["from"] = from, ["event"] = ev, ["on"] = on, ["to"] = to };
    private static JsonNode Ev(string n) => new JsonObject { ["event"] = n };
    private static JsonNode Click(string n) => new JsonObject { ["click"] = new JsonObject { ["role"] = "button", ["name"] = n } };
    private static JsonNode Fill(string n) => new JsonObject { ["fill"] = new JsonObject { ["role"] = "textbox", ["name"] = n } };

    private static JsonObject Route(string target, params JsonObject[] steps) => new() { ["target"] = target, ["steps"] = new JsonArray(steps.Select(s => (JsonNode)s.DeepClone()).ToArray()) };

    private static Handover Make(bool withForm, string? scenarioText, string contract)
    {
        var load = Step("loading", "DATA_ARRIVES", Ev("DATA_ARRIVES"), "ready");
        var quick = Step("ready", "CLICK_QUICK_ADD", Click("Quick add"), "staging");
        var save = Step("staging", "CLICK_SAVE", Click("Save"), "saving");
        var fails = Step("saving", "SAVE_FAILS", Ev("SAVE_FAILS"), "failed");
        var paths = new JsonArray(Route("ready", load), Route("staging", load, quick), Route("failed", load, quick, save, fails));
        if (withForm)
        {
            var open = Step("ready", "CLICK_OPEN_FORM", Click("Open form"), "form");
            var typed = Step("form", "FILL_NAME", Fill("Name"), "form");
            var add = Step("form", "CLICK_ADD", Click("Add"), "staging");
            paths.Add(Route("failed", load, open, typed, add, save, fails));
        }
        var text = (string s) => new JsonObject { ["path"] = "x", ["sha256"] = "", ["text"] = s };
        var ui = new JsonObject
        {
            ["screen"] = "tickets", ["component"] = "TicketList", ["file"] = "src/TicketList.tsx", ["spec"] = text(Spec), ["template"] = text("{}"),
            ["components"] = new JsonArray(), ["previews"] = new JsonArray(), ["holdout"] = "", ["holdoutCases"] = new JsonArray(),
            ["machine"] = JsonNode.Parse("""{"initial":"loading"}"""), ["overlays"] = new JsonArray(), ["paths"] = paths,
        };
        var baseJson = JsonNode.Parse(Core.Core.HandoverJson(new DesigncHandoverReader().LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config(["registry/**"]), CancellationToken.None).GetAwaiter().GetResult()))!.AsObject();
        baseJson["ui"] = new JsonArray(ui);
        baseJson["scenarioTests"] = scenarioText is null ? new JsonArray() : new JsonArray(new JsonObject
        {
            ["screen"] = "tickets", ["component"] = "TicketList", ["test"] = text(scenarioText),
            ["scenarios"] = new JsonArray(new JsonObject { ["id"] = "TK-1", ["operationId"] = "addTicket", ["method"] = "POST", ["path"] = "/tickets",
                ["examples"] = new JsonArray(new JsonObject { ["index"] = 1, ["title"] = "one" }) }),
        });
        baseJson["apiContractTexts"] = new JsonArray(new JsonObject { ["path"] = "contracts/openapi/tickets.yaml", ["sha256"] = "", ["text"] = contract });
        return Core.Core.ParseHandover(baseJson.ToJsonString());
    }

    private const string Needs = "openapi: 3.0.3\npaths:\n  /tickets:\n    post:\n      operationId: addTicket\n      requestBody:\n        content:\n          application/json:\n            schema:\n              $ref: '#/components/schemas/NewTicket'\ncomponents:\n  schemas:\n    NewTicket:\n      type: object\n      required: [name]\n      properties:\n        name: { type: string }\n";
    private const string FixedBody = "openapi: 3.0.3\npaths:\n  /tickets:\n    post:\n      operationId: addTicket\n      requestBody:\n        content:\n          application/json:\n            schema: { type: object, properties: { name: { type: string } } }\n";
    private const string FormScenario = "test(\"TK-1 example 1\", async () => {\n await page.getByRole(\"button\", { name: \"Open form\" }).click();\n await page.getByRole(\"textbox\", { name: \"Name\" }).fill(\"A\");\n await page.getByRole(\"button\", { name: \"Add\" }).click();\n });\n";

    [Fact]
    public void No_route_supplies_the_required_body_so_the_check_refuses_in_plain_words()
    {
        var errors = UiRouteCheck.Errors(Make(withForm: false, FormScenario, Needs));
        var e = Assert.Single(errors);
        Assert.Equal(UiRouteCheck.NoData, e.Code);
        Assert.Contains("screen 'tickets'", e.Message);
        Assert.Contains("'Quick add'", e.Message);
        Assert.Contains("'failed'", e.Message);
        Assert.Contains("POST /tickets needs name", e.Message);
        Assert.Contains("In designc", e.Fix);
    }

    [Fact]
    public void Another_route_with_data_is_a_warning_not_a_refusal()
    {
        var handover = Make(withForm: true, FormScenario, Needs);
        Assert.Empty(UiRouteCheck.Errors(handover));
        var w = Assert.Single(UiRouteCheck.Advisories(handover));
        Assert.Equal(UiRouteCheck.Dataless, w.Code);
        Assert.Contains("'Quick add'", w.Message);
        Assert.Contains("button 'Add'", w.Message);
        Assert.NotNull(UiRouteCheck.NotesPayload(handover));
    }

    [Fact]
    public void A_body_with_no_required_field_is_never_refused()
    {
        var handover = Make(withForm: false, FormScenario, FixedBody);
        Assert.Empty(UiRouteCheck.Errors(handover));
        Assert.Single(UiRouteCheck.Advisories(handover));
    }

    [Fact]
    public void A_handover_with_no_scenarios_says_nothing_and_refuses_nothing()
    {
        var handover = Make(withForm: false, scenarioText: null, Needs);
        Assert.Empty(UiRouteCheck.Errors(handover));
        Assert.Empty(UiRouteCheck.Advisories(handover));
        Assert.Null(UiRouteCheck.NotesPayload(handover));
    }

    [Fact]
    public void Run_start_refuses_before_any_model_call()
    {
        var ex = Assert.Throws<FactoryRejectedException>(() => CliOptions.RequireUiRoutes(Make(withForm: false, FormScenario, Needs)));
        Assert.Contains("'Quick add'", string.Join("\n", ex.Errors));
        CliOptions.RequireUiRoutes(Make(withForm: true, FormScenario, Needs));
    }
}
