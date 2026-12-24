using Factory.Harness;
using Xunit;

namespace Factory.Integration.Tests.Workspace;

/// A refused look-at-files command points at the tools that do the job; the allow-list itself is not widened.
public class RefusedCommandHintTests
{
    private static ScopedWorkspace Workspace() => new(Path.GetTempPath(), [], [], ["dotnet build", "dotnet test"], new TurnSignals());

    [Theory]
    [InlineData("ls src")]
    [InlineData("pwd")]
    [InlineData("find . -name '*.cs'")]
    [InlineData("cat src/a.cs")]
    [InlineData("grep -r Foo src")]
    public async Task A_refused_command_that_only_looks_at_files_names_the_file_tools(string command)
    {
        var text = await Workspace().RunCommand(command);

        Assert.StartsWith("DENIED: only these commands are allowed: dotnet build, dotnet test", text);
        Assert.Contains("list_files", text);
        Assert.Contains("read_file", text);
        Assert.True(text.Length < 300);
    }

    [Theory]
    [InlineData("rm -rf x")]
    [InlineData("curl http://example.com")]
    public async Task Other_refused_commands_get_no_hint(string command)
    {
        var text = await Workspace().RunCommand(command);

        Assert.StartsWith("DENIED: only these commands are allowed", text);
        Assert.DoesNotContain("list_files", text);
    }
}
