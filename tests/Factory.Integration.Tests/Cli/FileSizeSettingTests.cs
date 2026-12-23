using Factory.S2.Setup;
using Xunit;

namespace Factory.Integration.Tests.Cli;

/// The file-size rule's two settings: the wizard step, `config set` and `config show`, and `doctor`.
public class FileSizeSettingTests : SetupTestBase
{
    [Fact]
    public async Task The_wizard_step_shows_the_defaults_and_pins_only_what_differs()
    {
        var (exit, o, _) = await Run("setup", "\n\n", "--section", "file-size");
        Assert.Equal(0, exit);
        Assert.Contains("[block]", o);
        Assert.Contains("[1000]", o);
        Assert.False(File.Exists(Config) && Saved().Env.ContainsKey("FACTORY_FILE_SIZE_MODE"));

        Assert.Equal(0, (await Run("setup", "", "--section", "file-size", "--file-size-mode", "report", "--max-file-lines", "600", "--yes")).Exit);
        Assert.Equal("report", Saved().Env["FACTORY_FILE_SIZE_MODE"]);
        Assert.Equal("600", Saved().Env["FACTORY_MAX_FILE_LINES"]);

        var (bad, _, e) = await Run("setup", "", "--section", "file-size", "--file-size-mode", "loud", "--yes");
        Assert.Equal(2, bad);
        Assert.Contains("block, report or off", e);
    }

    [Fact]
    public async Task Config_set_checks_the_values_and_config_show_lists_both_with_their_defaults()
    {
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_FILE_SIZE_MODE", "off")).Exit);
        Assert.Equal(0, (await Run("config", "", "set", "FACTORY_MAX_FILE_LINES", "800")).Exit);
        Assert.NotEqual(0, (await Run("config", "", "set", "FACTORY_FILE_SIZE_MODE", "loud")).Exit);
        var (zero, _, ze) = await Run("config", "", "set", "FACTORY_MAX_FILE_LINES", "0");
        Assert.NotEqual(0, zero);
        Assert.Contains("above 0", ze);

        var (_, shown, _) = await Run("config", "", "show");
        Assert.Contains("FACTORY_FILE_SIZE_MODE=off", shown);
        Assert.Contains("FACTORY_MAX_FILE_LINES=800", shown);
        File.Delete(Config);
        var (_, defaults, _) = await Run("config", "", "show");
        Assert.Contains("FACTORY_FILE_SIZE_MODE=block  (default)", defaults);
        Assert.Contains("FACTORY_MAX_FILE_LINES=1000  (default)", defaults);
    }

    [Fact]
    public async Task Doctor_names_the_rule_in_force_and_refuses_a_bad_value()
    {
        var (_, o, _) = await Run("doctor", "");
        Assert.Contains("file size: block, limit 1000 lines per source file", o);
        Env["FACTORY_MAX_FILE_LINES"] = "500";
        Env["FACTORY_FILE_SIZE_MODE"] = "report";
        var (_, o2, _) = await Run("doctor", "");
        Assert.Contains("file size: report, limit 500 lines", o2);
        Env["FACTORY_MAX_FILE_LINES"] = "many";
        var (_, o3, _) = await Run("doctor", "");
        Assert.Contains("FACTORY_MAX_FILE_LINES must be a whole number of lines above 0", o3);
        Assert.Contains("fix: factory-s2 config set FACTORY_MAX_FILE_LINES 1000", o3);
    }
}
