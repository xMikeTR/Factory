using Factory.Harness;
using Factory.Harness.Registry;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests;

/// The pull request lists the questions a person answered during the run, apart from the design's decisions.
public sealed class AnsweredQuestionsTests
{
    private static LedgerEvent Row(string outcome, string payload, string task = "T-001") =>
        new("r1", "S2", "wave", LedgerKinds.NeedsDecision, TaskId: task, Outcome: outcome, Payload: payload);

    private static LedgerEvent Raised(string id, string question) => Row("raised",
        $$"""{"id":"{{id}}","Question":"{{question}}","Options":[{"Id":"A","Summary":"Charge per invoice"},{"Id":"B","Summary":"Charge per line"}]}""");
    private static LedgerEvent Resolved(string id, string question, string option, string? note) => Row("resolved",
        System.Text.Json.JsonSerializer.Serialize(new { id, Question = question, Option = option, Note = note }));

    private static Dictionary<string, NeedsDecisionResolution> Registry(string id, string by) =>
        new() { [id] = new NeedsDecisionResolution(id, null, "B", "n", by) };

    [Fact]
    public void An_answered_question_shows_its_id_question_choice_note_and_who_answered()
    {
        var section = AnsweredQuestions.Section(
            [Raised("ND-0007", "Is VAT charged per invoice?"), Resolved("ND-0007", "Is VAT charged per invoice?", "B", "Finance confirmed")], Registry("ND-0007", "priya"))!;
        Assert.Contains("### Questions answered during the run", section);
        Assert.Contains("- ND-0007: ", section);
        Assert.Contains("Is VAT charged per invoice?", section);
        Assert.Contains("Answer: B: Charge per line", section);
        Assert.Contains("Note: Finance confirmed", section);
        Assert.Contains("Answered by: priya", section);
    }

    [Fact]
    public void Nothing_resolved_means_no_section_and_no_heading()
    {
        Assert.Null(AnsweredQuestions.Section([Raised("ND-0007", "Is VAT charged per invoice?")], new Dictionary<string, NeedsDecisionResolution>()));
        Assert.Null(AnsweredQuestions.Section([], new Dictionary<string, NeedsDecisionResolution>()));
    }

    [Fact]
    public void A_question_resolved_in_the_registry_but_not_by_this_run_is_not_listed()
    {
        // The registry holds ND-0009 as resolved, but this run's ledger never consumed it.
        var section = AnsweredQuestions.Section([Raised("ND-0007", "Q?"), Resolved("ND-0007", "Q?", "A", null)], new Dictionary<string, NeedsDecisionResolution>
        {
            ["ND-0007"] = new("ND-0007", null, "A", null, "priya"), ["ND-0009"] = new("ND-0009", null, "A", null, "sam"),
        })!;
        Assert.DoesNotContain("ND-0009", section);
        Assert.DoesNotContain("sam", section);
    }

    [Fact]
    public void Text_is_one_short_line_with_markdown_and_mentions_made_inert()
    {
        var nasty = "Bill <b>now</b> [x](http://e.test)\n# heading @finance " + new string('x', 400);
        var section = AnsweredQuestions.Section([Resolved("ND-0001", "Q?", "A", nasty)], new Dictionary<string, NeedsDecisionResolution>())!;
        var line = Assert.Single(section.Split('\n'), l => l.StartsWith("- ND"));
        Assert.DoesNotContain("<b>", line);
        Assert.DoesNotContain("[x](", line);
        Assert.Contains("\\# heading", line);
        Assert.False(line.Contains("@finance", StringComparison.Ordinal)); // a zero-width space follows the @
        Assert.Contains("...", line);
        Assert.True(line.Length < 600);
    }

    [Fact]
    public void Many_answers_are_capped_with_a_count_of_the_rest()
    {
        var rows = Enumerable.Range(1, 25).Select(i => Resolved($"ND-{i:D4}", "Q?", "A", null)).ToList();
        var section = AnsweredQuestions.Section(rows, new Dictionary<string, NeedsDecisionResolution>())!;
        Assert.Equal(20, section.Split('\n').Count(l => l.StartsWith("- ND")));
        Assert.Contains("and 5 more", section);
    }
}
