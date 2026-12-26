using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// A design whose screen has no operation on its arrow to the API gets no generated client: the check says so as a warning, never an error.
public sealed class UiClientCheckTests
{
    private static JsonObject Text(string s) => new() { ["path"] = "x", ["sha256"] = "", ["text"] = s };

    private static JsonObject Iface(string role, string kind, string from, string to, string? method, string? path)
    {
        var o = new JsonObject { ["element"] = from, ["role"] = role, ["from"] = from, ["to"] = to, ["kind"] = kind, ["id"] = kind == "event" ? "RouteClosed" : "closeRoute", ["version"] = "1" };
        if (method is not null) { o["method"] = method; o["path"] = path; o["file"] = "contracts/openapi/routes.yaml"; }
        return o;
    }

    private const string Web = "Fares Platform/Fares Portal";
    private const string Api = "Fares Platform/Fares API";

    /// A screen in the portal (src/Fares.Portal), one scenario on `PUT /routes/close`, and the given interfaces and arrows.
    private static Handover Make(bool withScreen, bool withScenario, JsonObject[] interfaces, bool arrow = true)
    {
        var baseJson = JsonNode.Parse(Core.Core.HandoverJson(new DesigncHandoverReader().LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config(["registry/**"]), CancellationToken.None).GetAwaiter().GetResult()))!.AsObject();
        baseJson["ui"] = withScreen ? new JsonArray(new JsonObject
        {
            ["screen"] = "routes", ["component"] = "RouteList", ["file"] = "src/Fares.Portal/RouteList.tsx", ["spec"] = Text("{}"), ["template"] = Text("{}"),
            ["components"] = new JsonArray(), ["previews"] = new JsonArray(), ["holdout"] = "", ["holdoutCases"] = new JsonArray(),
            ["overlays"] = new JsonArray(), ["paths"] = new JsonArray(),
        }) : new JsonArray();
        baseJson["scenarioTests"] = withScenario ? new JsonArray(new JsonObject
        {
            ["screen"] = "routes", ["component"] = "RouteList", ["test"] = Text("x"),
            ["scenarios"] = new JsonArray(new JsonObject { ["id"] = "RT-1", ["operationId"] = "closeRoute", ["method"] = "PUT", ["path"] = "/routes/close",
                ["examples"] = new JsonArray(new JsonObject { ["index"] = 1, ["title"] = "one" }) }),
        }) : new JsonArray();
        baseJson["interfaces"] = new JsonArray(interfaces.Select(i => (JsonNode)i).ToArray());
        if (!arrow) baseJson["relationships"] = new JsonArray();
        return Core.Core.ParseHandover(baseJson.ToJsonString());
    }

    [Fact]
    public void An_operation_no_arrow_names_warns_with_its_screens()
    {
        var w = Assert.Single(UiClientCheck.Advisories(Make(true, true, [])));
        Assert.Equal(UiClientCheck.NoClient, w.Code);
        Assert.Contains("PUT /routes/close", w.Message);
        Assert.Contains("'routes'", w.Message);
        Assert.Contains("by hand", w.Message);
        Assert.Contains("In designc", w.Fix);
    }

    [Fact]
    public void A_covered_operation_is_silent_whatever_the_method_case()
    {
        Assert.Empty(UiClientCheck.Advisories(Make(true, true, [Iface("calls", "operation", Web, Api, "put", "/routes/close")])));
    }

    [Fact]
    public void An_event_on_the_arrow_is_silent()
    {
        Assert.Empty(UiClientCheck.Advisories(Make(true, false, [Iface("publishes", "event", Web, Api, null, null)])));
    }

    [Fact]
    public void No_screens_is_silent()
    {
        Assert.Empty(UiClientCheck.Advisories(Make(false, true, [])));
    }

    [Fact]
    public void A_bare_arrow_from_a_screen_element_warns()
    {
        var handover = Make(true, false, []);
        Assert.Contains(handover.Relationships, r => r.From.Value == Web && r.To.Value == Api);
        var w = Assert.Single(UiClientCheck.Advisories(handover));
        Assert.Contains($"'{Web}' to '{Api}'", w.Message);
    }

    [Fact]
    public void An_arrow_with_an_interface_is_silent()
    {
        Assert.Empty(UiClientCheck.Advisories(Make(true, false, [Iface("publishes", "event", Web, Api, null, null)])));
    }

    [Fact]
    public void A_missing_operation_and_a_bare_arrow_report_once()
    {
        var w = Assert.Single(UiClientCheck.Advisories(Make(true, true, [])));
        Assert.Contains("PUT /routes/close", w.Message);
    }

    [Fact]
    public async Task Check_gives_it_as_a_warning_and_stays_ok_and_codegen_off_is_silent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "s2-uiclient-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "handover.json");
        await File.WriteAllTextAsync(file, Core.Core.HandoverJson(Make(true, true, [])));
        var on = await HandoverCheck.RunAsync(new HandoverCheck.Input(file, null, null, null, null, []), new Dictionary<string, string>(), default);
        Assert.Contains(on.Warnings, i => i.Code == UiClientCheck.NoClient);
        Assert.DoesNotContain(on.Errors, i => i.Code == UiClientCheck.NoClient);
        var off = await HandoverCheck.RunAsync(new HandoverCheck.Input(file, null, null, null, null, []), new Dictionary<string, string> { ["FACTORY_CODEGEN"] = "off" }, default);
        Assert.DoesNotContain(off.Warnings, i => i.Code == UiClientCheck.NoClient);
    }

    [Fact]
    public void Run_start_prints_the_warning_to_the_writer_unless_codegen_is_off()
    {
        var handover = Make(true, true, []);
        var on = new StringWriter();
        CliOptions.WarnUiClient(handover, null, on);
        Assert.Contains("no API client will be generated", on.ToString());
        var off = new StringWriter();
        CliOptions.WarnUiClient(handover, "off", off);
        Assert.Equal("", off.ToString());
    }
}
