using Factory.Core;
using Microsoft.FSharp.Core;
using FsCore = global::Factory.Core.Core;

namespace Factory.Integration.Tests.Support;

/// A handover carrying a designc test map (`tests.json`), built without a handover directory.
public static class TestMaps
{
    public static NamedTest Named(string kind, string path, string? command, string? via = null) =>
        new(kind, path, command is null ? FSharpOption<string>.None : FSharpOption<string>.Some(command), via is null ? FSharpOption<string>.None : FSharpOption<string>.Some(via));

    public static ElementTests Element(string element, NamedTest[] failToPass, NamedTest[] passToPass, string? repo = null) =>
        new(element, repo is null ? FSharpOption<string>.None : FSharpOption<string>.Some(repo), FsCore.ToList(failToPass), FsCore.ToList(passToPass));

    public static TestMap Map(ElementTests[] elements, params (string Element, string Reason)[] unmapped) =>
        new(FsCore.ToList(elements), FsCore.ToList(unmapped.Select(u => Tuple.Create(u.Element, u.Reason))));

    public static Handover WithTests(this Handover b, TestMap? map) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, map is null ? FSharpOption<TestMap>.None : FSharpOption<TestMap>.Some(map), b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with these UI screens.
    public static Handover WithUi(this Handover b, Microsoft.FSharp.Collections.FSharpList<UiScreen> ui) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with one in-scope element (`E-UI`) whose code areas are these, besides the ones it has.
    public static Handover WithCodeAreas(this Handover b, params string[] areas) =>
        new(b.Id, b.Digest, Microsoft.FSharp.Collections.ListModule.OfSeq(b.Elements.Append(new ElementSpec(ElementId.NewElementId("E-UI"), "Ui", Microsoft.FSharp.Collections.ListModule.OfSeq(areas.Select(Plans.Pattern)), RiskLevel.Low, true, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<ElementGap>.Empty, Microsoft.FSharp.Core.FSharpOption<string>.None))),
            b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with these scenario screens (and no skipped ones).
    public static Handover WithScenarios(this Handover b, IEnumerable<ScenarioScreen> screens) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, Microsoft.FSharp.Collections.ListModule.OfSeq(screens),
            Microsoft.FSharp.Collections.ListModule.Empty<Tuple<string, string>>(), b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with one served operation interface on `element` over this OpenAPI text, as a frozen handover would carry them.
    public static Handover WithContract(this Handover b, string element, string path, string text) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped,
            Microsoft.FSharp.Collections.ListModule.OfSeq([new ElementInterface(element, "serves", element, "Consumer", "operation", "op", FSharpOption<string>.Some("GET"), FSharpOption<string>.Some("/x"), FSharpOption<string>.Some(path), "1")]),
            Microsoft.FSharp.Collections.ListModule.OfSeq([new UiText(path, Factory.Harness.Registry.DesigncHandoverReader.Sha256(text), text)]), null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with one operation (`listQuotes`, GET /quotes) served by `server` and called by `client`, both pinned to this OpenAPI text,
    /// plus any further operations `client` calls.
    public static Handover WithClientContract(this Handover b, string server, string client, string path, string text, params (string Id, string Method, string Route)[] moreCalls)
    {
        ElementInterface Op(string element, string role, string id, string method, string route) =>
            new(element, role, role == "serves" ? server : client, role == "serves" ? client : server, "operation", id, FSharpOption<string>.Some(method), FSharpOption<string>.Some(route), FSharpOption<string>.Some(path), "1");
        var ifaces = new List<ElementInterface> { Op(server, "serves", "listQuotes", "GET", "/quotes"), Op(client, "calls", "listQuotes", "GET", "/quotes") };
        ifaces.AddRange(moreCalls.Select(c => Op(client, "calls", c.Id, c.Method, c.Route)));
        return new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped,
            Microsoft.FSharp.Collections.ListModule.OfSeq(ifaces),
            Microsoft.FSharp.Collections.ListModule.OfSeq([new UiText(path, Factory.Harness.Registry.DesigncHandoverReader.Sha256(text), text)]), null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);
    }

    /// The handover with this allow list (element -> the elements it may depend on), as a dependencies.json would carry it.
    public static Handover WithDependencies(this Handover b, params (string Element, string[] Allows)[] allows) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts,
            FSharpOption<Microsoft.FSharp.Collections.FSharpList<ElementAllows>>.Some(FsCore.ToList(allows.Select(a =>
                new ElementAllows(ElementId.NewElementId(a.Element), FsCore.ToList(a.Allows.Select(ElementId.NewElementId)))))), b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with these invariants (id, severity hard|soft, scope element ids; structured-logging, with a made-up why and fix).
    public static Handover WithInvariants(this Handover b, params (string Id, string Severity, string[] Scope)[] invariants) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, b.Dependencies,
            b.ApiScenarios, b.Entities, b.PropertyTests, b.Change, b.Units, b.UiUnchecked, b.UiRequired, b.PObserve, b.AcceptanceChecks,
            FsCore.ToList(invariants.Select(i => new ModelInvariant(i.Id, i.Severity == "hard" ? InvariantSeverity.Hard : InvariantSeverity.Soft,
                $"Log lines built from strings cannot be searched by field ({i.Id}).", "Pass a constant message and the values as fields.",
                FsCore.ToList(i.Scope.Select(ElementId.NewElementId)), InvariantRule.StructuredLogging))), b.RelationshipDesigns, b.EventContracts);

    /// The handover with exactly these elements, no relationships and no allow list.
    public static Handover WithElements(this Handover b, params ElementSpec[] elements) =>
        new(b.Id, b.Digest, FsCore.ToList(elements), b.Decisions, b.ProtectedPaths, b.EventVocabulary, FsCore.ToList(Array.Empty<Relationship>()), b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);

    /// The handover with these event contracts (the `events` array of designc events.json); everything else as it was.
    public static Handover WithEvents(this Handover b, string eventsJson) =>
        new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, EventContractsJson.read(System.Text.Json.Nodes.JsonNode.Parse(eventsJson)).ResultValue);

    /// The handover with the `tagOrders` operation (POST /orders/tags) served by `element` over this OpenAPI text, and these API scenarios and entities.
    public static Handover WithApiScenarios(this Handover b, string element, string path, string text, IEnumerable<ApiScenario> scenarios, IEnumerable<EntityDef>? entities = null)
    {
        var with = b.WithContract(element, path, text);
        var iface = new ElementInterface(element, "serves", element, "Consumer", "operation", "tagOrders", FSharpOption<string>.Some("POST"), FSharpOption<string>.Some("/orders/tags"), FSharpOption<string>.Some(path), "1");
        return new(with.Id, with.Digest, with.Elements, with.Decisions, with.ProtectedPaths, with.EventVocabulary, with.Relationships, with.AcceptanceSpecs,
            with.WorkItem, with.DesignTokens, with.DesignVersion, with.AcceptanceCriteria, with.LoopSpecs, with.References, with.Contracts, with.Uncovered, with.ApiContracts,
            with.RequirementRisk, with.RequirementDataClass, with.Ui, with.Tests, with.ScenarioTests, with.ScenarioSkipped,
            Microsoft.FSharp.Collections.ListModule.OfSeq([iface]), with.ApiContractTexts, with.Dependencies,
            Microsoft.FSharp.Collections.ListModule.OfSeq(scenarios), Microsoft.FSharp.Collections.ListModule.OfSeq(entities ?? []), with.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, with.RelationshipDesigns, with.EventContracts);
    }

    /// The handover with one served operation (`scenario`'s, over `file`), that scenario, and these property tests (E2).
    public static Handover WithPropertyTests(this Handover b, string element, string file, ApiScenario scenario, params PropertyTest[] tests)
    {
        var iface = new ElementInterface(element, "serves", element, "Consumer", "operation", scenario.OperationId, FSharpOption<string>.Some(scenario.Method), FSharpOption<string>.Some(scenario.OpPath), FSharpOption<string>.Some(file), "1");
        return new(b.Id, b.Digest, b.Elements, b.Decisions, b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, b.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped,
            Microsoft.FSharp.Collections.ListModule.OfSeq([iface]), b.ApiContractTexts, b.Dependencies,
            Microsoft.FSharp.Collections.ListModule.OfSeq([scenario]), b.Entities, Microsoft.FSharp.Collections.ListModule.OfSeq(tests), Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);
    }
}
