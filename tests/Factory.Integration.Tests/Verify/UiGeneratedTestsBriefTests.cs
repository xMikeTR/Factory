using Factory.Integration.Tests.Support;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Harness.Registry;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Verify;

/// The planner is told what the generated page tests already cover, read off the files that are seeded, so it adds no `manual` check that repeats one.
public sealed class UiGeneratedTestsBriefTests
{
    private static JsonNode Overlay() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ui-preview-app", "overlay-machine.json")))!;

    private static async Task<Handover> LoadAsync(bool withMachine)
    {
        var o = Overlay();
        var h = withMachine ? UiHandoverDir.Create(machine: o["machine"], paths: o["paths"], overlays: new JsonArray("bordereaux-menu", "bordereaux-bulk")) : UiHandoverDir.Create();
        return await new DesigncHandoverReader().LoadAsync(h.Dir, S2Config.Default, CancellationToken.None);
    }

    [Fact]
    public async Task A_page_with_an_unsaved_state_is_told_the_leave_warning_is_already_tested()
    {
        var handover = await LoadAsync(true);
        var section = UiGeneratedTestsBrief.Section(handover)!;
        Assert.Contains("### Screen `bordereaux`", section);
        Assert.Contains("Unsaved changes", section);
        Assert.Contains("`beforeunload`", section);
        Assert.Contains("filtered", section);
        Assert.Contains("Modal overlay", section);
        Assert.Contains("Never add one for something listed here", section);
    }

    [Fact]
    public async Task Everything_the_brief_lists_is_in_a_seeded_test_file()
    {
        var handover = await LoadAsync(true);
        var screen = handover.Ui.Single();
        var texts = UiContractSeed.GeneratedTests(handover, screen, UiOverlay.names(handover.Ui)).Select(t => t.Text).ToList();
        var states = UiPathTest.initialOf(screen.Machine!.Value); // a combined machine has no plain initial; the unsaved list is the machine's own
        Assert.Null(states);
        var unsaved = UiOverlayPathTest.unsavedStates(screen.Machine.Value);
        Assert.NotEmpty(unsaved);
        foreach (var u in unsaved)
            Assert.Contains(texts, t => t.Contains($"unsavedCheck(\"{u}\""));
    }

    [Fact]
    public async Task A_screen_without_a_state_machine_gets_no_unsaved_claim()
    {
        var section = UiGeneratedTestsBrief.Section(await LoadAsync(false))!;
        Assert.Contains("Page test", section);
        Assert.DoesNotContain("Unsaved changes", section);
        Assert.DoesNotContain("Path test", section);
    }

    [Fact]
    public async Task A_handover_with_no_screens_adds_nothing()
    {
        var empty = Core.Core.ParseHandover(Core.Core.HandoverJson(await new DesigncHandoverReader().LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "handover"), new S2Config(["registry/**"]), CancellationToken.None)));
        Assert.True(empty.Ui.IsEmpty);
        Assert.Null(UiGeneratedTestsBrief.Section(empty));
    }

    [Fact]
    public void The_planner_prompt_keeps_manual_for_what_no_command_can_check()
    {
        var prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "prompts", "planner.md"));
        Assert.Contains("Already tested by the Factory", prompt);
        Assert.Contains("only for what no command can check", prompt);
    }
}
