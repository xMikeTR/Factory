using System.Text.RegularExpressions;
using Factory.S2;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// The command list lives in three places: the `case` labels in Program.cs (what runs), CliHelp.All (`factory-s2 help`) and docs/cli.md.
/// These tests fail when they disagree, so a new command cannot ship undocumented and a removed one cannot linger in the docs.
public class CliHelpTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Factory.S2", "Program.cs"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("src/Factory.S2/Program.cs not found above the test output");
    }

    // `        case "name":` at the switch's own indent (8 spaces); `help` is the help command itself
    private static string[] Dispatched() =>
        Regex.Matches(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Factory.S2", "Program.cs")), @"^        case ""([a-z][a-z-]*)"":", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).Where(n => n != "help").Distinct().Order().ToArray();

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
