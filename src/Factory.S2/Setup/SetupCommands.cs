using Factory.Core;
using Factory.Harness;
using Factory.Harness.Policy;
using static Factory.S2.CliOptions;

namespace Factory.S2.Setup;

/// `factory-s2 setup | config | doctor`: one user-level config file (see FactoryConfigFile), never a secret, never a model call
/// unless the person answers yes to the connection test. Exit: 0 ok, 1 doctor found problems, 2 usage error or input ended.
public static class SetupCommands
{
    public static async Task<int> RunAsync(string cmd, string[] rest, SetupContext ctx, TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        try
        {
            return cmd switch
            {
                "setup" => await SetupWizard.RunAsync(rest, ctx, stdin, stdout, stderr, ct),
                "config" => Config(rest, ctx, stdout, stderr),
                "doctor" => await Doctor.RunAsync(ctx, stdout, ct),
                _ => throw new ArgumentException($"unknown command {cmd}"),
            };
        }
        catch (InputEnded) { stderr.WriteLine("input ended before the questions were answered; nothing written"); return 2; }
        catch (ArgumentException e) { stderr.WriteLine(e.Message); return 2; }
    }

    private static int Config(string[] rest, SetupContext ctx, TextWriter stdout, TextWriter stderr)
    {
        var usage = "usage: factory-s2 config show [--profile <name>] | config set <NAME> <value> | config unset <NAME>";
        switch (rest.FirstOrDefault())
        {
            case "show" when rest.Length == 3 && rest[1] == "--profile":
                foreach (var line in FeaturesProfile.Load(ctx.ConfigPath, rest[2]).Lines()) stdout.WriteLine(line);
                return 0;
            case "show" when rest.Length == 1:
                Show(ctx, stdout);
                return 0;
            case "set" when rest.Length == 3:
            {
                if (SettingsCatalog.Refusal(rest[1], rest[2]) is { } refusal) { stderr.WriteLine(refusal); return 2; }
                var file = FactoryConfigFile.Load(ctx.ConfigPath);
                file.Env[rest[1]] = rest[2];
                file.Save(ctx.ConfigPath);
                stdout.WriteLine($"set {rest[1]}={rest[2]} in {ctx.ConfigPath}");
                if (ctx.Env.TryGetValue(rest[1], out var real) && real.Length > 0 && real != rest[2])
                    stdout.WriteLine($"note: {rest[1]} is also set in your environment, which wins over the file");
                return 0;
            }
            case "unset" when rest.Length == 2:
            {
                var file = FactoryConfigFile.Load(ctx.ConfigPath);
                if (!file.Env.Remove(rest[1])) { stdout.WriteLine($"{rest[1]} is not in {ctx.ConfigPath}"); return 0; }
                file.Save(ctx.ConfigPath);
                stdout.WriteLine($"unset {rest[1]} in {ctx.ConfigPath}");
                return 0;
            }
            default:
                stderr.WriteLine(usage);
                return 2;
        }
    }

    /// Every setting that has a value, with where it comes from. A secret is only ever `set` or `unset`.
    private static void Show(SetupContext ctx, TextWriter stdout)
    {
        var file = FactoryConfigFile.Load(ctx.ConfigPath);
        stdout.WriteLine($"config file: {ctx.ConfigPath} ({(File.Exists(ctx.ConfigPath) ? "exists" : "missing")})");
        var effective = file.Overlay(ctx.Env);
        foreach (var name in SettingsCatalog.Names)
        {
            var inEnv = ctx.Env.TryGetValue(name, out var ev) && ev.Length > 0;
            var inFile = file.Env.TryGetValue(name, out var fv) && !SettingsCatalog.IsSecret(name);
            if (SettingsCatalog.IsSecret(name))
            {
                stdout.WriteLine($"{name}={(inEnv ? "set  (env)" : "unset")}");
                continue;
            }
            if (inEnv) stdout.WriteLine($"{name}={ev}  (env)");
            else if (inFile) stdout.WriteLine($"{name}={fv}  (file)");
            else if (Defaults.Of(name, effective) is { } d) stdout.WriteLine($"{name}={d}  (default)");
        }
    }
}

/// The built-in defaults `config show` reports, read from GatewayOptions itself so they cannot drift.
public static class Defaults
{
    public static string? Of(string name, IReadOnlyDictionary<string, string> effective)
    {
        var provider = effective.GetValueOrDefault("FACTORY_PROVIDER") is { Length: > 0 } p ? p : "openai";
        return name switch
        {
            "FACTORY_PROVIDER" => "openai",
            "FACTORY_CODE_PRS" => "host",
            "FACTORY_COMMANDS" => CommandList.DotnetDefault,
            "FACTORY_FILE_SIZE_MODE" => "block",
            "FACTORY_MAX_FILE_LINES" => FileSizePolicy.Default.MaxLines.ToString(),
            "FACTORY_VERTEX_REGION" when provider == "vertex" => "global",
            "FACTORY_MODEL_FRONTIER" => ModelsFor(provider).Frontier,
            "FACTORY_MODEL_STANDARD" => ModelsFor(provider).Standard,
            "FACTORY_MODEL_SMALL" => ModelsFor(provider).Small,
            _ => null,
        };
    }

    public static (string Frontier, string Standard, string Small) ModelsFor(string provider)
    {
        var g = GatewayOptions.FromEnvironment(new Dictionary<string, string>
        {
            ["FACTORY_PROVIDER"] = provider, ["FACTORY_VERTEX_PROJECT"] = "-", ["FACTORY_GATEWAY_KEY"] = "-",
        });
        return (g.FrontierModel, g.StandardModel, g.SmallModel);
    }
}

public sealed class InputEnded : Exception;
