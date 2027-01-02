using System.Text.RegularExpressions;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// The command list lives in CliHelp.All (help, needs and entry point) and docs/cli.md. A command whose entry has no Run yet still
/// runs from a `case` label in Program.cs. These tests fail when they disagree, so a new command cannot ship undocumented, a
/// removed one cannot linger in the docs, and a command cannot run from both the table and the switch.
public class CliHelpTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Factory.S2", "Program.cs"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("src/Factory.S2/Program.cs not found above the test output");
    }

    // `        case "name":` at the switch's own indent (8 spaces); `help` is the help command itself
    private static string[] SwitchCases() =>
        Regex.Matches(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Factory.S2", "Program.cs")), @"^        case ""([a-z][a-z-]*)"":", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).Where(n => n != "help").Distinct().Order().ToArray();

    private static string[] TableRuns() => CliHelp.All.Where(c => c.Run is not null).Select(c => c.Name).Order().ToArray();

    // What runs: the table's entries, then the switch's cases.
    private static string[] Dispatched() => TableRuns().Concat(SwitchCases()).Distinct().Order().ToArray();

    private static string[] Documented() =>
        Regex.Matches(File.ReadAllText(Path.Combine(RepoRoot(), "docs", "cli.md")), @"^### `([a-z][a-z-]*)`", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).Order().ToArray();

    private static string Diff(string[] a, string[] b) => $"only in first: [{string.Join(", ", a.Except(b))}]; only in second: [{string.Join(", ", b.Except(a))}]";

    [Fact]
    public void Every_dispatched_command_is_in_help_and_help_lists_nothing_else()
    {
        var dispatched = Dispatched();
        var helped = CliHelp.All.Select(c => c.Name).Order().ToArray();
        Assert.True(dispatched.Length > 20, "found too few `case` labels in Program.cs; did the dispatch change shape?");
        Assert.True(dispatched.SequenceEqual(helped), "Program.cs vs CliHelp.All: " + Diff(dispatched, helped));
    }

    [Fact]
    public void A_command_runs_from_the_table_or_the_switch_never_both()
    {
        var both = TableRuns().Intersect(SwitchCases()).ToArray();
        Assert.True(both.Length == 0, "in the table (Run) and in a Program.cs `case`: [" + string.Join(", ", both) + "]; remove the case");
        Assert.True(TableRuns().Length > 20, "found too few table entries with a Run; did the table change shape?");
    }

    [Fact]
    public void Only_the_commands_that_share_run_state_are_left_in_the_switch()
    {
        Assert.Equal(["close", "jira-mirror", "run", "ux-review"], SwitchCases());
        Assert.Equal(["close", "jira-mirror", "run", "ux-review"], CliHelp.All.Where(c => c.Run is null).Select(c => c.Name).Order().ToArray());
    }

    [Fact]
    public void The_commands_that_read_the_config_file_themselves_and_the_sandbox_commands_declare_it()
    {
        // setup, config and doctor read factory.json themselves (to say where each value comes from); everything else gets it applied first.
        Assert.Equal(["config", "doctor", "setup"], CliHelp.All.Where(c => !c.Needs.HasFlag(CommandNeeds.Config)).Select(c => c.Name).Order().ToArray());
        Assert.Equal(["preview", "replay"], CliHelp.All.Where(c => c.Needs.HasFlag(CommandNeeds.Sandbox)).Select(c => c.Name).Order().ToArray());
        Assert.Equal(["run"], CliHelp.All.Where(c => c.Needs.HasFlag(CommandNeeds.RunSandbox)).Select(c => c.Name).ToArray());
    }

    [Fact]
    public async Task A_table_entry_runs_in_process_with_its_own_arguments_and_writers()
    {
        var example = Path.Combine(RepoRoot(), "examples", "fares-v3");
        var args = new[] { "--handover", Path.Combine(example, "handover.json"), "--plan", Path.Combine(example, "plan.json") };
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliHelp.Find("validate")!.Run!(new CommandInput("validate", args, CliOptions.ParseOptions(args), RepoMap.FromArgs(args),
            TextReader.Null, output, error, CancellationToken.None));
        Assert.Equal(0, exit);
        Assert.Equal("plan is valid" + Environment.NewLine, output.ToString());
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public void Every_dispatched_command_is_in_docs_cli_md_and_the_page_lists_nothing_else()
    {
        var dispatched = Dispatched();
        var documented = Documented();
        Assert.True(dispatched.SequenceEqual(documented), "Program.cs vs docs/cli.md (### `name` headings): " + Diff(dispatched, documented));
    }

    [Fact]
    public void Each_command_has_a_known_group_a_flag_line_and_an_example_that_names_it()
    {
        Assert.Equal(CliHelp.All.Length, CliHelp.All.Select(c => c.Name).Distinct().Count());
        foreach (var c in CliHelp.All)
        {
            Assert.Contains(c.Group, CliHelp.Groups);
            Assert.Contains($"factory-s2 {c.Name}", c.Example);
            Assert.Contains($"factory-s2 {c.Name}", c.Usage);
            Assert.NotEmpty(c.Exit);
        }
    }

    [Fact]
    public void Docs_page_shows_each_commands_example_under_its_group()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "cli.md"));
        foreach (var g in CliHelp.Groups) Assert.Contains($"## {g}", page);
        foreach (var c in CliHelp.All) Assert.Contains(c.Example, page);
    }

    [Fact]
    public void Help_names_one_command_in_full_and_suggests_the_closest_for_a_typo()
    {
        Assert.Equal(0, CliHelp.Run(null).ExitCode);
        Assert.Contains("explain", CliHelp.Run(null).Text);
        var one = CliHelp.Run("explain");
        Assert.Equal(0, one.ExitCode);
        Assert.Contains("example:", one.Text);
        var typo = CliHelp.Run("explian");
        Assert.Equal(2, typo.ExitCode);
        Assert.Contains("Did you mean 'explain'?", typo.Text);
        Assert.DoesNotContain("Did you mean", CliHelp.Run("zzzzzzzzzz").Text);
    }
}
