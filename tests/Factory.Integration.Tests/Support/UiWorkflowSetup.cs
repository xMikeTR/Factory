using Factory.Core;
using Factory.Harness.Registry;
using Factory.Integration.Tests.Verify;
using Factory.S2;

namespace Factory.Integration.Tests.Support;

using Core = Factory.Core.Core;

/// A TeamHarness whose repo is the fixture UI app (page file, Vitest config with the ui-holdout project, preview helper) and whose
/// sandbox answers the page and holdout test runs without Docker.
public sealed record UiWorkflowSetup(TeamHarness Harness, FakeUiSandboxes Sandboxes, string HandoverJson, Handover Handover, UiHandoverDir Ui)
{
    public const string PageElement = "Fares Platform/BordereauxList";

    public static async Task<UiWorkflowSetup> CreateAsync(Microsoft.Extensions.AI.IChatClient model, UiHandoverDir ui, bool holdoutInRegistry = true, Limits? limits = null, Factory.S2.Quality.IQaRunner? qa = null, string? holdoutText = null, string? designcDir = null, bool acceptanceCriterion = false, IEnumerable<string>? extraAreas = null, Action<string>? seed = null, Func<FactorySettings, FactorySettings>? shapeSettings = null)
    {
        FakeUiSandboxes? fake = null;
        var h = await TeamHarness.CreateAsync(model, limits ?? new Limits(8, 3),
            qa: qa,
            seedRepo: repo => { UiPreviewFixture.Copy(Path.Combine(UiPreviewFixture.FixtureRoot, "app"), repo); seed?.Invoke(repo); },
            designcDir: designcDir, shapeSettings: shapeSettings,
            wrapSandboxes: inner => fake = new FakeUiSandboxes(inner, UiSpecStates.ofSpec(File.ReadAllText(Path.Combine(ui.Dir, "ui", "specs", "bordereaux.json"))).ToArray()));
        var uiJson = await HandoverInput.ResolveAsync(ui.Dir, h.StateDir, default);
        var uiHandover = Core.ParseHandover(await File.ReadAllTextAsync(uiJson));
        var b = h.Handover;
        // The page's element: the one task the plan has is linked to it (so it is blamed), and its code areas cover everything that task writes.
        var element = new ElementSpec(ElementId.NewElementId(PageElement), "BordereauxList",
            Core.ToList(new[] { Plans.Pattern("src/Fares.Data/**"), Plans.Pattern("src/BordereauxList.tsx"), Plans.Pattern("tests/Fares.Data.Tests/**") }.Concat((extraAreas ?? []).Select(Plans.Pattern))),
            b.Elements.First().Risk, true, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<ElementGap>.Empty, Microsoft.FSharp.Core.FSharpOption<string>.None);
        var handover = new Handover(b.Id, b.Digest, Core.ToList(b.Elements.Append(element)), Core.ToList<BoundDecision>([]), b.ProtectedPaths, b.EventVocabulary, b.Relationships, b.AcceptanceSpecs,
            b.WorkItem, b.DesignTokens, b.DesignVersion, acceptanceCriterion ? Core.ToList(new[] { new AcceptanceCriterion("AC-UI-1", PageElement, "") }) : b.AcceptanceCriteria, b.LoopSpecs, b.References, b.Contracts, b.Uncovered, b.ApiContracts,
            b.RequirementRisk, b.RequirementDataClass, uiHandover.Ui, b.Tests, b.ScenarioTests, b.ScenarioSkipped, b.Interfaces, b.ApiContractTexts, null, b.ApiScenarios, b.Entities, b.PropertyTests, Microsoft.FSharp.Core.FSharpOption<string>.None, Microsoft.FSharp.Collections.FSharpList<Factory.Core.HandoverUnit>.Empty, Microsoft.FSharp.Collections.FSharpList<string>.Empty, false, Microsoft.FSharp.Collections.FSharpList<Factory.Core.PObserveSpec>.Empty, null, Microsoft.FSharp.Collections.FSharpList<Factory.Core.ModelInvariant>.Empty, b.RelationshipDesigns, b.EventContracts);
        var json = Path.Combine(h.StateDir, "handovers", "ui-holdout.json");
        Directory.CreateDirectory(Path.GetDirectoryName(json)!);
        await File.WriteAllTextAsync(json, Core.HandoverJson(handover));
        await HandoverInput.CopyUiPreviewsAsync(handover, ui.Dir, HandoverInput.PreviewsFolder(json), default);
        if (holdoutInRegistry)
        {
            var dest = Path.Combine(h.Services.Settings.Workspace.RegistryPath, "ui", "holdout", "bordereaux.json");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (holdoutText is null) File.Copy(Path.Combine(UiHandoverDir.Registry, "ui", "holdout", "bordereaux.json"), dest, overwrite: true);
            else File.WriteAllText(dest, holdoutText);
        }
        return new(h, fake!, json, handover, ui);
    }

    /// The scripted model's replies for a one-task plan that writes under src/ (so it is blamed for the page file) and adds one file.
    public static void Script(ScriptedChatClient model, Handover handover)
    {
        var plan = Factory.Integration.Tests.Workflow.S2WorkflowTests.PlanFor(handover)
            .Replace("\"elements\":[\"Fares Platform/Bookings DB\"]", $"\"elements\":[\"{PageElement}\"]")
            .Replace("\"covers\":[\"D-0001\"]", "\"covers\":[]")
            .Replace("\"writes\":[\"src/Fares.Data/**\"]", "\"writes\":[\"src/Fares.Data/**\",\"src/BordereauxList.tsx\"]");
        var check = Core.ValidatePlan(handover, plan, []);
        if (check.Errors.Length > 0) throw new InvalidOperationException(string.Join(" | ", check.Errors));
        model.Enqueue(
            ScriptedChatClient.SubmitPlan(plan), ScriptedChatClient.Say("submitted"),
            ScriptedChatClient.Say("Approach: add BookingStatus.cs"),
            ScriptedChatClient.Call("declare_done", new { summary = "test already on main" }), ScriptedChatClient.Say("done"),
            ScriptedChatClient.Call("write_file", new { path = "src/Fares.Data/BookingStatus.cs", content = "public enum BookingStatus { Draft }\n" }),
            ScriptedChatClient.Call("write_file", new { path = "src/BordereauxList.tsx", content = File.ReadAllText(Path.Combine(UiPreviewFixture.FixtureRoot, "app", "src", "BordereauxList.tsx")) + "\n// reviewed\n" }),
            ScriptedChatClient.Call("declare_done", new { summary = "added BookingStatus" }), ScriptedChatClient.Say("done"));
    }
}
