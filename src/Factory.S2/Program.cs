using Factory.Core;
using Factory.Harness;
using Factory.Harness.Sandbox;
using Factory.S2;
using Factory.S2.Setup;
using static Factory.S2.CliOptions;

// factory-s2 commands live in one table, CliHelp.All: each entry's help, what it needs before it starts (CommandNeeds) and
// where it runs. This file applies the needs and calls the entry; only `help` and an unknown name are left to the switch below.
// A test (CliHelpTests) fails when the table and docs/cli.md disagree.

var cmd = args.FirstOrDefault() ?? "help";
// `factory-s2 <command> --help` and `-h` show that command's help instead of running it; `factory-s2 --help` shows the list.
if (cmd is "--help" or "-h") cmd = "help";
else if (args.Length > 1 && args[1] is "--help" or "-h" && CliHelp.Find(cmd) is { } helpFor) { Console.Write(CliHelp.Detail(helpFor)); return 0; }
var opts = ParseOptions(args.Skip(1).ToArray());
// `--repo` may repeat as Name=path pairs; every command then works on the primary (first) one, `run` also gets the map.
var repoMap = RepoMap.FromArgs(args);
if (repoMap.Errors.Count > 0) { Console.Error.WriteLine(string.Join("; ", repoMap.Errors)); return 2; }
if (repoMap.Primary is not null) opts["repo"] = repoMap.Primary;

try
{
    var command = CliHelp.Find(cmd);
    var needs = command?.Needs ?? CommandNeeds.None;
    // The user-level config file (factory-s2 setup) fills in FACTORY_* variables that are unset, before anything reads the environment.
    if (needs.HasFlag(CommandNeeds.Config))
        FactoryConfigFile.ApplyToProcess(SetupContext.ConfigPathFrom(
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? ""),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    // The docker sandbox needs a container engine on the PATH (on Windows also a running podman machine with the image and enough memory): one line and the fix, exit 2, before anything starts.
    Factory.Harness.Sandbox.SandboxProblem? staleImageProblem = null;
    if ((needs & (CommandNeeds.Sandbox | CommandNeeds.RunSandbox)) != 0)
    {
        var forRun = needs.HasFlag(CommandNeeds.RunSandbox);
        IReadOnlyList<string> sandboxNames;
        try { sandboxNames = FallbackSandboxFactory.Parse(Environment.GetEnvironmentVariable("FACTORY_SANDBOX")); }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
        if (await SandboxPreflight.ProblemAsync(sandboxNames, localFallbackOk: forRun && sandboxNames.Contains("local"), OperatingSystem.IsWindows(),
                n => ExecutableLookup.FindOnProcessPath(n) is not null, ContainerEngine.Name, SandboxPreflight.RealEngine(ContainerEngine.Name),
                ContainerEngine.Image(Environment.GetEnvironmentVariable), CancellationToken.None,
                limitsStatus: v => { if (SandboxPreflight.IsLimitsWarning(v)) Console.Error.WriteLine("warning: " + v); }) is { } sandboxProblem)
        {
            Console.Error.WriteLine(sandboxProblem);
            return 2;
        }
        // A stale runner image (no browser declared) only matters to a run that binds UI pages: `run` refuses that one,
        // after the handover is read. Other commands and runs get a warning at most.
        if (sandboxNames.Contains("docker") && !(forRun && sandboxNames.Contains("local"))
            && await SandboxPreflight.StaleImageProblemAsync(sandboxNames, ContainerEngine.Name, SandboxPreflight.RealEngine(ContainerEngine.Name),
                ContainerEngine.Image(Environment.GetEnvironmentVariable), CancellationToken.None) is { } staleImage)
        {
            staleImageProblem = staleImage;
            if (!forRun) Console.Error.WriteLine("warning: " + staleImage);
        }
        if (forRun && NpmFeed.LocalProblem(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FACTORY_NPMRC")), sandboxNames) is { } localWarning)
            Console.Error.WriteLine("warning: " + localWarning);
    }
    if (command?.Run is { } runEntry)
        return await runEntry(new CommandInput(cmd, args.Skip(1).ToArray(), opts, repoMap, Console.In, Console.Out, Console.Error, CancellationToken.None, staleImageProblem));
    switch (cmd)
    {
        case "help":
        {
            var (text, code) = CliHelp.Run(args.Skip(1).FirstOrDefault());
            (code == 0 ? Console.Out : Console.Error).Write(text);
            return code;
        }

        default:
            Console.Error.Write(CliHelp.Run(null).Text);
            if (args.Length > 0 && !args[0].StartsWith('-')) Console.Error.Write($"\nfactory-s2: no command '{args[0]}'." + (CliHelp.Closest(args[0]) is { } near ? $" Did you mean '{near}'?" : "") + "\n");
            return 2;
    }
}
catch (FactoryRejectedException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
{
    // A missing or bad option (a number that is not one, too), or an unknown setting: a usage error, not a crash.
    Console.Error.WriteLine(e.Message);
    return 2;
}
