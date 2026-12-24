using Factory.Core;
using Factory.Harness.Policy;
using Xunit;

namespace Factory.Integration.Tests.Policy;

/// quality.fileSize and quality.maxFileLines in policy.yaml, and how they combine with the FACTORY_* settings.
public class FileSizePolicyTests
{
    private static QualityPolicy Load(string? yaml)
    {
        var repo = Path.Combine(Path.GetTempPath(), "s2-fsize-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, ".factory"));
        if (yaml is not null) File.WriteAllText(Path.Combine(repo, ".factory", "policy.yaml"), yaml);
        return QualityPolicyFile.Load(repo);
    }

    [Fact]
    public void Nothing_set_is_block_at_1000_lines()
    {
        Assert.Equal(new FileSizePolicy(QualityMode.Block, 1000), FileSizePolicy.Resolve(Load(null), null, null));
        Assert.Equal(new FileSizePolicy(QualityMode.Block, 1000), FileSizePolicy.Resolve(null, "", "  "));
    }

    [Fact]
    public void The_setting_applies_and_the_repos_policy_file_beats_it()
    {
        Assert.Equal(new FileSizePolicy(QualityMode.Report, 400), FileSizePolicy.Resolve(Load(null), "report", "400"));
        var file = Load("quality:\n  fileSize: off\n  maxFileLines: 250\n");
        Assert.Equal(new FileSizePolicy(QualityMode.Off, 250), FileSizePolicy.Resolve(file, "block", "400"));
        Assert.Equal(".factory/policy.yaml", FileSizePolicy.Source(file, "block", true));
        Assert.Equal("setting", FileSizePolicy.Source(Load(null), "400", false));
        Assert.Equal("default", FileSizePolicy.Source(Load(null), "", false));
    }

    [Fact]
    public void A_bad_word_or_limit_in_the_policy_file_is_rejected_and_the_file_does_not_change_the_quality_mode()
    {
        Assert.Throws<FactoryRejectedException>(() => Load("quality:\n  fileSize: loud\n"));
        Assert.Throws<FactoryRejectedException>(() => Load("quality:\n  maxFileLines: 0\n"));
        Assert.Equal(QualityMode.Report, Load("quality:\n  fileSize: block\n").Mode);
    }
}
