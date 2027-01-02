using Microsoft.Extensions.AI;
using System.Text;
using Factory.Core;
using Factory.Harness.Registry;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;

namespace Factory.S2.Teams;

/// System prompts live in prompts/*.md so they are reviewed like code and System 4 proposals can
/// target them by file. Turn briefs are built fresh every turn from the plan, the handover and the
/// ledger: agents get a structured brief, never a growing chat history.
public static class Briefs
{
    private static readonly string PromptDir = Path.Combine(AppContext.BaseDirectory, "prompts");

    /// A role's prompt, followed by what the sandbox can run (sandbox.md), which every role needs.
    public static string Prompt(string name) =>
        File.ReadAllText(Path.Combine(PromptDir, name + ".md")).TrimEnd() + "\n" + File.ReadAllText(Path.Combine(PromptDir, "sandbox.md"));

    public static TaskBrief Task(
        Handover handover, PlannedTask task, IEnumerable<PathPattern> writable,
        string? approachNote, string? lastFailures, string? resolvedDecision,
        IReadOnlyList<PackFile>? context = null, ContextBundle? bundle = null,
        IReadOnlyList<(string Repo, string Path, string Source)>? generated = null,
        string? referenceMapsFolder = null, IReadOnlyList<PlannedTask>? planTasks = null,
        int? fileLimit = null, IReadOnlyList<string>? nearLimit = null, IReadOnlyList<string>? legacyDebt = null, string? skeletons = null)
    {
        var elements = handover.Elements.Where(e => task.Elements.Contains(e.Id)).ToList();
        var decisions = handover.Decisions
            .Where(d => task.Covers.Contains(d.Id) || d.Binds.Any(b => task.Elements.Contains(b)))
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"# Task {task.Id.Value}: {task.Title}").AppendLine().AppendLine(task.Instructions).AppendLine();

        sb.AppendLine("## Elements");
        foreach (var e in elements)
        {
            sb.AppendLine($"- {e.Name} (`{e.Id.Value}`), risk {e.Risk}");
            if (e.Why is { } why) sb.AppendLine($"  Why: {why.Value}");
            foreach (var g in e.Gaps) sb.AppendLine($"  Must also hold (not in the model): {g.Intent}");
        }

        // The criteria about this task's elements; the frozen specs that judge them are not yours to change.
        var criteria = handover.AcceptanceCriteria
            .Where(c => elements.Any(e => c.Element == e.Name || c.Element.EndsWith("/" + e.Name, StringComparison.Ordinal)))
            .ToList();
        if (criteria.Count > 0)
        {
            sb.AppendLine().AppendLine("## Acceptance criteria for these elements (frozen; the specs generated from them judge your work and are not yours to edit)");
            foreach (var c in criteria) sb.AppendLine($"### {c.Id}").AppendLine(c.Text.TrimEnd());
        }

        sb.AppendLine().AppendLine("## You may write only these paths");
        foreach (var w in writable) sb.AppendLine($"- `{w.Value}`");

        if (decisions.Count > 0)
        {
            sb.AppendLine().AppendLine("## Bound decisions you must honour");
            foreach (var d in decisions)
                sb.AppendLine($"- {d.Id.Value}{(task.Covers.Contains(d.Id) ? " (this task proves it)" : "")}: {d.Statement}");
        }

        AppendRelationships(sb, handover, task);
        AppendEvents(sb, handover, task, generated);
        AppendSkeletons(sb, skeletons);

        // Only for a task that writes a bound screen's page file: any other task's brief is unchanged. A task that merely links the page's
        // element is not told to deliver the page. Another page writer that depends on this one answers for the placements; this one is told so.
        var plan = ListModule.OfSeq(planTasks ?? [task]);
        var ownedScreens = UiOverlay.pages(handover.Ui).Where(s => UiBlame.writesPage(task, s.File)).ToList();
        if (UiBrief.sectionWith(handover.Ui, ListModule.OfSeq(ownedScreens)) is { } uiSection)
        {
            sb.AppendLine().Append(uiSection.Value);
            foreach (var s in ownedScreens.Where(s => !UiBlame.answersForPlacements(plan, task, s.File)))
                sb.AppendLine().AppendLine($"Another task in this plan also writes `{s.File}` and builds on yours. You need not deliver every placement of screen `{s.Screen}` or make its page test pass; that is the last page writer's job.");
        }

        // The page rules are told before the page or popup is written; the static check that judges them is built from the same list.
        var popupsBuilt = UiPageBrief.popupsBuiltBy(ListModule.OfSeq(handover.Ui), ListModule.OfSeq(elements.Select(e => e.Name)), ListModule.OfSeq(task.Writes.Select(w => w.Value)));
        if (UiPageBrief.section(ListModule.OfSeq(handover.Ui), ListModule.OfSeq(ownedScreens), popupsBuilt) is { } rulesSection)
            sb.AppendLine().Append(rulesSection.Value);

        if (generated is { Count: > 0 } && CodegenPhase.BriefSection(handover, generated, task.Elements.Select(e => e.Value)) is { } generatedSection)
            sb.AppendLine().Append(generatedSection);
        if (generated is { Count: > 0 })
        {
            var api = ApiScenarios.briefSection(handover, ListModule.OfSeq(generated.Select(f => Tuple.Create(f.Repo, f.Path, f.Source))),
                FSharpOption<FSharpList<string>>.Some(ListModule.OfSeq(task.Elements.Select(e => e.Value))));
            if (FSharpOption<string>.get_IsSome(api)) sb.AppendLine().Append(api.Value);
        }

        if (!handover.EventVocabulary.IsEmpty)
        {
            sb.AppendLine().AppendLine("## Logging contract");
            sb.AppendLine("Where the code emits these events, use exactly these names; PObserve checks production logs against them:");
            sb.AppendLine(string.Join(", ", handover.EventVocabulary.Select(v => $"`{v}`")));
            sb.AppendLine($"Log each event as one line containing `pobserve <event> <payload> key=<id>` (a scalar payload, or none), e.g. `pobserve {handover.EventVocabulary.Head} 3 key=Q-42`.");
            sb.AppendLine("The key names the entity whose history the spec follows (e.g. the booking id): each key is checked on its own, so logs from many entities can share a file. Without a key, every event is one history.");
        }

        if (!handover.References.IsEmpty)
        {
            sb.AppendLine().AppendLine("## Read-only references");
            sb.AppendLine("These folders exist for parity only. Roles that build read them with `read_reference` (key, path) and `list_reference` (key, directory); you never write them, and nothing outside them is reachable that way:");
            foreach (var r in handover.References) sb.AppendLine($"- `{r.Key}` ({r.Kind})");
        }

        // Only when a reference has a map: otherwise the brief is byte-identical to what it always was.
        if (referenceMapsFolder is not null && ReferenceMaps.BriefSection(new ReferenceMapSource(referenceMapsFolder, handover.References)) is { } maps)
            sb.AppendLine().Append(maps);

        // Told before the agent writes, with the other limits: the file-size rule (the gate that enforces it is FileSizeGate).
        if (fileLimit is { } limit) sb.AppendLine().AppendLine("## File size").AppendLine(FileSizeModule.briefLine(limit));

        // IC7 scope guard: told before the agent writes, so the debt cannot be skipped silently (the gate that enforces it is AllowedAsync).
        if (legacyDebt is { Count: > 0 })
            sb.AppendLine().AppendLine("## Existing debt in files you are planned to touch (touched files must leave clean; verify fails otherwise)").AppendLine(string.Join("\n", legacyDebt.Select(l => "- " + l)));

        sb.AppendLine().AppendLine("## How this task is verified (fixed; you cannot change these)");
        foreach (var v in task.Verify)
        {
            switch (v)
            {
                case VerifyEntry.Automated { Item: var a }:
                    sb.AppendLine($"- {a.Name} [{(a.Kind.IsSelfSeeded ? "self-seeded" : "invariant")}]: `{a.Run}`");
                    break;
                case VerifyEntry.Manual { Item: var m }:
                    sb.AppendLine($"- {m.Name} [manual, reviewed at merge]: {m.Instructions}");
                    break;
            }
        }

        if (TestPlan.ofHandover(handover, task)?.Value is { } named && TestPlan.briefSectionFor(task.TestWrites.IsEmpty, named)?.Value is { } testsSection)
            sb.AppendLine().AppendLine(testsSection);

        // Fixed for the phase, so it belongs to the cached part of the brief.
        if (bundle?.Render() is { Length: > 0 } rendered) sb.AppendLine().Append(rendered);

        var stable = sb.ToString();
        sb.Clear();

        if (context is { Count: > 0 })
        {
            sb.AppendLine().AppendLine("## Context")
              .AppendLine("Current contents of the files you are most likely to need. You do not have to read them again.");
            foreach (var f in context)
            {
                var why = f.Truncated ? "truncated to fit the context budget"
                    : f.Source is ContextSource.Nominated n ? n.reason
                    : f.Source.IsTaskWritten ? "written by this task"
                    : null;
                sb.AppendLine().AppendLine($"### `{f.Path}`{(why is null ? "" : $" ({why})")}").AppendLine("```").AppendLine(f.Text).AppendLine("```");
            }
        }

        if (nearLimit is { Count: > 0 })
            sb.AppendLine().AppendLine("## Files in your write paths near or over the size limit").AppendLine(string.Join("\n", nearLimit));

        if (approachNote is not null)
            sb.AppendLine().AppendLine("## Approach note from the planning turn").AppendLine(approachNote);
        if (resolvedDecision is not null)
            sb.AppendLine().AppendLine("## Decision resolved since your last turn").AppendLine(resolvedDecision);
        if (lastFailures is not null)
            sb.AppendLine().AppendLine("## What failed last time").AppendLine(lastFailures);

        return new TaskBrief(stable, sb.ToString());
    }

    public static string Failures(IEnumerable<VerifyOutcome> outcomes) =>
        string.Join("\n\n", outcomes.Where(o => o.ExitCode != 0)
            .Select(o => $"### {o.Name} (exit {o.ExitCode})\n```\n{o.OutputTail}\n```"));

    /// The gap files the Factory made for this task's elements (codegen.skeletons); nothing when there are none.
    private static void AppendSkeletons(StringBuilder sb, string? section) { if (section is not null) sb.AppendLine().Append(section); }

    /// The generated event types the task's elements publish or consume. Nothing without events.json: the brief is then byte-identical.
    internal static void AppendEvents(StringBuilder sb, Handover handover, PlannedTask task, IReadOnlyList<(string Repo, string Path, string Source)>? generated) =>
        AppendEventSection(sb, handover, task.Elements.Select(e => e.Value).ToList(), generated);

    /// The same section for the planner: every element. Null without generated events.
    public static string? EventsSection(Handover handover, IReadOnlyList<(string Repo, string Path, string Source)> generated)
    {
        var sb = new StringBuilder();
        AppendEventSection(sb, handover, handover.Elements.Select(e => e.Id.Value).ToList(), generated);
        return sb.Length == 0 ? null : sb.ToString().Trim();
    }

    internal static void AppendEventSection(StringBuilder sb, Handover handover, IReadOnlyList<string> elements, IReadOnlyList<(string Repo, string Path, string Source)>? generated)
    {
        if (handover.EventContracts.IsEmpty || generated is not { Count: > 0 }) return;
        var repos = handover.Elements.ToDictionary(e => e.Id.Value, e => e.Repo is { } r ? r.Value : ".", StringComparer.Ordinal);
        var section = EventContracts.section(handover.EventContracts, ListModule.OfSeq(elements), FuncConvert.FromFunc<string, string>(id => repos.GetValueOrDefault(id, ".")),
            ListModule.OfSeq(generated.Select(f => Tuple.Create(f.Repo, f.Path))));
        if (FSharpOption<string>.get_IsSome(section)) sb.AppendLine().Append(section.Value);
    }

    /// What the design states on the arrows at this task's elements (retry, timeout, delivery...). Nothing without relationships.json:
    /// the brief is then byte-identical to what it was.
    private static void AppendRelationships(StringBuilder sb, Handover handover, PlannedTask task)
    {
        if (RelationshipBrief.section(handover, ListModule.OfSeq(task.Elements.Select(e => e.Value))) is { } relationships)
            sb.AppendLine().Append(relationships.Value);
    }
}

/// A task brief in two parts: what every turn of a role on the task repeats, and what this turn adds (the context
/// pack, which changes as the task writes, and the notes and failures since the last turn).
public sealed record TaskBrief(string Stable, string Turn, IReadOnlyList<byte[]>? Images = null)
{
    public string Text => Stable + Turn;

    /// One user message per part: PromptCache puts the brief's breakpoint on the first, so the role's next turn on
    /// the task reads tools, instructions and the stable part from cache.
    public IEnumerable<ChatMessage> Messages
    {
        get
        {
            yield return new(ChatRole.User, Stable);
            if (Turn.Length > 0) yield return new(ChatRole.User, Turn);
            // Repair pictures (the page check's diff images): one message, each picture a DataContent, the way UxReviewRunner sends shots.
            if (Images is { Count: > 0 })
                yield return new(ChatRole.User, [new TextContent("Pictures that go with the failures above: the difference between the approved design and your page."),
                    .. Images.Select(b => (AIContent)new DataContent(b, "image/png"))]);
        }
    }
}
