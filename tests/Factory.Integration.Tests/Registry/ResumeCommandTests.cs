using Factory.Harness.Registry;
using Xunit;

namespace Factory.Integration.Tests.Registry;

public sealed class ResumeCommandTests
{
    [Fact]
    public void The_args_are_kept_as_given_and_a_missing_run_id_is_added()
    {
        string[] given = ["run", "--repo", "/work/my repo", "--registry", "../reg", "--azdo", "--handover", "handovers/h1"];
        Assert.Equal([.. given, "--run-id", "r-9"], ResumeCommand.Args(given, "r-9"));
    }

    [Fact]
    public void A_run_id_the_user_passed_is_not_added_twice()
    {
        string[] given = ["run", "--repo", ".", "--run-id", "mine", "--azdo"];
        Assert.Equal(given, ResumeCommand.Args(given, "mine"));
    }

    [Fact]
    public void Options_named_like_a_secret_are_dropped_with_their_value()
    {
        string[] given = ["run", "--repo", ".", "--api-key", "abc", "--AZDO-TOKEN", "t", "--client-secret=s", "--password", "--azdo", "--db-password", "p", "--handover", "h"];
        Assert.Equal(["run", "--repo", ".", "--azdo", "--handover", "h", "--run-id", "r"], ResumeCommand.Args(given, "r"));
    }

    [Fact]
    public void A_value_that_mentions_a_secret_word_is_not_an_option_name()
    {
        string[] given = ["run", "--reference", "key=/refs/legacy", "--handover", "h", "--run-id", "r"];
        Assert.Equal(given, ResumeCommand.Args(given, "r"));
    }
}
